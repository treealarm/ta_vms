using Microsoft.EntityFrameworkCore;
using VmsJournal;

namespace VmsCfg;

/// <summary>
/// Materializes a verified node configuration slice into the existing local ta_cfg tables inside
/// the caller's transaction. It changes only declarative columns: runtime observations and pending
/// operations (local alarm deadlines except the newer manual override revision, pending assignment/
/// expiry rows, adapter heartbeat fields, MediaMTX read credentials) are never overwritten or
/// deleted here. A camera absent from the full slice loses its local declaration; its archive and
/// other databases are not touched.
/// </summary>
internal static class NodeConfigMaterializer
{
  public static async Task<NodeConfigInvalidationPlan> MaterializeAsync(
    VmsCfgDbContext db, NodeConfigArtifactContent content, string serverId,
    DateTime? now, CancellationToken ct)
  {
    var tracker = await NodeConfigInvalidationTracker.CreateAsync(db, content, serverId, ct);
    // Purge tombstones are written first: the device disappears from this slice in the same
    // transaction, and an old snapshot carrying the same generation cannot revive it.
    await NodeDevicePurgeStorage.SyncAsync(db, content, serverId, ct);
    await NodeCameraAssignmentStorage.SyncAsync(db, content, serverId, ct);
    await SyncSharedAsync(db, content, serverId, tracker, ct);
    await SyncDevicesAsync(db, content, tracker, ct);
    await SyncBackupSettingsAsync(db, content, tracker, ct);
    await SyncLocalReactionsAsync(db, content, tracker, ct);
    await SyncCamerasAsync(db, content, serverId, tracker, ct);
    if (content.MapSlice is { } mapSlice)
    {
      // The map-owned plan replaces the previous one whole: the effective arming of its subjects
      // is the slice's, and boundaries already due are applied in the same transaction so no
      // event consumer sees the pre-boundary flag after the commit (plan 47e §2).
      var planChanged = await NodeArmingPlanStore.SyncAsync(
        db, mapSlice, serverId, now ?? DateTime.UtcNow, tracker, ct);
      if (planChanged)
        tracker.RecordArmingPlanChanged(mapSlice.Revision);
    }
    await CleanupAsync(db, content, tracker, ct);
    await ClearLocalGenerationRowsAsync(db, ct);
    return tracker.Build(serverId);
  }

  private static async Task SyncBackupSettingsAsync(
    VmsCfgDbContext db, NodeConfigArtifactContent content,
    NodeConfigInvalidationTracker tracker, CancellationToken ct)
  {
    var desired = content.BackupSettings ?? new NodeConfigBackupSettings();
    if (desired.PeriodDays is < 1 or > 365)
      throw new NodeConfigApplyRejectedException(
        $"backup period_days {desired.PeriodDays} is outside the supported range 1..365");
    var target = (desired.TargetPath ?? string.Empty).Trim();
    var row = await db.BackupSettings.SingleOrDefaultAsync(s => s.Id == 1, ct);
    if (row is null)
    {
      row = new DbBackupSettings { Id = 1 };
      db.BackupSettings.Add(row);
    }
    var targetChanged = !string.Equals(row.TargetPath, target, StringComparison.Ordinal);
    var changed = targetChanged || row.Enabled != desired.Enabled || row.PeriodDays != desired.PeriodDays;
    if (!changed) return;
    row.Enabled = desired.Enabled;
    row.PeriodDays = desired.PeriodDays;
    row.TargetPath = target;
    row.UpdatedAt = DateTime.UtcNow;
    if (targetChanged)
    {
      // Verification of another path proves nothing about this one; the Node's own task must
      // verify the new target before the schedule can run.
      row.TargetVerifiedAt = null;
      row.VerifiedPath = string.Empty;
      row.TargetState = target.Length == 0
        ? BackupStates.TargetNotConfigured
        : BackupStates.TargetUnverified;
      row.TargetDetail = string.Empty;
      row.TargetCheckedAt = null;
    }
    await SaveAndTrackAsync(db, tracker, ct);
  }

  private static async Task SyncLocalReactionsAsync(
    VmsCfgDbContext db, NodeConfigArtifactContent content,
    NodeConfigInvalidationTracker tracker, CancellationToken ct)
  {
    var json = LocalReactionsCodec.Serialize(content.LocalReactions ?? []);
    var row = await db.NodeLocalReactionStates.SingleOrDefaultAsync(s => s.Id == 1, ct);
    if (row is null)
    {
      row = new DbNodeLocalReactionState { Id = 1 };
      db.NodeLocalReactionStates.Add(row);
    }
    if (string.Equals(row.Reactions, json, StringComparison.Ordinal))
      return;
    row.Reactions = json;
    row.UpdatedAt = DateTime.UtcNow;
    await SaveAndTrackAsync(db, tracker, ct);
  }

  private static async Task SaveAndTrackAsync(
    VmsCfgDbContext db, NodeConfigInvalidationTracker tracker, CancellationToken ct)
  {
    tracker.Observe(db);
    await db.SaveChangesAsync(ct);
  }

