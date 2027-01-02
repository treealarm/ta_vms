using System.Text.Json;
using Dapr.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Npgsql;

namespace VmsCfg;

public static class NodeConfigInvalidationKinds
{
  public const string VersionKey = "version_key";
  public const string PubSub = "pubsub";
}

public sealed record NodeConfigInvalidationSignal(string Kind, string Target, string PayloadJson);

public sealed record NodeConfigInvalidationPlan(
  string ServerId, IReadOnlyList<NodeConfigInvalidationSignal> Signals);

/// <summary>
/// Collects what a materialized slice changed compared with the local rows that were there before.
/// EF change tracking is observed before every save so only rows that actually moved are addressed;
/// the plan is built after all declarative tables are synchronized and is stored in the same
/// transaction as the applied copy.
/// </summary>
internal sealed class NodeConfigInvalidationTracker
{
  private const string DeviceConfigChangedTopic = "device-config-changed";
  private const string StorageConfigChangedTopic = "storage-config-changed";
  private const string CameraStorageChangedTopic = "camera-storage-changed";
  private const string RecordingScheduleChangedTopic = "recording-schedule-changed";
  private const string CameraRuntimeChangedTopic = "camera-runtime-changed";
  private const string AnalyticsWatchChangedTopic = "analytics-watch-changed";
  private const string CameraStateChangedTopic = "camera-state-changed";

  private readonly Dictionary<string, (string Kind, string Integration)> _oldDevices;
  private readonly Dictionary<string, (string Kind, string Integration)> _newDevices;
  private readonly Dictionary<string, string> _oldInstanceIntegrations;
  private readonly Dictionary<string, string> _newInstanceIntegrations;
  private readonly Dictionary<string, HashSet<string>> _oldProfileCameras;
  private readonly Dictionary<string, HashSet<string>> _newProfileCameras;
  private readonly Dictionary<string, HashSet<string>> _oldScheduleCameras;
  private readonly Dictionary<string, HashSet<string>> _newScheduleCameras;
  private readonly Dictionary<string, string?> _oldEffectiveMediaMtx;
  private readonly Dictionary<string, string?> _newEffectiveMediaMtx;
  private readonly HashSet<string> _newCameraIds;

  private readonly HashSet<string> _deviceIds = new(StringComparer.Ordinal);
  private readonly HashSet<string> _cameraConfigIds = new(StringComparer.Ordinal);
  private readonly HashSet<string> _cameraStateIds = new(StringComparer.Ordinal);
  private readonly HashSet<string> _watchIds = new(StringComparer.Ordinal);
  private readonly HashSet<string> _storageIds = new(StringComparer.Ordinal);
  private readonly HashSet<string> _cameraStorageIds = new(StringComparer.Ordinal);
  private readonly HashSet<string> _integrationIds = new(StringComparer.Ordinal);
  private readonly HashSet<string> _cameraRuntimeIds = new(StringComparer.Ordinal);
  private readonly HashSet<string> _changedProfileIds = new(StringComparer.Ordinal);
  private readonly HashSet<string> _changedScheduleIds = new(StringComparer.Ordinal);
  private readonly HashSet<string> _changedMediaMtxIds = new(StringComparer.Ordinal);
  private bool _schedulesChanged;
  private bool _nodeChanged;
  private bool _armingPlanChanged;
  private long _armingPlanRevision;

  private NodeConfigInvalidationTracker(
    Dictionary<string, (string Kind, string Integration)> oldDevices,
    Dictionary<string, (string Kind, string Integration)> newDevices,
    Dictionary<string, string> oldInstanceIntegrations,
    Dictionary<string, string> newInstanceIntegrations,
    Dictionary<string, HashSet<string>> oldProfileCameras,
    Dictionary<string, HashSet<string>> newProfileCameras,
    Dictionary<string, HashSet<string>> oldScheduleCameras,
    Dictionary<string, HashSet<string>> newScheduleCameras,
    Dictionary<string, string?> oldEffectiveMediaMtx,
    Dictionary<string, string?> newEffectiveMediaMtx,
    HashSet<string> newCameraIds)
  {
    _oldDevices = oldDevices;
    _newDevices = newDevices;
    _oldInstanceIntegrations = oldInstanceIntegrations;
    _newInstanceIntegrations = newInstanceIntegrations;
    _oldProfileCameras = oldProfileCameras;
    _newProfileCameras = newProfileCameras;
    _oldScheduleCameras = oldScheduleCameras;
    _newScheduleCameras = newScheduleCameras;
    _oldEffectiveMediaMtx = oldEffectiveMediaMtx;
    _newEffectiveMediaMtx = newEffectiveMediaMtx;
    _newCameraIds = newCameraIds;
  }

