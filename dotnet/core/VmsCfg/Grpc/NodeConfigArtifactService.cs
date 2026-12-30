using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace VmsCfg;

/// <summary>Descriptor of one immutable node configuration artifact.</summary>
public sealed record NodeConfigArtifactInfo(
  string AuthorityId,
  string MembershipId,
  string ServerId,
  long Generation,
  int SchemaVersion,
  long Length,
  string Sha256,
  byte[] WrappedKey,
  byte[] Nonce,
  long CiphertextLength);

/// <summary>An artifact's descriptor and encrypted ciphertext for chunked delivery.</summary>
public sealed record NodeConfigArtifactDownload(
  NodeConfigArtifactInfo Descriptor,
  byte[] Ciphertext);

/// <summary>
/// Builds the immutable per-node configuration artifact of plan 47d §1 from one repeatable-read
/// snapshot of the Site's ta_cfg, encrypts it for the node's active link membership, and stores
/// only the ciphertext envelope. The same (authority, membership, server, generation) slot always
/// returns the first saved byte set; a second, different byte set for that slot is an integrity
/// error. Reads never call export RPCs with side effects such as MediaMTX auto-assignment.
/// </summary>
public sealed class NodeConfigArtifactService(
  IDbContextFactory<VmsCfgDbContext> dbFactory,
  NpgsqlDataSource dataSource,
  ILogger<NodeConfigArtifactService> logger)
{
  public const int SchemaVersion = 1;
  public const int MaxChunkBytes = 1024 * 1024;
  private const string CameraKind = "camera";
  private const string ActiveStatus = "active";

  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    WriteIndented = false,
    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
  };

  public Task<NodeConfigArtifactInfo> PrepareAsync(string serverId, CancellationToken ct) =>
    PrepareAsync(serverId, afterSnapshot: null, ct);

  internal async Task<NodeConfigArtifactInfo> PrepareAsync(
    string serverId,
    Func<CancellationToken, Task>? afterSnapshot,
    CancellationToken ct)
  {
    serverId = serverId?.Trim() ?? string.Empty;
    if (serverId.Length == 0)
      throw new InvalidOperationException("server_id must not be empty");

    NodeConfigArtifactContent content;
    DbLinkMembership membership;

    await using (var db = await dbFactory.CreateDbContextAsync(ct))
    await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct))
    {
      // The first read establishes the snapshot, so every table below sees one committed state
      // even when declaration writes land while the artifact is being assembled.
      var generation = await db.NodeConfigGenerations.AsNoTracking()
        .LongCountAsync(g => g.ServerId == serverId, ct);
      if (afterSnapshot is not null)
        await afterSnapshot(ct);

      var memberships = await db.LinkMemberships.AsNoTracking()
        .Where(m => m.MemberId == serverId && m.Active)
        .OrderBy(m => m.AuthorityId).ThenBy(m => m.MembershipId)
        .ToListAsync(ct);
      if (memberships.Count == 0)
        throw new InvalidOperationException($"Node '{serverId}' has no active link membership");
      if (memberships.Count > 1)
        throw new InvalidOperationException(
          $"Node '{serverId}' has more than one active link membership; the artifact scope is ambiguous");
      membership = memberships[0];
      if (string.IsNullOrWhiteSpace(membership.RecipientPublicKey))
        throw new InvalidOperationException(
          $"Node '{serverId}' has no recipient public key in its active link membership");

      var node = await db.MediaServerNodes.AsNoTracking()
        .SingleOrDefaultAsync(n => n.ServerId == serverId, ct)
        ?? throw new InvalidOperationException($"Node '{serverId}' is not registered in the Site");
      if (!node.Active)
        throw new InvalidOperationException($"Node '{serverId}' is not active");

      content = await BuildContentAsync(db, serverId, membership, node, generation, ct);
      await tx.CommitAsync(ct);
    }

    var plaintext = JsonSerializer.SerializeToUtf8Bytes(content, JsonOptions);
    var sha256 = Convert.ToHexString(SHA256.HashData(plaintext)).ToLowerInvariant();
    var associatedData = NodeConfigArtifactCipher.AssociatedData(
      membership.AuthorityId, membership.MembershipId, serverId, content.Generation,
      SchemaVersion, plaintext.LongLength, sha256);
    var envelope = NodeConfigArtifactCipher.Encrypt(
      plaintext, membership.RecipientPublicKey, associatedData);
    var descriptor = new NodeConfigArtifactInfo(
      membership.AuthorityId, membership.MembershipId, serverId, content.Generation,
      SchemaVersion, plaintext.LongLength, sha256,
      envelope.WrappedKey, envelope.Nonce, envelope.Ciphertext.LongLength);

    var saved = await SaveImmutableAsync(descriptor, envelope.Ciphertext, ct);
    logger.LogInformation(
      "Node config artifact prepared for '{ServerId}' generation {Generation} ({Length} bytes, sha256 {Sha256})",
      serverId, saved.Generation, saved.Length, saved.Sha256);
    return saved;
  }

  /// <summary>
  /// Reads the encrypted artifact and descriptors for an active membership. The ciphertext is
  /// returned unchanged; callers fetch it in bounded chunks and only the node can decrypt it.
  /// </summary>
  public async Task<NodeConfigArtifactDownload> OpenDownloadAsync(
    string authorityId, string membershipId, string serverId, long generation, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(authorityId) || string.IsNullOrWhiteSpace(membershipId) ||
        string.IsNullOrWhiteSpace(serverId) || generation < 0)
      throw new InvalidOperationException("artifact scope is incomplete");

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var active = await db.LinkMemberships.AsNoTracking().AnyAsync(
      m => m.AuthorityId == authorityId && m.MembershipId == membershipId &&
           m.MemberId == serverId && m.Active, ct);
    if (!active)
      throw new InvalidOperationException("link membership is not current and active");

    var row = await db.NodeConfigArtifacts.AsNoTracking().SingleOrDefaultAsync(
      a => a.AuthorityId == authorityId && a.MembershipId == membershipId &&
           a.ServerId == serverId && a.Generation == generation, ct)
      ?? throw new KeyNotFoundException(
        $"node config artifact for '{serverId}' generation {generation} does not exist");

    var descriptor = new NodeConfigArtifactInfo(
      row.AuthorityId, row.MembershipId, row.ServerId, row.Generation,
      row.SchemaVersion, row.Length, row.Sha256,
      row.WrappedKey, row.Nonce, row.Ciphertext.LongLength);
    return new NodeConfigArtifactDownload(descriptor, row.Ciphertext);
  }

  private async Task<NodeConfigArtifactInfo> SaveImmutableAsync(
    NodeConfigArtifactInfo descriptor, byte[] ciphertext, CancellationToken ct)
  {
    await using var connection = await dataSource.OpenConnectionAsync(ct);
    await using (var insert = new NpgsqlCommand("""
      INSERT INTO node_config_artifact (
        authority_id, membership_id, server_id, generation, schema_version,
        length, sha256, wrapped_key, nonce, ciphertext)
      VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
      ON CONFLICT (authority_id, membership_id, server_id, generation) DO NOTHING;
      """, connection))
    {
      insert.Parameters.AddWithValue(descriptor.AuthorityId);
      insert.Parameters.AddWithValue(descriptor.MembershipId);
      insert.Parameters.AddWithValue(descriptor.ServerId);
      insert.Parameters.AddWithValue(descriptor.Generation);
      insert.Parameters.AddWithValue(descriptor.SchemaVersion);
      insert.Parameters.AddWithValue(descriptor.Length);
      insert.Parameters.AddWithValue(descriptor.Sha256);
      insert.Parameters.AddWithValue(descriptor.WrappedKey);
      insert.Parameters.AddWithValue(descriptor.Nonce);
      insert.Parameters.AddWithValue(ciphertext);
      await insert.ExecuteNonQueryAsync(ct);
    }

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var existing = await db.NodeConfigArtifacts.AsNoTracking().SingleAsync(
      a => a.AuthorityId == descriptor.AuthorityId &&
           a.MembershipId == descriptor.MembershipId &&
           a.ServerId == descriptor.ServerId &&
           a.Generation == descriptor.Generation, ct);
    if (!string.Equals(existing.Sha256, descriptor.Sha256, StringComparison.Ordinal) ||
        existing.Length != descriptor.Length ||
        existing.SchemaVersion != descriptor.SchemaVersion)
    {
      throw new InvalidOperationException(
        $"node config artifact for '{descriptor.ServerId}' generation {descriptor.Generation} " +
        "already exists with different content");
    }
    return new NodeConfigArtifactInfo(
      existing.AuthorityId, existing.MembershipId, existing.ServerId, existing.Generation,
      existing.SchemaVersion, existing.Length, existing.Sha256,
      existing.WrappedKey, existing.Nonce, existing.Ciphertext.LongLength);
  }

  private async Task<NodeConfigArtifactContent> BuildContentAsync(
    VmsCfgDbContext db,
    string serverId,
    DbLinkMembership membership,
    DbMediaServerNode node,
    long generation,
    CancellationToken ct)
  {
    var cameraRows = await (
      from c in db.CameraSetups.AsNoTracking()
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      orderby c.CameraId
      select new { Setup = c, Device = d }).ToListAsync(ct);

    var placedInstances = await (
      from i in db.IntegrationInstances.AsNoTracking()
      join p in db.IntegrationInstancePlacements.AsNoTracking() on i.AppId equals p.AppId
      where p.DeploymentNode == serverId
      orderby i.IntegrationId, i.AppId
      select i).ToListAsync(ct);
    var placedAppIds = placedInstances.Select(i => i.AppId).Distinct(StringComparer.Ordinal).ToList();

    var placedDevices = placedAppIds.Count == 0
      ? []
      : await db.Devices.AsNoTracking()
          .Where(d => d.Status == ActiveStatus && d.Kind != CameraKind &&
                      d.InstanceAppId != null && placedAppIds.Contains(d.InstanceAppId))
          .OrderBy(d => d.Id).ToListAsync(ct);
    var devices = cameraRows.Select(x => x.Device)
      .Concat(placedDevices)
      .GroupBy(d => d.Id, StringComparer.Ordinal)
      .Select(g => g.First())
      .OrderBy(d => d.Id, StringComparer.Ordinal)
      .ToList();

    var configurableDeviceIds = devices.Where(d => d.Kind != CameraKind).Select(d => d.Id).ToList();
    var deviceConfigs = configurableDeviceIds.Count == 0
      ? []
      : await db.DeviceConfigs.AsNoTracking()
          .Where(c => configurableDeviceIds.Contains(c.DeviceId))
          .OrderBy(c => c.DeviceId).ToListAsync(ct);

    var streams = await (
      from s in db.CameraStreams.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on s.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      orderby s.CameraId, s.StreamName
      select s).ToListAsync(ct);

    var onvifFilters = await (
      from f in db.OnvifAlarmFilters.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on f.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      orderby f.CameraId, f.Id
      select f).ToListAsync(ct);

    var onvifSubscriptions = await (
      from s in db.OnvifEventSubscriptions.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on s.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      select s).ToListAsync(ct);

    var cameraStates = await (
      from s in db.CameraStates.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on s.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      select s).ToListAsync(ct);

    var parts = await (
      from p in db.DeviceSettings.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on p.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      orderby p.CameraId, p.Kind, p.Token
      select p).ToListAsync(ct);

    var watches = await (
      from w in db.AnalyticsWatches.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on w.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      select w).ToListAsync(ct);

    var calibrations = await (
      from p in db.PtzCalibrations.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on p.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      select p).ToListAsync(ct);

    var trackingPolicies = await (
      from p in db.PtzTrackingPolicies.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on p.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      select p).ToListAsync(ct);

    var bindings = await (
      from b in db.PtzSlaveBindings.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on b.SlaveCameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      select b).ToListAsync(ct);
    var slaveIds = bindings.Select(b => b.SlaveCameraId).ToList();
    var bindingPoints = slaveIds.Count == 0
      ? []
      : await db.PtzSlaveBindingPoints.AsNoTracking()
          .Where(p => slaveIds.Contains(p.SlaveCameraId))
          .OrderBy(p => p.SlaveCameraId).ThenBy(p => p.Ordinal)
          .ToListAsync(ct);

    var cameraSchedules = await (
      from a in db.CameraSchedules.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on a.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      orderby a.CameraId, a.ScheduleId
      select a).ToListAsync(ct);
    var scheduleIds = cameraSchedules.Select(a => a.ScheduleId).Distinct().ToList();
    var schedules = scheduleIds.Count == 0
      ? []
      : await db.RecordingSchedules.AsNoTracking()
          .Where(s => scheduleIds.Contains(s.Id))
          .Include(s => s.Windows)
          .OrderBy(s => s.Id)
          .ToListAsync(ct);

    var profileIds = streams
      .Select(s => s.RecordingProfileId)
      .Concat(streams.Where(s => s.AlarmOverrideUntil is null).Select(s => s.OverrideProfileId))
      .Where(id => id.HasValue)
      .Select(id => id!.Value)
      .Distinct()
      .ToList();
    var profiles = await db.RecordingProfiles.AsNoTracking()
      .Where(p => p.IsBuiltin || profileIds.Contains(p.Id))
      .OrderBy(p => p.Id)
      .ToListAsync(ct);

    var storages = await db.Storages.AsNoTracking()
      .Where(s => s.OwnerServerId == serverId)
      .OrderBy(s => s.StorageId)
      .ToListAsync(ct);
    var cameraStorage = await (
      from a in db.CameraStorages.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on a.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      join s in db.Storages.AsNoTracking() on a.StorageId equals s.StorageId
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus &&
            s.OwnerServerId == serverId
      orderby a.CameraId, a.Priority, a.StorageId
      select a).ToListAsync(ct);

    // MediaMTX catalog rows are included only for destinations this node actually needs: its
    // default and explicit camera overrides. Every selection must be allowed for this node.
    var neededMediaMtxIds = new HashSet<string>(StringComparer.Ordinal);
    var nodeDefaultMediaMtx = MediaMtxDestination.NonEmpty(node.MediaMtxServerId);
    if (nodeDefaultMediaMtx is not null)
      neededMediaMtxIds.Add(nodeDefaultMediaMtx);
    foreach (var camera in cameraRows)
    {
      var explicitId = MediaMtxDestination.NonEmpty(camera.Setup.MediaMtxServerId);
      if (explicitId is not null)
        neededMediaMtxIds.Add(explicitId);
    }
    var neededMediaMtx = neededMediaMtxIds.OrderBy(id => id, StringComparer.Ordinal).ToList();
    var mediaMtxRows = neededMediaMtx.Count == 0
      ? []
      : await db.MediaMtxServers.AsNoTracking()
          .Where(s => neededMediaMtx.Contains(s.Id))
          .OrderBy(s => s.Id).ToListAsync(ct);
    var mediaMtxById = mediaMtxRows.ToDictionary(s => s.Id, StringComparer.Ordinal);
    if (nodeDefaultMediaMtx is not null)
    {
      if (!mediaMtxById.TryGetValue(nodeDefaultMediaMtx, out var selected))
        throw new InvalidOperationException(
          $"Node '{serverId}' default MediaMTX server '{nodeDefaultMediaMtx}' does not exist");
      if (!MediaMtxDestination.IsAllowedForNode(selected.ServerId, serverId))
        throw new InvalidOperationException(
          $"Node '{serverId}' default MediaMTX server '{nodeDefaultMediaMtx}' belongs to node '{selected.ServerId}'");
    }
    foreach (var camera in cameraRows)
    {
      var explicitId = MediaMtxDestination.NonEmpty(camera.Setup.MediaMtxServerId);
      if (explicitId is null)
        continue;
      if (!mediaMtxById.TryGetValue(explicitId, out var selected))
        throw new InvalidOperationException(
          $"Camera '{camera.Setup.CameraId}' MediaMTX server '{explicitId}' does not exist");
      if (!MediaMtxDestination.IsAllowedForNode(selected.ServerId, serverId))
        throw new InvalidOperationException(
          $"Camera '{camera.Setup.CameraId}' MediaMTX server '{explicitId}' belongs to node '{selected.ServerId}'");
    }

    var integrationIds = placedInstances.Select(i => i.IntegrationId)
      .Concat(devices.Select(d => d.Integration))
      .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();
    var manifests = integrationIds.Count == 0
      ? []
      : await db.IntegrationManifests.AsNoTracking()
          .Where(m => integrationIds.Contains(m.IntegrationId))
          .OrderBy(m => m.IntegrationId).ToListAsync(ct);

    var streamsByCamera = streams.GroupBy(s => s.CameraId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
    var filtersByCamera = onvifFilters.GroupBy(f => f.CameraId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
    var subscriptionsByCamera = onvifSubscriptions.ToDictionary(s => s.CameraId, StringComparer.Ordinal);
    var statesByCamera = cameraStates.ToDictionary(s => s.CameraId, StringComparer.Ordinal);
    var watchByCamera = watches.ToDictionary(w => w.CameraId, StringComparer.Ordinal);
    var calibrationByCamera = calibrations.ToDictionary(c => c.CameraId, StringComparer.Ordinal);
    var policyByCamera = trackingPolicies.ToDictionary(p => p.CameraId, StringComparer.Ordinal);
    var bindingByCamera = bindings.ToDictionary(b => b.SlaveCameraId, StringComparer.Ordinal);
    var pointsByCamera = bindingPoints.GroupBy(p => p.SlaveCameraId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
    var schedulesByCamera = cameraSchedules.GroupBy(a => a.CameraId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.Select(a => a.ScheduleId.ToString()).OrderBy(id => id, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
    var storageByCamera = cameraStorage.GroupBy(a => a.CameraId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

    var cameras = cameraRows.Select(camera =>
    {
      var setup = camera.Setup;
      var explicitId = MediaMtxDestination.NonEmpty(setup.MediaMtxServerId);
      var effectiveId = MediaMtxDestination.ResolveEffectiveServerId(
        explicitId, nodeDefaultMediaMtx, id => mediaMtxById.ContainsKey(id));
      subscriptionsByCamera.TryGetValue(setup.CameraId, out var subscription);
      watchByCamera.TryGetValue(setup.CameraId, out var watch);
      calibrationByCamera.TryGetValue(setup.CameraId, out var calibration);
      policyByCamera.TryGetValue(setup.CameraId, out var policy);
      bindingByCamera.TryGetValue(setup.CameraId, out var binding);
      return new NodeConfigCamera
      {
        CameraId = setup.CameraId,
        ServerId = setup.ServerId,
        Name = setup.Name,
        CredUser = setup.CredUser,
        CredPass = setup.CredPass,
        OnvifIp = setup.OnvifIp,
        OnvifPort = setup.OnvifPort,
        OnvifXaddr = setup.OnvifXaddr,
        MediaMtxServerId = explicitId,
        EffectiveMediaMtxServerId = effectiveId,
        EdgeBackfillStream = setup.EdgeBackfillStream,
        RoiTranscode = setup.RoiTranscode,
        RoiDelayHours = setup.RoiDelayHours,
        RoiMinCoverage = setup.RoiMinCoverage,
        RoiMaxCoverage = setup.RoiMaxCoverage,
        OnvifMetadataDisabled = setup.OnvifMetadataDisabled,
        HasTelemetry = setup.HasTelemetry,
        GeoFromDevice = setup.GeoFromDevice,
        StoreTracks = setup.StoreTracks,
        Armed = statesByCamera.TryGetValue(setup.CameraId, out var state) && state.Armed,
        Streams = streamsByCamera.TryGetValue(setup.CameraId, out var cameraStreams)
          ? cameraStreams.Select(s => new NodeConfigCameraStream
          {
            StreamName = s.StreamName,
            ProfileToken = s.ProfileToken,
            Path = s.Path,
            WebRtc = s.WebRtc,
            RecordingProfileId = s.RecordingProfileId?.ToString(),
            // The current schema shares override_profile_id between a manual override and an
            // active alarm override; serializing only the manual one keeps alarm runtime state
            // out of the artifact until plan 47d splits the two columns.
            OverrideProfileId = s.AlarmOverrideUntil is null ? s.OverrideProfileId?.ToString() : null,
            Disabled = s.Disabled,
            Recordable = s.Recordable,
            DeclaredWidth = s.DeclaredWidth,
            DeclaredHeight = s.DeclaredHeight,
          }).ToList()
          : [],
        OnvifFilters = filtersByCamera.TryGetValue(setup.CameraId, out var filters)
          ? filters.Select(f => new NodeConfigOnvifFilter
          {
            Id = f.Id.ToString(),
            FilterText = f.FilterText,
            TimeoutSeconds = f.TimeoutSeconds,
            TextFilter = f.TextFilter,
          }).ToList()
          : [],
        OnvifSubscription = subscription is null ? null : new NodeConfigOnvifSubscription
        {
          Subscribed = subscription.Subscribed,
          PollTimeoutSeconds = subscription.PollTimeoutSeconds,
          MessageLimit = subscription.MessageLimit,
        },
        ScheduleIds = schedulesByCamera.TryGetValue(setup.CameraId, out var assignedSchedules)
          ? assignedSchedules : [],
        StorageAssignments = storageByCamera.TryGetValue(setup.CameraId, out var assignedStorages)
          ? assignedStorages.Select(a => new NodeConfigCameraStorage
          {
            StorageId = a.StorageId,
            Priority = a.Priority,
          }).ToList()
          : [],
        Watch = watch is null ? null : new NodeConfigAnalyticsWatch
        {
          CameraId = watch.CameraId,
          StreamName = watch.StreamName,
          Enabled = watch.Enabled,
          Classes = watch.Classes,
          MinConfidence = watch.MinConfidence,
          SampleFps = watch.SampleFps,
          AttachDebugCrops = watch.AttachDebugCrops,
          TimeoutSeconds = watch.TimeoutSeconds,
          StoreEmbeddings = watch.StoreEmbeddings,
        },
        PtzCalibration = calibration is null ? null : new NodeConfigPtzCalibration
        {
          CameraId = calibration.CameraId,
          PanDx = calibration.PanDx,
          PanDy = calibration.PanDy,
          TiltDx = calibration.TiltDx,
          TiltDy = calibration.TiltDy,
          Confidence = calibration.Confidence,
          CalibratedAt = calibration.CalibratedAt,
          Method = calibration.Method,
        },
        PtzTrackingPolicy = policy is null ? null : new NodeConfigPtzTrackingPolicy
        {
          CameraId = policy.CameraId,
          Enabled = policy.Enabled,
          Kinds = policy.Kinds,
          Sources = policy.Sources,
          MasterCameraId = policy.MasterCameraId,
        },
        PtzSlaveBinding = binding is null ? null : new NodeConfigPtzSlaveBinding
        {
          SlaveCameraId = binding.SlaveCameraId,
          MasterCameraId = binding.MasterCameraId,
          Method = binding.Method,
          CalibratedAt = binding.CalibratedAt,
          Points = pointsByCamera.TryGetValue(binding.SlaveCameraId, out var points)
            ? points.Select(p => new NodeConfigPtzSlaveBindingPoint
            {
              Ordinal = p.Ordinal,
              MasterX = p.MasterX,
              MasterY = p.MasterY,
              Pan = p.Pan,
              Tilt = p.Tilt,
              PresetToken = p.PresetToken,
              PresetName = p.PresetName,
            }).ToList()
            : [],
        },
      };
    }).ToList();

    return new NodeConfigArtifactContent
    {
      SchemaVersion = SchemaVersion,
      AuthorityId = membership.AuthorityId,
      MembershipId = membership.MembershipId,
      ServerId = serverId,
      Generation = generation,
      Node = new NodeConfigNode
      {
        ServerId = node.ServerId,
        FsId = node.FsId,
        OnvifId = node.OnvifId,
        LoggerId = node.LoggerId,
        RoiId = node.RoiId,
        AnalyticsId = node.AnalyticsId,
        Name = node.Name,
        Address = node.Address,
        MediaMtx = node.MediaMtx,
        MediaMtxServerId = nodeDefaultMediaMtx,
      },
      Devices = devices.Select(d => new NodeConfigDevice
      {
        Id = d.Id,
        Kind = d.Kind,
        Integration = d.Integration,
        Name = d.Name,
        Enabled = d.Enabled,
        Generation = d.Generation,
        ConfigRevision = d.ConfigRevision,
        InstanceAppId = d.InstanceAppId,
      }).ToList(),
      DeviceConfigs = deviceConfigs.Select(c => new NodeConfigDeviceConfig
      {
        DeviceId = c.DeviceId,
        SchemaVersion = c.SchemaVersion,
        Config = ParseJson(c.Config),
      }).ToList(),
      Cameras = cameras,
      Parts = parts.Select(p => new NodeConfigPart
      {
        CameraId = p.CameraId,
        Kind = p.Kind,
        Token = p.Token,
        Name = p.Name,
      }).ToList(),
      RecordingProfiles = profiles.Select(p => new NodeConfigRecordingProfile
      {
        Id = p.Id.ToString(),
        Name = p.Name,
        Mode = p.Mode,
        PreRecordSeconds = p.PreRecordSeconds,
        PostRecordSeconds = p.PostRecordSeconds,
        SegmentSeconds = p.SegmentSeconds,
        IsOverridePreset = p.IsOverridePreset,
        IsBuiltin = p.IsBuiltin,
      }).ToList(),
      RecordingSchedules = schedules.Select(s => new NodeConfigRecordingSchedule
      {
        Id = s.Id.ToString(),
        Name = s.Name,
        Timezone = s.Timezone,
        LeadInSeconds = s.LeadInSeconds,
        Windows = s.Windows.OrderBy(w => w.Id).Select(w => new NodeConfigRecordingScheduleWindow
        {
          Id = w.Id.ToString(),
          Kind = w.Kind,
          DayOfWeek = w.DayOfWeek,
          Date = w.DateValue?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
          StartSecond = w.StartSecond,
          EndSecond = w.EndSecond,
        }).ToList(),
      }).ToList(),
      Storages = storages.Select(s => new NodeConfigStorage
      {
        StorageId = s.StorageId,
        LocalStorageId = s.LocalStorageId,
        OwnerServerId = s.OwnerServerId,
        RootPath = s.RootPath,
        ReservedBytes = s.ReservedBytes,
        Disabled = s.Disabled,
      }).ToList(),
      MediaMtxServers = mediaMtxRows.Select(s => new NodeConfigMediaMtxServer
      {
        Id = s.Id,
        Name = s.Name,
        Host = s.Host,
        WebrtcHost = s.WebrtcHost,
        RtspPort = s.RtspPort,
        WebrtcPort = s.WebrtcPort,
        ApiPort = s.ApiPort,
        StunUrl = s.StunUrl,
        ServerId = s.ServerId,
        PublishUser = s.PublishUser,
        PublishPass = s.PublishPass,
        TranscodeHevc = s.TranscodeHevc,
      }).ToList(),
      IntegrationManifests = manifests.Select(m => new NodeConfigIntegrationManifest
      {
        IntegrationId = m.IntegrationId,
        ApiVersion = m.ApiVersion,
        Manifest = ParseJson(m.Manifest),
      }).ToList(),
      IntegrationInstances = placedInstances.Select(i => new NodeConfigIntegrationInstance
      {
        IntegrationId = i.IntegrationId,
        AppId = i.AppId,
        DisplayName = i.DisplayName,
        Config = string.IsNullOrWhiteSpace(i.Config) ? null : ParseJson(i.Config),
        DesiredState = i.DesiredState,
        ManagedBy = i.ManagedBy,
      }).ToList(),
    };
  }

  private static JsonElement ParseJson(string json)
  {
    using var document = JsonDocument.Parse(json);
    return document.RootElement.Clone();
  }
}