  private static async Task SyncSharedAsync(
    VmsCfgDbContext db, NodeConfigArtifactContent content, string serverId,
    NodeConfigInvalidationTracker tracker, CancellationToken ct)
  {
    // Integration manifests and instances first: devices reference instances and manifests.
    var desiredManifests = (content.IntegrationManifests ?? [])
      .ToDictionary(m => m.IntegrationId, StringComparer.Ordinal);
    var existingManifests = await db.IntegrationManifests.ToListAsync(ct);
    foreach (var manifest in existingManifests)
    {
      if (desiredManifests.TryGetValue(manifest.IntegrationId, out var desired))
      {
        manifest.ApiVersion = desired.ApiVersion;
        manifest.Manifest = desired.Manifest.GetRawText();
      }
    }
    var existingManifestIds = existingManifests.Select(m => m.IntegrationId)
      .ToHashSet(StringComparer.Ordinal);
    foreach (var desired in desiredManifests.Values)
    {
      if (existingManifestIds.Contains(desired.IntegrationId))
        continue;
      db.IntegrationManifests.Add(new DbIntegrationManifest
      {
        IntegrationId = desired.IntegrationId,
        ApiVersion = desired.ApiVersion,
        Manifest = desired.Manifest.GetRawText(),
      });
    }
    await SaveAndTrackAsync(db, tracker, ct);

    var desiredInstances = (content.IntegrationInstances ?? [])
      .ToDictionary(i => (i.IntegrationId, i.AppId));
    var existingInstances = await db.IntegrationInstances.ToListAsync(ct);
    var existingByKey = existingInstances.ToDictionary(i => (i.IntegrationId, i.AppId));
    foreach (var instance in existingInstances)
    {
      if (!desiredInstances.TryGetValue((instance.IntegrationId, instance.AppId), out var desired))
      {
        db.IntegrationInstances.Remove(instance);
        continue;
      }
      instance.DisplayName = desired.DisplayName;
      instance.Config = desired.Config is null || desired.Config.Value.ValueKind == System.Text.Json.JsonValueKind.Null
        ? null
        : desired.Config.Value.GetRawText();
      instance.DesiredState = desired.DesiredState;
      instance.ManagedBy = desired.ManagedBy;
      // Version and last_seen_at are local runtime observations and stay as they are.
    }
    var existingApps = existingInstances.ToDictionary(i => i.AppId, StringComparer.Ordinal);
    foreach (var desired in desiredInstances.Values)
    {
      if (existingByKey.ContainsKey((desired.IntegrationId, desired.AppId)))
        continue;
      // Keep the global app-id uniqueness: a stale row under another integration must go first.
      if (existingApps.TryGetValue(desired.AppId, out var stale))
        db.IntegrationInstances.Remove(stale);
      db.IntegrationInstances.Add(new DbIntegrationInstance
      {
        IntegrationId = desired.IntegrationId,
        AppId = desired.AppId,
        DisplayName = desired.DisplayName,
        Config = desired.Config is null || desired.Config.Value.ValueKind == System.Text.Json.JsonValueKind.Null
          ? null
          : desired.Config.Value.GetRawText(),
        DesiredState = desired.DesiredState,
        ManagedBy = desired.ManagedBy,
      });
    }
    await SaveAndTrackAsync(db, tracker, ct);

    var desiredPlacements = desiredInstances.Values.ToDictionary(
      i => i.AppId, i => new DbIntegrationInstancePlacement
      {
        AppId = i.AppId,
        DeploymentNode = serverId,
      }, StringComparer.Ordinal);
    var existingPlacements = await db.IntegrationInstancePlacements.ToListAsync(ct);
    foreach (var placement in existingPlacements)
    {
      if (desiredPlacements.TryGetValue(placement.AppId, out var desired))
        placement.DeploymentNode = desired.DeploymentNode;
      else
        db.IntegrationInstancePlacements.Remove(placement);
    }
    var existingPlacementApps = existingPlacements.Select(p => p.AppId)
      .ToHashSet(StringComparer.Ordinal);
    foreach (var desired in desiredPlacements.Values)
    {
      if (!existingPlacementApps.Contains(desired.AppId))
        db.IntegrationInstancePlacements.Add(desired);
    }
    await SaveAndTrackAsync(db, tracker, ct);

    foreach (var manifest in existingManifests)
    {
      if (!desiredManifests.ContainsKey(manifest.IntegrationId))
        db.IntegrationManifests.Remove(manifest);
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    // Recording profiles: existing rows are kept until streams stop referencing removed ones.
    var desiredProfiles = (content.RecordingProfiles ?? [])
      .ToDictionary(p => Uuid(p.Id, "recording profile id"));
    var existingProfiles = await db.RecordingProfiles.ToListAsync(ct);
    var existingProfileIds = existingProfiles.Select(p => p.Id).ToHashSet();
    foreach (var profile in existingProfiles)
    {
      if (!desiredProfiles.TryGetValue(profile.Id, out var desired))
        continue;
      profile.Name = desired.Name;
      profile.Mode = desired.Mode;
      profile.PreRecordSeconds = desired.PreRecordSeconds;
      profile.PostRecordSeconds = desired.PostRecordSeconds;
      profile.SegmentSeconds = desired.SegmentSeconds;
      profile.IsOverridePreset = desired.IsOverridePreset;
      profile.IsBuiltin = desired.IsBuiltin;
    }
    foreach (var desired in desiredProfiles.Values)
    {
      if (existingProfileIds.Contains(Uuid(desired.Id, "recording profile id")))
        continue;
      db.RecordingProfiles.Add(new DbRecordingProfile
      {
        Id = Uuid(desired.Id, "recording profile id"),
        Name = desired.Name,
        Mode = desired.Mode,
        PreRecordSeconds = desired.PreRecordSeconds,
        PostRecordSeconds = desired.PostRecordSeconds,
        SegmentSeconds = desired.SegmentSeconds,
        IsOverridePreset = desired.IsOverridePreset,
        IsBuiltin = desired.IsBuiltin,
      });
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    // Recording schedules and their windows.
    var desiredSchedules = (content.RecordingSchedules ?? [])
      .ToDictionary(s => Uuid(s.Id, "recording schedule id"));
    var existingSchedules = await db.RecordingSchedules.Include(s => s.Windows).ToListAsync(ct);
    var existingScheduleMap = existingSchedules.ToDictionary(s => s.Id);
    foreach (var schedule in existingSchedules)
    {
      if (!desiredSchedules.TryGetValue(schedule.Id, out var desired))
        continue;
      schedule.Name = desired.Name;
      schedule.Timezone = desired.Timezone;
      schedule.LeadInSeconds = desired.LeadInSeconds;
      var desiredWindows = (desired.Windows ?? []).ToDictionary(w => Uuid(w.Id, "schedule window id"));
      foreach (var window in schedule.Windows)
      {
        if (desiredWindows.TryGetValue(window.Id, out var desiredWindow))
          ApplyWindow(window, desiredWindow, schedule.Id);
        else
          db.RecordingScheduleWindows.Remove(window);
      }
      var existingWindowIds = schedule.Windows.Select(w => w.Id).ToHashSet();
      foreach (var desiredWindow in desiredWindows.Values)
      {
        if (existingWindowIds.Contains(Uuid(desiredWindow.Id, "schedule window id")))
          continue;
        var window = new DbRecordingScheduleWindow { Id = Uuid(desiredWindow.Id, "schedule window id") };
        ApplyWindow(window, desiredWindow, schedule.Id);
        db.RecordingScheduleWindows.Add(window);
      }
    }
    foreach (var desired in desiredSchedules.Values)
    {
      var scheduleId = Uuid(desired.Id, "recording schedule id");
      if (existingScheduleMap.ContainsKey(scheduleId))
        continue;
      var schedule = new DbRecordingSchedule
      {
        Id = scheduleId,
        Name = desired.Name,
        Timezone = desired.Timezone,
        LeadInSeconds = desired.LeadInSeconds,
      };
      foreach (var desiredWindow in desired.Windows ?? [])
      {
        var window = new DbRecordingScheduleWindow { Id = Uuid(desiredWindow.Id, "schedule window id") };
        ApplyWindow(window, desiredWindow, scheduleId);
        schedule.Windows.Add(window);
      }
      db.RecordingSchedules.Add(schedule);
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    // MediaMTX catalog rows for destinations this node owns: publish and read credentials travel
    // in the addressee-encrypted artifact so the owner Node can execute and revoke WHEP sessions
    // without the Site web ever using the read account.
    var desiredMtx = (content.MediaMtxServers ?? [])
      .ToDictionary(s => Uuid(s.Id, "MediaMTX server id").ToString("D"), StringComparer.Ordinal);
    var existingMtx = await db.MediaMtxServers.ToListAsync(ct);
    var existingMtxById = existingMtx.ToDictionary(s => s.Id);
    foreach (var server in existingMtx)
    {
      if (!desiredMtx.TryGetValue(server.Id, out var desired))
        continue;
      ApplyMediaMtx(server, desired);
    }
    foreach (var desired in desiredMtx.Values)
    {
      var id = Uuid(desired.Id, "MediaMTX server id").ToString("D");
      if (existingMtxById.ContainsKey(id))
        continue;
      var server = new DbMediaMtxServer { Id = id };
      ApplyMediaMtx(server, desired);
      db.MediaMtxServers.Add(server);
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    // Node registry row: this node only.
    var existingNodes = await db.MediaServerNodes.ToListAsync(ct);
    var otherNodes = existingNodes.Where(n =>
      !string.Equals(n.ServerId, serverId, StringComparison.Ordinal)).ToList();
    if (otherNodes.Count > 0)
    {
      db.MediaServerNodes.RemoveRange(otherNodes);
      await SaveAndTrackAsync(db, tracker, ct);
      db.ChangeTracker.Clear();
      existingNodes = await db.MediaServerNodes.ToListAsync(ct);
    }
    var nodeRow = existingNodes.SingleOrDefault(n =>
      string.Equals(n.ServerId, serverId, StringComparison.Ordinal));
    if (nodeRow is null)
    {
      nodeRow = new DbMediaServerNode
      {
        ServerId = serverId,
        Configured = false,
        EnrolledAt = DateTime.UtcNow,
      };
      db.MediaServerNodes.Add(nodeRow);
    }
    nodeRow.FsId = content.Node.FsId;
    nodeRow.OnvifId = content.Node.OnvifId;
    nodeRow.LoggerId = content.Node.LoggerId;
    nodeRow.RoiId = content.Node.RoiId;
    nodeRow.AnalyticsId = content.Node.AnalyticsId;
    nodeRow.Name = content.Node.Name;
    nodeRow.Address = content.Node.Address;
    nodeRow.MediaMtx = content.Node.MediaMtx;
    nodeRow.MediaMtxServerId = NullIfEmpty(content.Node.MediaMtxServerId);
    nodeRow.Active = true;
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    // Storages keyed by the local UUID; assignments map logical ids onto these rows.
    var desiredStorages = (content.Storages ?? [])
      .ToDictionary(s => Uuid(s.LocalStorageId, "local storage id"));
    var existingStorages = await db.Storages.ToListAsync(ct);
    var existingByLocal = existingStorages
      .GroupBy(s => Uuid(s.LocalStorageId, "local storage id"))
      .ToDictionary(g => g.Key, g => g.ToList());
    foreach (var desired in desiredStorages.Values)
    {
      var localId = Uuid(desired.LocalStorageId, "local storage id");
      if (existingByLocal.TryGetValue(localId, out var matches))
      {
        foreach (var match in matches)
        {
          if (!string.Equals(match.StorageId, localId.ToString("D"), StringComparison.Ordinal))
          {
            db.Storages.Remove(match);
            continue;
          }
          match.OwnerServerId = serverId;
          match.RootPath = desired.RootPath;
          match.ReservedBytes = desired.ReservedBytes;
          match.Disabled = desired.Disabled;
          match.LocalStorageId = localId.ToString("D");
        }
        if (matches.Any(m => string.Equals(m.StorageId, localId.ToString("D"), StringComparison.Ordinal)))
          continue;
      }
      db.Storages.Add(new DbStorage
      {
        StorageId = localId.ToString("D"),
        LocalStorageId = localId.ToString("D"),
        OwnerServerId = serverId,
        RootPath = desired.RootPath,
        ReservedBytes = desired.ReservedBytes,
        Disabled = desired.Disabled,
      });
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();
  }

  private static async Task SyncDevicesAsync(
    VmsCfgDbContext db, NodeConfigArtifactContent content,
    NodeConfigInvalidationTracker tracker, CancellationToken ct)
  {
    var desiredDevices = (content.Devices ?? [])
      .ToDictionary(d => Uuid(d.Id, "device id").ToString("D"), StringComparer.Ordinal);
    var existingDevices = await db.Devices.ToListAsync(ct);
    var existingById = existingDevices.ToDictionary(d => d.Id, StringComparer.Ordinal);
    foreach (var device in existingDevices)
    {
      if (!desiredDevices.TryGetValue(device.Id, out var desired))
      {
        db.Devices.Remove(device);
        continue;
      }
      device.Kind = desired.Kind;
      device.Integration = desired.Integration;
      device.Name = desired.Name;
      device.Enabled = desired.Enabled;
      device.Generation = desired.Generation;
      device.ConfigRevision = desired.ConfigRevision;
      device.InstanceAppId = NullIfEmpty(desired.InstanceAppId);
      device.Status = DeviceStatuses.Active;
      device.TrashedAt = null;
    }
    foreach (var desired in desiredDevices.Values)
    {
      var id = Uuid(desired.Id, "device id").ToString("D");
      if (existingById.ContainsKey(id))
        continue;
      db.Devices.Add(new DbDevice
      {
        Id = id,
        Kind = desired.Kind,
        Integration = desired.Integration,
        Name = desired.Name,
        Enabled = desired.Enabled,
        Generation = desired.Generation,
        ConfigRevision = desired.ConfigRevision,
        CreatedAt = DateTime.UtcNow,
        InstanceAppId = NullIfEmpty(desired.InstanceAppId),
        Status = DeviceStatuses.Active,
      });
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    var desiredConfigs = (content.DeviceConfigs ?? [])
      .ToDictionary(c => Uuid(c.DeviceId, "device config device id").ToString("D"), StringComparer.Ordinal);
    var existingConfigs = await db.DeviceConfigs.ToListAsync(ct);
    var existingConfigIds = existingConfigs.Select(c => c.DeviceId).ToHashSet(StringComparer.Ordinal);
    foreach (var config in existingConfigs)
    {
      if (!desiredConfigs.TryGetValue(config.DeviceId, out var desired))
      {
        db.DeviceConfigs.Remove(config);
        continue;
      }
      config.SchemaVersion = desired.SchemaVersion;
      config.Config = desired.Config.GetRawText();
    }
    foreach (var desired in desiredConfigs.Values)
    {
      var id = Uuid(desired.DeviceId, "device config device id").ToString("D");
      if (existingConfigIds.Contains(id))
        continue;
      db.DeviceConfigs.Add(new DbDeviceConfig
      {
        DeviceId = id,
        SchemaVersion = desired.SchemaVersion,
        Config = desired.Config.GetRawText(),
      });
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();
  }

  private static async Task SyncCamerasAsync(
    VmsCfgDbContext db, NodeConfigArtifactContent content, string serverId,
    NodeConfigInvalidationTracker tracker, CancellationToken ct)
  {
    var cameras = (content.Cameras ?? []).ToDictionary(
      c => Uuid(c.CameraId, "camera id").ToString("D"), StringComparer.Ordinal);
    var existingSetups = await db.CameraSetups.ToListAsync(ct);
    var existingSetupById = existingSetups.ToDictionary(c => c.CameraId, StringComparer.Ordinal);
    foreach (var setup in existingSetups)
    {
      if (!cameras.TryGetValue(setup.CameraId, out var desired))
      {
        db.CameraSetups.Remove(setup);
        continue;
      }
      ApplyCameraSetup(setup, desired, serverId);
    }
    foreach (var desired in cameras.Values)
    {
      var id = Uuid(desired.CameraId, "camera id").ToString("D");
      if (existingSetupById.ContainsKey(id))
        continue;
      var setup = new DbCameraSetup { CameraId = id };
      ApplyCameraSetup(setup, desired, serverId);
      db.CameraSetups.Add(setup);
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    var storageLocal = (content.Storages ?? []).ToDictionary(
      s => Uuid(s.StorageId, "storage id").ToString("D"),
      s => Uuid(s.LocalStorageId, "local storage id").ToString("D"),
      StringComparer.Ordinal);

    // Streams: preserve a local alarm lease unless a newer manual override revision arrives.
    var desiredStreams = new Dictionary<(string CameraId, string StreamName), NodeConfigCameraStream>();
    foreach (var camera in content.Cameras ?? [])
    {
      var cameraId = Uuid(camera.CameraId, "camera id").ToString("D");
      foreach (var stream in camera.Streams ?? [])
        desiredStreams[(cameraId, stream.StreamName)] = stream;
    }
    var existingStreams = await db.CameraStreams.ToListAsync(ct);
    var existingStreamMap = existingStreams.ToDictionary(s => (s.CameraId, s.StreamName));
    foreach (var stream in existingStreams)
    {
      if (!desiredStreams.TryGetValue((stream.CameraId, stream.StreamName), out var desired))
      {
        db.CameraStreams.Remove(stream);
        continue;
      }
      ApplyStream(stream, desired);
    }
    foreach (var (key, desired) in desiredStreams)
    {
      if (existingStreamMap.ContainsKey(key))
        continue;
      var stream = new DbCameraStream { CameraId = key.CameraId, StreamName = key.StreamName };
      ApplyStream(stream, desired);
      db.CameraStreams.Add(stream);
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    // Camera arming state: the artifact carries the effective flag for every camera.
    var desiredStates = cameras.Values.ToDictionary(
      c => Uuid(c.CameraId, "camera id").ToString("D"), c => c.Armed, StringComparer.Ordinal);
    var existingStates = await db.CameraStates.ToListAsync(ct);
    var existingStateIds = existingStates.Select(s => s.CameraId).ToHashSet(StringComparer.Ordinal);
    foreach (var state in existingStates)
    {
      if (desiredStates.TryGetValue(state.CameraId, out var armed))
        state.Armed = armed;
      else
        db.CameraStates.Remove(state);
    }
    foreach (var (cameraId, armed) in desiredStates)
    {
      if (existingStateIds.Contains(cameraId))
        continue;
      db.CameraStates.Add(new DbCameraState { CameraId = cameraId, Armed = armed });
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    // ONVIF event filters.
    var desiredFilters = new Dictionary<Guid, (string CameraId, NodeConfigOnvifFilter Filter)>();
    foreach (var camera in content.Cameras ?? [])
    {
      var cameraId = Uuid(camera.CameraId, "camera id").ToString("D");
      foreach (var filter in camera.OnvifFilters ?? [])
        desiredFilters[Uuid(filter.Id, "ONVIF filter id")] = (cameraId, filter);
    }
    var existingFilters = await db.OnvifAlarmFilters.ToListAsync(ct);
    var existingFilterIds = existingFilters.Select(f => f.Id).ToHashSet();
    foreach (var filter in existingFilters)
    {
      if (!desiredFilters.TryGetValue(filter.Id, out var entry))
      {
        db.OnvifAlarmFilters.Remove(filter);
        continue;
      }
      var desired = entry.Filter;
      filter.CameraId = entry.CameraId;
      filter.FilterText = desired.FilterText;
      filter.TimeoutSeconds = desired.TimeoutSeconds;
      filter.TextFilter = desired.TextFilter;
    }
    foreach (var (filterId, entry) in desiredFilters)
    {
      if (existingFilterIds.Contains(filterId))
        continue;
      db.OnvifAlarmFilters.Add(new DbOnvifAlarmFilter
      {
        Id = filterId,
        CameraId = entry.CameraId,
        FilterText = entry.Filter.FilterText,
        TimeoutSeconds = entry.Filter.TimeoutSeconds,
        TextFilter = entry.Filter.TextFilter,
      });
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    // ONVIF event subscriptions.
    var desiredSubscriptions = (content.Cameras ?? [])
      .Where(c => c.OnvifSubscription is not null)
      .ToDictionary(
        c => Uuid(c.CameraId, "camera id").ToString("D"),
        c => c.OnvifSubscription!, StringComparer.Ordinal);
    var existingSubscriptions = await db.OnvifEventSubscriptions.ToListAsync(ct);
    var existingSubscriptionIds = existingSubscriptions.Select(s => s.CameraId).ToHashSet(StringComparer.Ordinal);
    foreach (var subscription in existingSubscriptions)
    {
      if (!desiredSubscriptions.TryGetValue(subscription.CameraId, out var desired))
      {
        db.OnvifEventSubscriptions.Remove(subscription);
        continue;
      }
      subscription.Subscribed = desired.Subscribed;
      subscription.PollTimeoutSeconds = desired.PollTimeoutSeconds;
      subscription.MessageLimit = desired.MessageLimit;
    }
    foreach (var (cameraId, desired) in desiredSubscriptions)
    {
      if (existingSubscriptionIds.Contains(cameraId))
        continue;
      db.OnvifEventSubscriptions.Add(new DbOnvifEventSubscription
      {
        CameraId = cameraId,
        Subscribed = desired.Subscribed,
        PollTimeoutSeconds = desired.PollTimeoutSeconds,
        MessageLimit = desired.MessageLimit,
      });
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    // Camera parts (device_settings).
    var desiredParts = (content.Parts ?? []).ToDictionary(
      p => (Uuid(p.CameraId, "camera id").ToString("D"), p.Kind, p.Token),
      p => p);
    var existingParts = await db.DeviceSettings.ToListAsync(ct);
    var existingPartKeys = existingParts.Select(p => (p.CameraId, p.Kind, p.Token)).ToHashSet();
    foreach (var part in existingParts)
    {
      if (!desiredParts.TryGetValue((part.CameraId, part.Kind, part.Token), out var desired))
      {
        db.DeviceSettings.Remove(part);
        continue;
      }
      part.Name = desired.Name;
    }
    foreach (var (key, desired) in desiredParts)
    {
      if (existingPartKeys.Contains(key))
        continue;
      db.DeviceSettings.Add(new DbDeviceSettings
      {
        CameraId = key.Item1,
        Kind = key.Item2,
        Token = key.Item3,
        Name = desired.Name,
      });
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    // Analytics watches.
    var desiredWatches = (content.Cameras ?? [])
      .Where(c => c.Watch is not null)
      .ToDictionary(
        c => Uuid(c.CameraId, "camera id").ToString("D"),
        c => c.Watch!, StringComparer.Ordinal);
    var existingWatches = await db.AnalyticsWatches.ToListAsync(ct);
    var existingWatchIds = existingWatches.Select(w => w.CameraId).ToHashSet(StringComparer.Ordinal);
    foreach (var watch in existingWatches)
    {
      if (!desiredWatches.TryGetValue(watch.CameraId, out var desired))
      {
        db.AnalyticsWatches.Remove(watch);
        continue;
      }
      watch.StreamName = desired.StreamName;
      watch.Enabled = desired.Enabled;
      watch.Classes = desired.Classes;
      watch.MinConfidence = desired.MinConfidence;
      watch.SampleFps = desired.SampleFps;
      watch.AttachDebugCrops = desired.AttachDebugCrops;
      watch.TimeoutSeconds = desired.TimeoutSeconds;
      watch.StoreEmbeddings = desired.StoreEmbeddings;
    }
    foreach (var (cameraId, desired) in desiredWatches)
    {
      if (existingWatchIds.Contains(cameraId))
        continue;
      db.AnalyticsWatches.Add(new DbAnalyticsWatch
      {
        CameraId = cameraId,
        StreamName = desired.StreamName,
        Enabled = desired.Enabled,
        Classes = desired.Classes,
        MinConfidence = desired.MinConfidence,
        SampleFps = desired.SampleFps,
        AttachDebugCrops = desired.AttachDebugCrops,
        TimeoutSeconds = desired.TimeoutSeconds,
        StoreEmbeddings = desired.StoreEmbeddings,
      });
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    // PTZ calibration and tracking policy.
    var desiredCalibrations = (content.Cameras ?? [])
      .Where(c => c.PtzCalibration is not null)
      .ToDictionary(
        c => Uuid(c.CameraId, "camera id").ToString("D"),
        c => c.PtzCalibration!, StringComparer.Ordinal);
    var existingCalibrations = await db.PtzCalibrations.ToListAsync(ct);
    var existingCalibrationIds = existingCalibrations.Select(c => c.CameraId).ToHashSet(StringComparer.Ordinal);
    foreach (var calibration in existingCalibrations)
    {
      if (!desiredCalibrations.TryGetValue(calibration.CameraId, out var desired))
      {
        db.PtzCalibrations.Remove(calibration);
        continue;
      }
      calibration.PanDx = desired.PanDx;
      calibration.PanDy = desired.PanDy;
      calibration.TiltDx = desired.TiltDx;
      calibration.TiltDy = desired.TiltDy;
      calibration.Confidence = desired.Confidence;
      calibration.CalibratedAt = desired.CalibratedAt;
      calibration.Method = desired.Method;
    }
    foreach (var (cameraId, desired) in desiredCalibrations)
    {
      if (existingCalibrationIds.Contains(cameraId))
        continue;
      db.PtzCalibrations.Add(new DbPtzCalibration
      {
        CameraId = cameraId,
        PanDx = desired.PanDx,
        PanDy = desired.PanDy,
        TiltDx = desired.TiltDx,
        TiltDy = desired.TiltDy,
        Confidence = desired.Confidence,
        CalibratedAt = desired.CalibratedAt,
        Method = desired.Method,
      });
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    var desiredPolicies = (content.Cameras ?? [])
      .Where(c => c.PtzTrackingPolicy is not null)
      .ToDictionary(
        c => Uuid(c.CameraId, "camera id").ToString("D"),
        c => c.PtzTrackingPolicy!, StringComparer.Ordinal);
    var existingPolicies = await db.PtzTrackingPolicies.ToListAsync(ct);
    var existingPolicyIds = existingPolicies.Select(p => p.CameraId).ToHashSet(StringComparer.Ordinal);
    foreach (var policy in existingPolicies)
    {
      if (!desiredPolicies.TryGetValue(policy.CameraId, out var desired))
      {
        db.PtzTrackingPolicies.Remove(policy);
        continue;
      }
      policy.Enabled = desired.Enabled;
      policy.Kinds = desired.Kinds;
      policy.Sources = desired.Sources;
      policy.MasterCameraId = NullIfEmpty(desired.MasterCameraId);
    }
    foreach (var (cameraId, desired) in desiredPolicies)
    {
      if (existingPolicyIds.Contains(cameraId))
        continue;
      db.PtzTrackingPolicies.Add(new DbPtzTrackingPolicy
      {
        CameraId = cameraId,
        Enabled = desired.Enabled,
        Kinds = desired.Kinds,
        Sources = desired.Sources,
        MasterCameraId = NullIfEmpty(desired.MasterCameraId),
      });
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    // PTZ slave bindings and their marked points.
    var desiredBindings = (content.Cameras ?? [])
      .Where(c => c.PtzSlaveBinding is not null)
      .ToDictionary(
        c => Uuid(c.PtzSlaveBinding!.SlaveCameraId, "camera id").ToString("D"),
        c => c.PtzSlaveBinding!, StringComparer.Ordinal);
    var existingBindings = await db.PtzSlaveBindings.Include(b => b.Points).ToListAsync(ct);
    var existingBindingMap = existingBindings.ToDictionary(b => b.SlaveCameraId, StringComparer.Ordinal);
    foreach (var binding in existingBindings)
    {
      if (!desiredBindings.TryGetValue(binding.SlaveCameraId, out var desired))
      {
        db.PtzSlaveBindings.Remove(binding);
        continue;
      }
      binding.MasterCameraId = Uuid(desired.MasterCameraId, "camera id").ToString("D");
      binding.Method = desired.Method;
      binding.CalibratedAt = desired.CalibratedAt;
      var desiredPoints = (desired.Points ?? []).ToDictionary(p => p.Ordinal);
      foreach (var point in binding.Points)
      {
        if (desiredPoints.TryGetValue(point.Ordinal, out var desiredPoint))
          ApplyBindingPoint(point, desiredPoint);
        else
          db.PtzSlaveBindingPoints.Remove(point);
      }
      var existingOrdinals = binding.Points.Select(p => p.Ordinal).ToHashSet();
      foreach (var desiredPoint in desiredPoints.Values)
      {
        if (existingOrdinals.Contains(desiredPoint.Ordinal))
          continue;
        var point = new DbPtzSlaveBindingPoint { SlaveCameraId = binding.SlaveCameraId, Ordinal = desiredPoint.Ordinal };
        ApplyBindingPoint(point, desiredPoint);
        binding.Points.Add(point);
        db.PtzSlaveBindingPoints.Add(point);
      }
    }
    foreach (var (slaveId, desired) in desiredBindings)
    {
      if (existingBindingMap.ContainsKey(slaveId))
        continue;
      var binding = new DbPtzSlaveBinding
      {
        SlaveCameraId = slaveId,
        MasterCameraId = Uuid(desired.MasterCameraId, "camera id").ToString("D"),
        Method = desired.Method,
        CalibratedAt = desired.CalibratedAt,
      };
      foreach (var desiredPoint in desired.Points ?? [])
      {
        var point = new DbPtzSlaveBindingPoint { SlaveCameraId = slaveId, Ordinal = desiredPoint.Ordinal };
        ApplyBindingPoint(point, desiredPoint);
        binding.Points.Add(point);
        db.PtzSlaveBindingPoints.Add(point);
      }
      db.PtzSlaveBindings.Add(binding);
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    // Camera schedules.
    var desiredCameraSchedules = (content.Cameras ?? [])
      .SelectMany(c => (c.ScheduleIds ?? []).Select(sid => (
        CameraId: Uuid(c.CameraId, "camera id").ToString("D"),
        ScheduleId: Uuid(sid, "recording schedule id"))))
      .ToHashSet();
    var existingCameraSchedules = await db.CameraSchedules.ToListAsync(ct);
    var existingCameraScheduleKeys = existingCameraSchedules
      .Select(x => (x.CameraId, x.ScheduleId)).ToHashSet();
    foreach (var assignment in existingCameraSchedules)
    {
      if (!desiredCameraSchedules.Contains((assignment.CameraId, assignment.ScheduleId)))
        db.CameraSchedules.Remove(assignment);
    }
    foreach (var (cameraId, scheduleId) in desiredCameraSchedules)
    {
      if (existingCameraScheduleKeys.Contains((cameraId, scheduleId)))
        continue;
      db.CameraSchedules.Add(new DbCameraSchedule { CameraId = cameraId, ScheduleId = scheduleId });
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    // Camera storage assignments: map the Site's logical storage id to the local UUID.
    var desiredAssignments = new Dictionary<(string CameraId, string StorageId), int>();
    foreach (var camera in content.Cameras ?? [])
    {
      var cameraId = Uuid(camera.CameraId, "camera id").ToString("D");
      foreach (var assignment in camera.StorageAssignments ?? [])
      {
        var logicalId = Uuid(assignment.StorageId, "storage id").ToString("D");
        desiredAssignments[(cameraId, storageLocal[logicalId])] = assignment.Priority;
      }
    }
    var existingAssignments = await db.CameraStorages.ToListAsync(ct);
    var existingAssignmentKeys = existingAssignments.Select(a => (a.CameraId, a.StorageId)).ToHashSet();
    foreach (var assignment in existingAssignments)
    {
      if (!desiredAssignments.TryGetValue((assignment.CameraId, assignment.StorageId), out var priority))
      {
        db.CameraStorages.Remove(assignment);
        continue;
      }
      assignment.Priority = priority;
    }
    foreach (var ((cameraId, localStorageId), priority) in desiredAssignments)
    {
      if (existingAssignmentKeys.Contains((cameraId, localStorageId)))
        continue;
      db.CameraStorages.Add(new DbCameraStorage
      {
        CameraId = cameraId,
        StorageId = localStorageId,
        Priority = priority,
      });
    }
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();
  }

  private static async Task CleanupAsync(
    VmsCfgDbContext db, NodeConfigArtifactContent content,
    NodeConfigInvalidationTracker tracker, CancellationToken ct)
  {
    var desiredProfiles = (content.RecordingProfiles ?? [])
      .Select(p => Uuid(p.Id, "recording profile id")).ToHashSet();
    var profiles = await db.RecordingProfiles.ToListAsync(ct);
    foreach (var profile in profiles.Where(p => !desiredProfiles.Contains(p.Id)))
      db.RecordingProfiles.Remove(profile);
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    var desiredSchedules = (content.RecordingSchedules ?? [])
      .Select(s => Uuid(s.Id, "recording schedule id")).ToHashSet();
    var schedules = await db.RecordingSchedules.ToListAsync(ct);
    foreach (var schedule in schedules.Where(s => !desiredSchedules.Contains(s.Id)))
      db.RecordingSchedules.Remove(schedule);
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    var desiredMtx = (content.MediaMtxServers ?? [])
      .Select(s => Uuid(s.Id, "MediaMTX server id").ToString("D"))
      .ToHashSet(StringComparer.Ordinal);
    var mtxServers = await db.MediaMtxServers.ToListAsync(ct);
    foreach (var server in mtxServers.Where(s => !desiredMtx.Contains(s.Id)))
      db.MediaMtxServers.Remove(server);
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();

    var desiredStorages = (content.Storages ?? [])
      .Select(s => Uuid(s.LocalStorageId, "local storage id").ToString("D"))
      .ToHashSet(StringComparer.Ordinal);
    var storages = await db.Storages.ToListAsync(ct);
    foreach (var storage in storages.Where(s => !desiredStorages.Contains(s.StorageId)))
      db.Storages.Remove(storage);
    await SaveAndTrackAsync(db, tracker, ct);
    db.ChangeTracker.Clear();
  }

  private static async Task ClearLocalGenerationRowsAsync(VmsCfgDbContext db, CancellationToken ct)
  {
    // Declarative writes fire the Site generation triggers carried by the shared schema; the
    // Node keeps its applied generation in node_config_state, not in the Site's append-only table.
    await db.NodeConfigGenerations.ExecuteDeleteAsync(ct);
  }

  private static void ApplyWindow(
    DbRecordingScheduleWindow target, NodeConfigRecordingScheduleWindow desired, Guid scheduleId)
  {
    target.ScheduleId = scheduleId;
    target.Kind = desired.Kind;
    target.DayOfWeek = desired.DayOfWeek;
    target.DateValue = string.IsNullOrWhiteSpace(desired.Date)
      ? null
      : DateOnly.ParseExact(desired.Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    target.StartSecond = desired.StartSecond;
    target.EndSecond = desired.EndSecond;
  }

  private static void ApplyMediaMtx(DbMediaMtxServer target, NodeConfigMediaMtxServer desired)
  {
    target.Name = desired.Name;
    target.Host = desired.Host;
    target.WebrtcHost = desired.WebrtcHost;
    target.RtspPort = desired.RtspPort;
    target.WebrtcPort = desired.WebrtcPort;
    target.ApiPort = desired.ApiPort;
    target.StunUrl = desired.StunUrl;
    target.ServerId = NullIfEmpty(desired.ServerId);
    target.PublishUser = desired.PublishUser;
    target.PublishPass = desired.PublishPass;
    target.ReadUser = desired.ReadUser;
    target.ReadPass = desired.ReadPass;
    target.TranscodeHevc = desired.TranscodeHevc;
    target.External = desired.External;
    target.SharedAcrossSites = desired.SharedAcrossSites;
    target.SitePrefix = desired.SitePrefix;
  }

  private static void ApplyCameraSetup(DbCameraSetup target, NodeConfigCamera desired, string serverId)
  {
    target.ServerId = serverId;
    target.CredUser = desired.CredUser;
    target.CredPass = desired.CredPass;
    target.OnvifIp = desired.OnvifIp;
    target.OnvifPort = desired.OnvifPort;
    target.OnvifXaddr = desired.OnvifXaddr;
    target.MediaMtxServerId = NullIfEmpty(desired.MediaMtxServerId);
    target.Name = desired.Name;
    target.EdgeBackfillStream = desired.EdgeBackfillStream;
    target.RoiTranscode = desired.RoiTranscode;
    target.RoiDelayHours = desired.RoiDelayHours;
    target.RoiMinCoverage = desired.RoiMinCoverage;
    target.RoiMaxCoverage = desired.RoiMaxCoverage;
    target.OnvifMetadataDisabled = desired.OnvifMetadataDisabled;
    target.HasTelemetry = desired.HasTelemetry;
    target.GeoFromDevice = desired.GeoFromDevice;
    target.StoreTracks = desired.StoreTracks;
    target.AssignmentRevision = desired.AssignmentRevision > long.MaxValue
      ? throw new NodeConfigApplyRejectedException(
        $"camera '{desired.CameraId}' assignment revision is out of range")
      : (long)desired.AssignmentRevision;
  }

  private static void ApplyStream(DbCameraStream target, NodeConfigCameraStream desired)
  {
    if (target.OverrideRevision > (long)desired.OverrideRevision)
      throw new NodeConfigApplyRejectedException(
        $"camera '{target.CameraId}' stream '{target.StreamName}' override revision " +
        $"{desired.OverrideRevision} goes backwards from local revision {target.OverrideRevision}");
    var clearAlarmLease = (long)desired.OverrideRevision > target.OverrideRevision;
    target.ProfileToken = desired.ProfileToken;
    target.Path = desired.Path;
    target.WebRtc = desired.WebRtc;
    target.RecordingProfileId = string.IsNullOrWhiteSpace(desired.RecordingProfileId)
      ? null
      : Uuid(desired.RecordingProfileId, "recording profile id");
    target.OverrideProfileId = string.IsNullOrWhiteSpace(desired.OverrideProfileId)
      ? null
      : Uuid(desired.OverrideProfileId, "recording profile id");
    target.OverrideRevision = (long)desired.OverrideRevision;
    target.Disabled = desired.Disabled;
    target.Recordable = desired.Recordable;
    target.DeclaredWidth = desired.DeclaredWidth;
    target.DeclaredHeight = desired.DeclaredHeight;
    if (clearAlarmLease)
      target.AlarmOverrideUntil = null;
  }

  private static void ApplyBindingPoint(
    DbPtzSlaveBindingPoint target, NodeConfigPtzSlaveBindingPoint desired)
  {
    target.MasterX = desired.MasterX;
    target.MasterY = desired.MasterY;
    target.Pan = desired.Pan;
    target.Tilt = desired.Tilt;
    target.PresetToken = desired.PresetToken;
    target.PresetName = desired.PresetName;
  }

  private static Guid Uuid(string? value, string what) =>
    Guid.TryParse(value, out var id)
      ? id
      : throw new NodeConfigApplyRejectedException($"{what} '{value}' is not a UUID");

  private static string? NullIfEmpty(string? value) =>
    string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