  public static async Task<NodeConfigInvalidationTracker> CreateAsync(
    VmsCfgDbContext db, NodeConfigArtifactContent content, string serverId, CancellationToken ct)
  {
    var oldDevices = (await db.Devices.AsNoTracking().ToListAsync(ct))
      .ToDictionary(d => Normalize(d.Id), d => (d.Kind, d.Integration), StringComparer.Ordinal);
    var newDevices = (content.Devices ?? [])
      .ToDictionary(d => Normalize(d.Id), d => (d.Kind, d.Integration), StringComparer.Ordinal);

    var oldInstances = await db.IntegrationInstances.AsNoTracking().ToListAsync(ct);
    var oldInstanceIntegrations = oldInstances.ToDictionary(
      i => i.AppId, i => i.IntegrationId, StringComparer.Ordinal);
    var newInstanceIntegrations = (content.IntegrationInstances ?? [])
      .ToDictionary(i => i.AppId, i => i.IntegrationId, StringComparer.Ordinal);

    var oldStreams = await db.CameraStreams.AsNoTracking().ToListAsync(ct);
    var oldProfileCameras = UsageMap(oldStreams.SelectMany(s => new[]
    {
      (s.CameraId, s.RecordingProfileId?.ToString("D")),
      (s.CameraId, s.OverrideProfileId?.ToString("D")),
    }));
    var newProfileCameras = UsageMap((content.Cameras ?? []).SelectMany(c =>
      (c.Streams ?? []).SelectMany(s => new (string CameraId, string? TargetId)[]
      {
        (c.CameraId, s.RecordingProfileId),
        (c.CameraId, s.OverrideProfileId),
      })));

    var oldSchedules = await db.CameraSchedules.AsNoTracking().ToListAsync(ct);
    var oldScheduleCameras = UsageMap(oldSchedules.Select(a =>
      (a.CameraId, (string?)a.ScheduleId.ToString("D"))));
    var newScheduleCameras = UsageMap((content.Cameras ?? []).SelectMany(c =>
      (c.ScheduleIds ?? []).Select(id => (c.CameraId, (string?)id))));

    var oldNode = await db.MediaServerNodes.AsNoTracking()
      .SingleOrDefaultAsync(n => n.ServerId == serverId, ct);
    var oldDefaultMediaMtx = MediaMtxDestination.NonEmpty(oldNode?.MediaMtxServerId);
    var oldMediaMtxIds = (await db.MediaMtxServers.AsNoTracking().Select(m => m.Id).ToListAsync(ct))
      .Select(Normalize).ToHashSet(StringComparer.Ordinal);
    var oldSetups = await db.CameraSetups.AsNoTracking().ToListAsync(ct);
    var oldEffective = new Dictionary<string, string?>(StringComparer.Ordinal);
    foreach (var setup in oldSetups)
    {
      oldEffective[Normalize(setup.CameraId)] = NormalizeNullable(
        MediaMtxDestination.ResolveEffectiveServerId(
          setup.MediaMtxServerId, oldDefaultMediaMtx, id => oldMediaMtxIds.Contains(Normalize(id))));
    }
    var newEffective = new Dictionary<string, string?>(StringComparer.Ordinal);
    foreach (var camera in content.Cameras ?? [])
    {
      newEffective[Normalize(camera.CameraId)] = NormalizeNullable(camera.EffectiveMediaMtxServerId);
    }

    return new NodeConfigInvalidationTracker(
      oldDevices, newDevices, oldInstanceIntegrations, newInstanceIntegrations,
      oldProfileCameras, newProfileCameras, oldScheduleCameras, newScheduleCameras,
      oldEffective, newEffective, newEffective.Keys.ToHashSet(StringComparer.Ordinal));
  }

  /// <summary>A newer map slice revision replaced the Node's executable arming plan.</summary>
  public void RecordArmingPlanChanged(long revision)
  {
    _armingPlanChanged = true;
    _armingPlanRevision = revision;
  }

  /// <summary>
  /// Inspects EF changes about to be saved. Must be called after DetectChanges and before the save;
  /// entities that were assigned the same value they already had are not marked Modified.
  /// </summary>
  public void Observe(VmsCfgDbContext db)
  {
    db.ChangeTracker.DetectChanges();
    foreach (var entry in db.ChangeTracker.Entries())
    {
      var state = entry.State;
      if (state is EntityState.Unchanged or EntityState.Detached)
        continue;

      switch (entry.Entity)
      {
        case DbDevice device:
          RecordDeviceEntry(entry, device);
          break;
        case DbDeviceConfig config:
          _deviceIds.Add(Normalize(config.DeviceId));
          break;
        case DbIntegrationManifest manifest:
          if (!string.IsNullOrWhiteSpace(manifest.IntegrationId))
            _integrationIds.Add(manifest.IntegrationId);
          break;
        case DbIntegrationInstance instance:
          if (!string.IsNullOrWhiteSpace(instance.IntegrationId))
            _integrationIds.Add(instance.IntegrationId);
          break;
        case DbIntegrationInstancePlacement placement:
          RecordIntegrationOfApp(placement.AppId);
          break;
        case DbCameraSetup setup:
          _cameraConfigIds.Add(Normalize(setup.CameraId));
          break;
        case DbCameraStream stream:
          _cameraConfigIds.Add(Normalize(stream.CameraId));
          break;
        case DbOnvifAlarmFilter filter:
          _cameraConfigIds.Add(Normalize(filter.CameraId));
          break;
        case DbOnvifEventSubscription subscription:
          _cameraConfigIds.Add(Normalize(subscription.CameraId));
          break;
        case DbDeviceSettings settings:
          _cameraConfigIds.Add(Normalize(settings.CameraId));
          break;
        case DbCameraState cameraState:
          _cameraStateIds.Add(Normalize(cameraState.CameraId));
          break;
        case DbAnalyticsWatch watch:
          _watchIds.Add(Normalize(watch.CameraId));
          break;
        case DbCameraStorage cameraStorage:
          _cameraStorageIds.Add(Normalize(cameraStorage.CameraId));
          _cameraConfigIds.Add(Normalize(cameraStorage.CameraId));
          break;
        case DbStorage storage:
          if (!string.IsNullOrWhiteSpace(storage.StorageId))
            _storageIds.Add(Normalize(storage.StorageId));
          break;
        case DbCameraSchedule cameraSchedule:
          _cameraConfigIds.Add(Normalize(cameraSchedule.CameraId));
          _cameraRuntimeIds.Add(Normalize(cameraSchedule.CameraId));
          _schedulesChanged = true;
          break;
        case DbRecordingSchedule schedule:
          _changedScheduleIds.Add(schedule.Id.ToString("D"));
          _schedulesChanged = true;
          break;
        case DbRecordingScheduleWindow window:
          _changedScheduleIds.Add(window.ScheduleId.ToString("D"));
          _schedulesChanged = true;
          break;
        case DbRecordingProfile profile:
          _changedProfileIds.Add(profile.Id.ToString("D"));
          break;
        case DbPtzCalibration calibration:
          _cameraConfigIds.Add(Normalize(calibration.CameraId));
          break;
        case DbPtzTrackingPolicy policy:
          _cameraConfigIds.Add(Normalize(policy.CameraId));
          break;
        case DbPtzSlaveBinding binding:
          _cameraConfigIds.Add(Normalize(binding.SlaveCameraId));
          _cameraConfigIds.Add(Normalize(binding.MasterCameraId));
          break;
        case DbPtzSlaveBindingPoint point:
          _cameraConfigIds.Add(Normalize(point.SlaveCameraId));
          break;
        case DbMediaMtxServer mediaMtx:
          _changedMediaMtxIds.Add(Normalize(mediaMtx.Id));
          break;
        case DbMediaServerNode:
          _nodeChanged = true;
          break;
      }
    }
  }

  public NodeConfigInvalidationPlan Build(string serverId)
  {
    // Effective MediaMTX destination changes and edited MediaMTX rows affect the cameras that use
    // them, even when the camera's own rows did not move.
    foreach (var cameraId in _newEffectiveMediaMtx.Keys
      .Union(_oldEffectiveMediaMtx.Keys, StringComparer.Ordinal))
    {
      _oldEffectiveMediaMtx.TryGetValue(cameraId, out var oldEffective);
      _newEffectiveMediaMtx.TryGetValue(cameraId, out var newEffective);
      if (!string.Equals(oldEffective, newEffective, StringComparison.Ordinal))
        _cameraConfigIds.Add(cameraId);
      else if (newEffective is not null && _changedMediaMtxIds.Contains(newEffective))
        _cameraConfigIds.Add(cameraId);
    }
    foreach (var cameraId in _newEffectiveMediaMtx.Keys.Union(_oldEffectiveMediaMtx.Keys, StringComparer.Ordinal))
    {
      _oldEffectiveMediaMtx.TryGetValue(cameraId, out var oldEffective);
      if (oldEffective is not null && _changedMediaMtxIds.Contains(oldEffective))
        _cameraConfigIds.Add(cameraId);
    }

    foreach (var profileId in _changedProfileIds)
    {
      foreach (var cameraId in CamerasUsing(profileId, _oldProfileCameras, _newProfileCameras))
        _cameraConfigIds.Add(cameraId);
    }

    foreach (var scheduleId in _changedScheduleIds)
    {
      foreach (var cameraId in CamerasUsing(scheduleId, _oldScheduleCameras, _newScheduleCameras))
      {
        if (_newCameraIds.Contains(cameraId))
          _cameraRuntimeIds.Add(cameraId);
      }
    }

    var runtimeCameras = _cameraRuntimeIds
      .Where(_newCameraIds.Contains)
      .OrderBy(id => id, StringComparer.Ordinal)
      .ToList();

    var signals = new List<NodeConfigInvalidationSignal>
    {
      new(NodeConfigInvalidationKinds.VersionKey, DeviceConfigNotifier.VersionKey, "{}"),
      new(NodeConfigInvalidationKinds.VersionKey, ScheduleCache.VersionKey, "{}"),
    };

    var groups = new SortedDictionary<string, (string Kind, string Integration, SortedSet<string> Ids)>(
      StringComparer.Ordinal);
    foreach (var deviceId in _deviceIds.Concat(_cameraConfigIds))
    {
      if (!TryResolveDevice(deviceId, out var group))
        continue;
      var key = group.Kind + "\u001f" + group.Integration;
      if (!groups.TryGetValue(key, out var bucket))
      {
        bucket = (group.Kind, group.Integration, new SortedSet<string>(StringComparer.Ordinal));
        groups[key] = bucket;
      }
      bucket.Ids.Add(deviceId);
    }
    foreach (var (kind, integration, ids) in groups.Values)
    {
      signals.Add(new NodeConfigInvalidationSignal(
        NodeConfigInvalidationKinds.PubSub, DeviceConfigChangedTopic,
        DeviceConfigPayload(kind, integration, ids, serverId)));
    }

    if (_nodeChanged)
    {
      signals.Add(new NodeConfigInvalidationSignal(
        NodeConfigInvalidationKinds.PubSub, DeviceConfigChangedTopic,
        DeviceConfigPayload(string.Empty, string.Empty, Array.Empty<string>(), serverId)));
    }
    foreach (var integrationId in _integrationIds.OrderBy(id => id, StringComparer.Ordinal))
    {
      signals.Add(new NodeConfigInvalidationSignal(
        NodeConfigInvalidationKinds.PubSub, DeviceConfigChangedTopic,
        DeviceConfigPayload(string.Empty, integrationId, Array.Empty<string>(), serverId)));
    }

    foreach (var storageId in _storageIds.OrderBy(id => id, StringComparer.Ordinal))
    {
      signals.Add(new NodeConfigInvalidationSignal(
        NodeConfigInvalidationKinds.PubSub, StorageConfigChangedTopic,
        JsonSerializer.Serialize(storageId)));
    }
    foreach (var cameraId in _cameraStorageIds.OrderBy(id => id, StringComparer.Ordinal))
    {
      signals.Add(new NodeConfigInvalidationSignal(
        NodeConfigInvalidationKinds.PubSub, CameraStorageChangedTopic,
        JsonSerializer.Serialize(cameraId)));
    }
    if (_schedulesChanged)
    {
      signals.Add(new NodeConfigInvalidationSignal(
        NodeConfigInvalidationKinds.PubSub, RecordingScheduleChangedTopic,
        JsonSerializer.Serialize(string.Empty)));
    }
    if (runtimeCameras.Count > 0)
    {
      signals.Add(new NodeConfigInvalidationSignal(
        NodeConfigInvalidationKinds.PubSub, CameraRuntimeChangedTopic,
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
          ["server_id"] = serverId,
          ["camera_ids"] = runtimeCameras,
        })));
    }
    foreach (var watchId in _watchIds.OrderBy(id => id, StringComparer.Ordinal))
    {
      signals.Add(new NodeConfigInvalidationSignal(
        NodeConfigInvalidationKinds.PubSub, AnalyticsWatchChangedTopic,
        JsonSerializer.Serialize(watchId)));
    }
    foreach (var cameraId in _cameraStateIds.OrderBy(id => id, StringComparer.Ordinal))
    {
      signals.Add(new NodeConfigInvalidationSignal(
        NodeConfigInvalidationKinds.PubSub, CameraStateChangedTopic,
        JsonSerializer.Serialize(cameraId)));
    }
    if (_armingPlanChanged)
    {
      signals.Add(new NodeConfigInvalidationSignal(
        NodeConfigInvalidationKinds.PubSub, NodeArmingPlanStore.PlanChangedTopic,
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
          ["revision"] = _armingPlanRevision,
        })));
    }

    return new NodeConfigInvalidationPlan(serverId, signals);
  }

  private void RecordDeviceEntry(EntityEntry entry, DbDevice device)
  {
    if (entry.State is EntityState.Modified or EntityState.Deleted)
    {
      var oldKind = entry.OriginalValues[nameof(DbDevice.Kind)] as string
        ?? entry.CurrentValues[nameof(DbDevice.Kind)] as string ?? device.Kind;
      var oldIntegration = entry.OriginalValues[nameof(DbDevice.Integration)] as string
        ?? entry.CurrentValues[nameof(DbDevice.Integration)] as string ?? device.Integration;
      if (!string.IsNullOrWhiteSpace(oldKind))
        _oldDevices[Normalize(device.Id)] = (oldKind, oldIntegration);
    }
    if (entry.State is EntityState.Added or EntityState.Modified)
    {
      if (!string.IsNullOrWhiteSpace(device.Kind))
        _newDevices[Normalize(device.Id)] = (device.Kind, device.Integration);
    }
    _deviceIds.Add(Normalize(device.Id));
  }

  private void RecordIntegrationOfApp(string appId)
  {
    if (_newInstanceIntegrations.TryGetValue(appId, out var integration)
        || _oldInstanceIntegrations.TryGetValue(appId, out integration))
    {
      if (!string.IsNullOrWhiteSpace(integration))
        _integrationIds.Add(integration);
    }
  }

  private bool TryResolveDevice(string deviceId, out (string Kind, string Integration) group)
  {
    if (_newDevices.TryGetValue(deviceId, out group))
      return true;
    if (_oldDevices.TryGetValue(deviceId, out group))
      return true;
    if (_newCameraIds.Contains(deviceId) || _oldEffectiveMediaMtx.ContainsKey(deviceId))
    {
      group = (DeviceKinds.Camera, DeviceKinds.Onvif);
      return true;
    }
    group = default;
    return false;
  }

  private static IEnumerable<string> CamerasUsing(
    string id, Dictionary<string, HashSet<string>> oldUsage, Dictionary<string, HashSet<string>> newUsage)
  {
    if (oldUsage.TryGetValue(id, out var oldCameras))
      foreach (var cameraId in oldCameras)
        yield return cameraId;
    if (newUsage.TryGetValue(id, out var newCameras))
      foreach (var cameraId in newCameras)
        yield return cameraId;
  }

  private static Dictionary<string, HashSet<string>> UsageMap(
    IEnumerable<(string CameraId, string? TargetId)> entries)
  {
    var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    foreach (var (cameraId, targetId) in entries)
    {
      if (string.IsNullOrWhiteSpace(targetId))
        continue;
      var key = Normalize(targetId);
      if (!map.TryGetValue(key, out var cameras))
      {
        cameras = new HashSet<string>(StringComparer.Ordinal);
        map[key] = cameras;
      }
      cameras.Add(Normalize(cameraId));
    }
    return map;
  }

  private static string DeviceConfigPayload(
    string kind, string integration, IEnumerable<string> deviceIds, string serverId) =>
    JsonSerializer.Serialize(new Dictionary<string, object?>
    {
      ["kind"] = kind,
      ["integration"] = integration,
      ["device_ids"] = deviceIds.ToArray(),
      ["container_ids"] = new[] { serverId },
    });

  private static string Normalize(string? value) =>
    Guid.TryParse(value, out var id) ? id.ToString("D") : (value ?? string.Empty).Trim();

  private static string? NormalizeNullable(string? value) =>
    string.IsNullOrWhiteSpace(value) ? null : Normalize(value);
}

public interface INodeConfigBusPublisher
{
  Task WriteVersionKeyAsync(string key, CancellationToken ct);
  Task PublishAsync(string topic, JsonElement payload, CancellationToken ct);
}

public sealed class DaprNodeConfigBusPublisher(DaprClient daprClient, VmsCfgBusSettings settings)
  : INodeConfigBusPublisher
{
  public Task WriteVersionKeyAsync(string key, CancellationToken ct) =>
    daprClient.SaveStateAsync(
      settings.StateStoreName, key, Guid.NewGuid().ToString("N"), cancellationToken: ct);

  public Task PublishAsync(string topic, JsonElement payload, CancellationToken ct) =>
    daprClient.PublishEventAsync(settings.PubSubName, topic, payload, ct);
}

/// <summary>
/// Delivers durable node-configuration invalidation jobs in order. A job is marked completed only
/// after its state key write or pub/sub publish returned; a failure leaves it pending with the
/// error recorded, and the next pass retries it. One pass at a time is serialized through a
/// session advisory lock so the post-commit attempt and the background worker cannot both send
/// the same job.
/// </summary>
public sealed class NodeConfigInvalidationDispatcher(
  IDbContextFactory<VmsCfgDbContext> dbFactory,
  NpgsqlDataSource dataSource,
  INodeConfigBusPublisher publisher,
  ILogger<NodeConfigInvalidationDispatcher> logger)
{
  public const int DefaultBatchSize = 200;
  private const int MaxErrorLength = 1000;

  public Task<int> DispatchPendingAsync(CancellationToken ct) =>
    DispatchPendingAsync(DefaultBatchSize, ct);

  public async Task<int> DispatchPendingAsync(int maxJobs, CancellationToken ct)
  {
    if (maxJobs <= 0)
      return 0;

    await using var lockConnection = await dataSource.OpenConnectionAsync(ct);
    var acquired = false;
    await using (var lockCommand = new NpgsqlCommand(
                   "SELECT pg_try_advisory_lock(hashtext('node_config_invalidation'));", lockConnection))
    {
      acquired = await lockCommand.ExecuteScalarAsync(ct) is true;
    }
    if (!acquired)
      return 0;

    try
    {
      var processed = 0;
      while (processed < maxJobs && !ct.IsCancellationRequested)
      {
        List<DbNodeConfigInvalidationJob> jobs;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
          jobs = await db.NodeConfigInvalidationJobs.AsNoTracking()
            .Where(j => j.CompletedAt == null)
            .OrderBy(j => j.Id)
            .Take(Math.Min(DefaultBatchSize, maxJobs - processed))
            .ToListAsync(ct);
        }
        if (jobs.Count == 0)
          break;

        var failed = false;
        foreach (var job in jobs)
        {
          try
          {
            await DeliverAsync(job, ct);
            await MarkCompletedAsync(job, CancellationToken.None);
            processed++;
          }
          catch (OperationCanceledException) when (ct.IsCancellationRequested)
          {
            throw;
          }
          catch (Exception ex)
          {
            logger.LogWarning(
              ex, "Delivering node configuration invalidation job {JobId} ({Kind} {Target}) failed",
              job.Id, job.Kind, job.Target);
            await RecordFailureAsync(job, ex.Message, CancellationToken.None);
            failed = true;
            break;
          }
        }
        if (failed)
          break;
      }
      return processed;
    }
    finally
    {
      try
      {
        await using var unlockCommand = new NpgsqlCommand(
          "SELECT pg_advisory_unlock(hashtext('node_config_invalidation'));", lockConnection);
        await unlockCommand.ExecuteNonQueryAsync(CancellationToken.None);
      }
      catch (Exception ex)
      {
        logger.LogDebug(ex, "Releasing the node configuration invalidation lock failed");
      }
    }
  }

  private async Task DeliverAsync(DbNodeConfigInvalidationJob job, CancellationToken ct)
  {
    switch (job.Kind)
    {
      case NodeConfigInvalidationKinds.VersionKey:
        await publisher.WriteVersionKeyAsync(job.Target, ct);
        break;
      case NodeConfigInvalidationKinds.PubSub:
        using (var document = JsonDocument.Parse(job.Payload))
        {
          await publisher.PublishAsync(job.Target, document.RootElement.Clone(), ct);
        }
        break;
      default:
        throw new InvalidOperationException($"unknown invalidation job kind '{job.Kind}'");
    }
  }

  private async Task MarkCompletedAsync(DbNodeConfigInvalidationJob job, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await db.NodeConfigInvalidationJobs
      .Where(j => j.Id == job.Id && j.CompletedAt == null)
      .ExecuteUpdateAsync(setters => setters
        .SetProperty(j => j.CompletedAt, DateTime.UtcNow)
        .SetProperty(j => j.Attempts, job.Attempts + 1)
        .SetProperty(j => j.LastError, string.Empty), ct);
  }

  private async Task RecordFailureAsync(DbNodeConfigInvalidationJob job, string error, CancellationToken ct)
  {
    try
    {
      await using var db = await dbFactory.CreateDbContextAsync(ct);
      var message = error.Length <= MaxErrorLength ? error : error[..MaxErrorLength];
      await db.NodeConfigInvalidationJobs
        .Where(j => j.Id == job.Id && j.CompletedAt == null)
        .ExecuteUpdateAsync(setters => setters
          .SetProperty(j => j.Attempts, job.Attempts + 1)
          .SetProperty(j => j.LastError, message), ct);
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Recording failure of invalidation job {JobId} failed", job.Id);
    }
  }
}

public sealed class NodeConfigInvalidationWorker(
  NodeConfigInvalidationDispatcher dispatcher,
  ILogger<NodeConfigInvalidationWorker> logger) : BackgroundService
{
  private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await dispatcher.DispatchPendingAsync(stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Node configuration invalidation pass failed; retrying");
      }

      try
      {
        await Task.Delay(RetryInterval, stoppingToken);
      }
      catch (OperationCanceledException)
      {
        break;
      }
    }
  }
}
