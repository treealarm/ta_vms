using VmsLog;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using VmsIntegration.Manifest;
using web_srv.Types;

namespace VmsCfg;

/// <summary>The local node identity a slice must match before it can be applied: the node's own
/// pair from MEDIA_SERVER_PAIRS.</summary>
public sealed record NodeConfigLocalIdentity(
  string ServerId,
  string FsId,
  string OnvifId,
  string LoggerId,
  string RoiId,
  string AnalyticsId);

/// <summary>Thrown when an artifact cannot be trusted or applied; the active copy is unchanged and
/// the diagnostic status records the reason.</summary>
public sealed class NodeConfigApplyRejectedException(string message, Exception? inner = null)
  : Exception(message, inner);

public interface INodeStorageAccessProbe
{
  Task ValidateAsync(string rootPath, bool disabled, CancellationToken ct);
}

/// <summary>Default local volume check: an enabled storage root must resolve inside the node's
/// configured storage base to an existing, writable directory. A disabled volume may be offline or
/// pulled for maintenance and is only checked for base membership, never probed.</summary>
public sealed class LocalNodeStorageAccessProbe : INodeStorageAccessProbe
{
  public Task ValidateAsync(string rootPath, bool disabled, CancellationToken ct)
  {
    var baseResolution = StorageRootPath.ResolveBase(StorageRootPath.ConfiguredBase());
    if (!baseResolution.Succeeded)
      throw new NodeConfigApplyRejectedException(
        $"storage root '{rootPath}' cannot be verified: {baseResolution.Error}");
    var rootResolution = StorageRootPath.ResolveRoot(baseResolution.Path, rootPath);
    if (!rootResolution.Succeeded)
      throw new NodeConfigApplyRejectedException(rootResolution.Error);
    if (disabled)
      return Task.CompletedTask;
    var root = rootResolution.Path;
    if (!Directory.Exists(root))
      throw new NodeConfigApplyRejectedException($"storage root '{rootPath}' does not exist");
    var probe = Path.Combine(root, ".ta-node-config-probe-" + Guid.NewGuid().ToString("N"));
    try
    {
      using var stream = new FileStream(
        probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
      stream.WriteByte(0);
    }
    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
    {
      throw new NodeConfigApplyRejectedException(
        $"storage root '{rootPath}' is not writable: {ex.Message}", ex);
    }
    finally
    {
      try
      {
        if (File.Exists(probe))
          File.Delete(probe);
      }
      catch (IOException)
      {
      }
      catch (UnauthorizedAccessException)
      {
      }
    }
    return Task.CompletedTask;
  }
}

/// <summary>
/// Validates a decrypted node configuration slice before it may touch local tables: addressee and
/// schema, the local node pair, complete references, timezone and schedule validity, storage
/// identity/overlap, MediaMTX destination rule, well-formed secrets and map-slice integrity.
/// </summary>
internal static partial class NodeConfigValidator
{
  private static readonly Regex UuidPattern = new(
    @"\A[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z",
    RegexOptions.CultureInvariant);
  private static readonly Regex IdentifierPattern = new(
    @"\A[a-z][a-z0-9_]*\z", RegexOptions.CultureInvariant);
  private static readonly Regex AppIdPattern = new(
    @"\A[a-z][a-z0-9._-]*\z", RegexOptions.CultureInvariant);
  private static readonly Regex Sha256Pattern = new(
    @"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

  public static void ValidateDescriptor(
    NodeConfigArtifactInfo descriptor, NodeConfigLocalIdentity identity, byte[] ciphertext)
  {
    if (string.IsNullOrWhiteSpace(descriptor.AuthorityId) ||
        string.IsNullOrWhiteSpace(descriptor.MembershipId) ||
        string.IsNullOrWhiteSpace(descriptor.ServerId))
      throw new NodeConfigApplyRejectedException("artifact descriptor is missing its scope identifiers");
    if (!string.Equals(descriptor.ServerId, identity.ServerId, StringComparison.Ordinal))
      throw new NodeConfigApplyRejectedException(
        $"artifact is addressed to node '{descriptor.ServerId}', not to this node '{identity.ServerId}'");
    if (descriptor.SchemaVersion != NodeConfigApplyService.SchemaVersion)
      throw new NodeConfigApplyRejectedException(
        $"artifact schema version {descriptor.SchemaVersion} is not supported " +
        $"(this node supports {NodeConfigApplyService.SchemaVersion})");
    if (descriptor.Generation < 0)
      throw new NodeConfigApplyRejectedException("artifact generation is out of range");
    if (descriptor.Length < 0 || descriptor.Length > int.MaxValue)
      throw new NodeConfigApplyRejectedException("artifact length is out of range");
    if (!Sha256Pattern.IsMatch(descriptor.Sha256 ?? string.Empty))
      throw new NodeConfigApplyRejectedException("artifact sha256 is malformed");
    if (descriptor.WrappedKey is null || descriptor.WrappedKey.Length == 0)
      throw new NodeConfigApplyRejectedException("artifact wrapped key is missing");
    if (descriptor.Nonce is null || descriptor.Nonce.Length != NodeConfigArtifactCipher.NonceSize)
      throw new NodeConfigApplyRejectedException("artifact nonce has an unexpected length");
    if (ciphertext is null || ciphertext.LongLength != descriptor.CiphertextLength)
      throw new NodeConfigApplyRejectedException(
        $"artifact ciphertext length {ciphertext?.LongLength ?? 0} does not match its descriptor " +
        $"({descriptor.CiphertextLength})");
    if (descriptor.CiphertextLength != descriptor.Length + NodeConfigArtifactCipher.TagSize)
      throw new NodeConfigApplyRejectedException(
        "artifact ciphertext length does not match the declared plaintext length");
  }

  public static async Task ValidateContentAsync(
    NodeConfigArtifactContent content, NodeConfigArtifactInfo descriptor,
    NodeConfigLocalIdentity identity, INodeStorageAccessProbe storageProbe, CancellationToken ct)
  {
    if (content.SchemaVersion != descriptor.SchemaVersion ||
        !string.Equals(content.AuthorityId, descriptor.AuthorityId, StringComparison.Ordinal) ||
        !string.Equals(content.MembershipId, descriptor.MembershipId, StringComparison.Ordinal) ||
        !string.Equals(content.ServerId, descriptor.ServerId, StringComparison.Ordinal) ||
        content.Generation != descriptor.Generation)
      throw new NodeConfigApplyRejectedException(
        "artifact content scope does not match its authenticated descriptor");

    var serverId = identity.ServerId;
    var node = content.Node ?? throw new NodeConfigApplyRejectedException("artifact node section is missing");
    if (!string.Equals(node.ServerId, serverId, StringComparison.Ordinal))
      throw new NodeConfigApplyRejectedException(
        $"artifact node section names '{node.ServerId}', not '{serverId}'");
    RequireLocalPair(node, identity);
    if (string.IsNullOrWhiteSpace(node.Name))
      throw new NodeConfigApplyRejectedException("artifact node name is empty");

    var manifests = new Dictionary<string, NodeConfigIntegrationManifest>(StringComparer.Ordinal);
    foreach (var manifest in content.IntegrationManifests ?? [])
    {
      if (string.IsNullOrWhiteSpace(manifest.IntegrationId) ||
          !IdentifierPattern.IsMatch(manifest.IntegrationId))
        throw new NodeConfigApplyRejectedException(
          $"integration manifest id '{manifest.IntegrationId}' is malformed");
      if (manifest.ApiVersion <= 0)
        throw new NodeConfigApplyRejectedException(
          $"integration manifest '{manifest.IntegrationId}' has an invalid api version");
      if (manifest.Manifest.ValueKind != JsonValueKind.Object)
        throw new NodeConfigApplyRejectedException(
          $"integration manifest '{manifest.IntegrationId}' is not a JSON object");
      if (!manifests.TryAdd(manifest.IntegrationId, manifest))
        throw new NodeConfigApplyRejectedException(
          $"integration manifest '{manifest.IntegrationId}' is listed twice");
      if (!ManifestParser.TryParse(manifest.Manifest.GetRawText(), out var parsed, out var errors) ||
          parsed is null)
        throw new NodeConfigApplyRejectedException(
          $"integration manifest '{manifest.IntegrationId}' is invalid: " +
          string.Join("; ", errors.Select(e => e.ToString())));
      if (!string.Equals(parsed.Integration.Id, manifest.IntegrationId, StringComparison.Ordinal))
        throw new NodeConfigApplyRejectedException(
          $"integration manifest '{manifest.IntegrationId}' declares another integration identity");
    }

    var instances = new Dictionary<(string IntegrationId, string AppId), NodeConfigIntegrationInstance>();
    foreach (var instance in content.IntegrationInstances ?? [])
    {
      if (!IdentifierPattern.IsMatch(instance.IntegrationId ?? string.Empty))
        throw new NodeConfigApplyRejectedException(
          $"integration instance has a malformed integration id '{instance.IntegrationId}'");
      if (!AppIdPattern.IsMatch(instance.AppId ?? string.Empty))
        throw new NodeConfigApplyRejectedException(
          $"integration instance has a malformed app id '{instance.AppId}'");
      if (string.IsNullOrWhiteSpace(instance.DisplayName))
        throw new NodeConfigApplyRejectedException(
          $"integration instance '{instance.AppId}' has no display name");
      if (instance.DesiredState is not ("running" or "stopped"))
        throw new NodeConfigApplyRejectedException(
          $"integration instance '{instance.AppId}' has an invalid desired state");
      if (instance.ManagedBy is not ("registered" or "defined" or "builtin"))
        throw new NodeConfigApplyRejectedException(
          $"integration instance '{instance.AppId}' has an invalid origin");
      var integrationId = instance.IntegrationId ?? string.Empty;
      if (!manifests.ContainsKey(integrationId))
        throw new NodeConfigApplyRejectedException(
          $"integration instance '{instance.AppId}' has no manifest for '{integrationId}'");
      if (!instances.TryAdd((integrationId, instance.AppId!), instance))
        throw new NodeConfigApplyRejectedException(
          $"integration instance '{instance.IntegrationId}/{instance.AppId}' is listed twice");
      if (instance.Config is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Object })
        throw new NodeConfigApplyRejectedException(
          $"integration instance '{instance.AppId}' configuration is not a JSON object");
    }

    var profiles = new Dictionary<string, NodeConfigRecordingProfile>(StringComparer.Ordinal);
    var profileNames = new HashSet<string>(StringComparer.Ordinal);
    foreach (var profile in content.RecordingProfiles ?? [])
    {
      RequireUuid(profile.Id, "recording profile id");
      if (!profiles.TryAdd(profile.Id, profile))
        throw new NodeConfigApplyRejectedException($"recording profile '{profile.Id}' is listed twice");
      if (string.IsNullOrWhiteSpace(profile.Name) || !profileNames.Add(profile.Name))
        throw new NodeConfigApplyRejectedException(
          $"recording profile '{profile.Id}' has an empty or duplicate name");
    }

    var schedules = new Dictionary<string, NodeConfigRecordingSchedule>(StringComparer.Ordinal);
    var scheduleNames = new HashSet<string>(StringComparer.Ordinal);
    var windowIds = new HashSet<string>(StringComparer.Ordinal);
    foreach (var schedule in content.RecordingSchedules ?? [])
    {
      RequireUuid(schedule.Id, "recording schedule id");
      if (!schedules.TryAdd(schedule.Id, schedule))
        throw new NodeConfigApplyRejectedException($"recording schedule '{schedule.Id}' is listed twice");
      if (string.IsNullOrWhiteSpace(schedule.Name) || !scheduleNames.Add(schedule.Name))
        throw new NodeConfigApplyRejectedException(
          $"recording schedule '{schedule.Id}' has an empty or duplicate name");
      if (string.IsNullOrWhiteSpace(schedule.Timezone) ||
          !TimeZoneInfo.TryFindSystemTimeZoneById(schedule.Timezone, out _))
        throw new NodeConfigApplyRejectedException(
          $"recording schedule '{schedule.Id}' has an unknown timezone '{schedule.Timezone}'");
      foreach (var window in schedule.Windows ?? [])
      {
        RequireUuid(window.Id, "recording schedule window id");
        if (!windowIds.Add(window.Id))
          throw new NodeConfigApplyRejectedException(
            $"recording schedule window '{window.Id}' is listed twice");
        ValidateWindow(schedule.Id, window);
      }
    }

    var storages = new Dictionary<string, NodeConfigStorage>(StringComparer.Ordinal);
    var localStorageIds = new HashSet<string>(StringComparer.Ordinal);
    var storageLocal = new Dictionary<string, string>(StringComparer.Ordinal);
    var canonicalRoots = new List<(string Id, string Root, string Canonical)>();
    var canonicalBase = StorageRootPath.ResolveBase(StorageRootPath.ConfiguredBase());
    foreach (var storage in content.Storages ?? [])
    {
      RequireUuid(storage.StorageId, "storage id");
      RequireUuid(storage.LocalStorageId, "local storage id");
      if (!string.Equals(storage.OwnerServerId, serverId, StringComparison.Ordinal))
        throw new NodeConfigApplyRejectedException(
          $"storage '{storage.StorageId}' belongs to node '{storage.OwnerServerId}', not '{serverId}'");
      if (!storages.TryAdd(storage.StorageId, storage))
        throw new NodeConfigApplyRejectedException($"storage '{storage.StorageId}' is listed twice");
      if (!localStorageIds.Add(storage.LocalStorageId))
        throw new NodeConfigApplyRejectedException(
          $"local storage id '{storage.LocalStorageId}' is used by more than one storage");
      if (storage.ReservedBytes < 0)
        throw new NodeConfigApplyRejectedException(
          $"storage '{storage.StorageId}' has a negative reserved size");
      if (string.IsNullOrWhiteSpace(storage.RootPath) ||
          !Path.IsPathRooted(storage.RootPath.Trim()))
        throw new NodeConfigApplyRejectedException(
          $"storage '{storage.StorageId}' root must be an absolute local path");
      if (!canonicalBase.Succeeded)
        throw new NodeConfigApplyRejectedException(
          $"storage '{storage.StorageId}' root cannot be verified: {canonicalBase.Error}");
      var resolvedRoot = StorageRootPath.ResolveRoot(canonicalBase.Path, storage.RootPath);
      if (!resolvedRoot.Succeeded)
        throw new NodeConfigApplyRejectedException(
          $"storage '{storage.StorageId}' root is not allowed: {resolvedRoot.Error}");
      foreach (var other in canonicalRoots)
      {
        if (StorageRootPath.PhysicalPathsOverlap(other.Canonical, resolvedRoot.Path))
          throw new NodeConfigApplyRejectedException(
            $"storage roots '{other.Root}' ('{other.Id}') and '{storage.RootPath}' " +
            $"('{storage.StorageId}') overlap on node '{serverId}'");
      }
      canonicalRoots.Add((storage.StorageId, storage.RootPath, resolvedRoot.Path));
      storageLocal[storage.StorageId] = storage.LocalStorageId;
    }

    var mtxServers = new Dictionary<string, NodeConfigMediaMtxServer>(StringComparer.Ordinal);
    foreach (var server in content.MediaMtxServers ?? [])
    {
      RequireUuid(server.Id, "MediaMTX server id");
      if (!mtxServers.TryAdd(server.Id, server))
        throw new NodeConfigApplyRejectedException($"MediaMTX server '{server.Id}' is listed twice");
      if (!string.IsNullOrWhiteSpace(server.ServerId) &&
          !string.Equals(server.ServerId, serverId, StringComparison.Ordinal))
        throw new NodeConfigApplyRejectedException(
          $"MediaMTX server '{server.Id}' belongs to node '{server.ServerId}' and is not allowed on '{serverId}'");
      if (string.IsNullOrWhiteSpace(server.Name))
        throw new NodeConfigApplyRejectedException($"MediaMTX server '{server.Id}' has no name");
      ValidatePort(server.RtspPort, "rtsp", server.Id);
      ValidatePort(server.WebrtcPort, "webrtc", server.Id);
      ValidatePort(server.ApiPort, "api", server.Id);
      RejectNul(server.PublishUser, $"MediaMTX server '{server.Id}' publish user");
      RejectNul(server.PublishPass, $"MediaMTX server '{server.Id}' publish password");
      RejectNul(server.ReadUser, $"MediaMTX server '{server.Id}' read user");
      RejectNul(server.ReadPass, $"MediaMTX server '{server.Id}' read password");
      try
      {
        MediaMtxPaths.EnsurePrefix(server.SitePrefix);
      }
      catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
      {
        throw new NodeConfigApplyRejectedException(
          $"MediaMTX server '{server.Id}' has an invalid site prefix: {ex.Message}");
      }
      if (!server.SharedAcrossSites && !string.IsNullOrEmpty(server.SitePrefix))
        throw new NodeConfigApplyRejectedException(
          $"MediaMTX server '{server.Id}' has a site prefix but is not shared across Sites");
      if (server.SharedAcrossSites && string.IsNullOrEmpty(server.SitePrefix))
        throw new NodeConfigApplyRejectedException(
          $"MediaMTX server '{server.Id}' is shared across Sites but has no site prefix");
    }
    var nodeDefaultMtx = NullIfEmpty(node.MediaMtxServerId);
    if (nodeDefaultMtx is not null)
    {
      if (!mtxServers.TryGetValue(nodeDefaultMtx, out var selected) ||
          (!string.IsNullOrEmpty(selected.ServerId) &&
           !string.Equals(selected.ServerId, serverId, StringComparison.Ordinal)))
        throw new NodeConfigApplyRejectedException(
          $"node default MediaMTX server '{nodeDefaultMtx}' is not an allowed server in this slice");
    }

    var devices = new Dictionary<string, NodeConfigDevice>(StringComparer.Ordinal);
    foreach (var device in content.Devices ?? [])
    {
      RequireUuid(device.Id, "device id");
      if (!devices.TryAdd(device.Id, device))
        throw new NodeConfigApplyRejectedException($"device '{device.Id}' is listed twice");
      if (!IdentifierPattern.IsMatch(device.Kind ?? string.Empty) ||
          !IdentifierPattern.IsMatch(device.Integration ?? string.Empty))
        throw new NodeConfigApplyRejectedException(
          $"device '{device.Id}' has a malformed kind or integration");
      if (device.Generation == Guid.Empty)
        throw new NodeConfigApplyRejectedException($"device '{device.Id}' has an empty generation");
      if (device.ConfigRevision <= 0)
        throw new NodeConfigApplyRejectedException(
          $"device '{device.Id}' has an invalid config revision");
      var deviceIntegration = device.Integration ?? string.Empty;
      if (deviceIntegration.Length == 0 || !manifests.ContainsKey(deviceIntegration))
        throw new NodeConfigApplyRejectedException(
          $"device '{device.Id}' has no manifest for integration '{device.Integration}'");
      if (!string.IsNullOrWhiteSpace(device.InstanceAppId) &&
          !instances.ContainsKey((deviceIntegration, device.InstanceAppId)))
        throw new NodeConfigApplyRejectedException(
          $"device '{device.Id}' names integration instance '{device.InstanceAppId}' " +
          $"which is not in this slice");
    }

    var deviceConfigs = new HashSet<string>(StringComparer.Ordinal);
    foreach (var config in content.DeviceConfigs ?? [])
    {
      RequireUuid(config.DeviceId, "device config device id");
      if (!deviceConfigs.Add(config.DeviceId))
        throw new NodeConfigApplyRejectedException(
          $"device configuration for '{config.DeviceId}' is listed twice");
      if (!devices.TryGetValue(config.DeviceId, out var device) || device.Kind == "camera")
        throw new NodeConfigApplyRejectedException(
          $"device configuration names unknown or non-configurable device '{config.DeviceId}'");
      if (config.SchemaVersion <= 0 || config.Config.ValueKind != JsonValueKind.Object)
        throw new NodeConfigApplyRejectedException(
          $"device configuration for '{config.DeviceId}' is malformed");
    }

    var cameraIds = new HashSet<string>(StringComparer.Ordinal);
    foreach (var camera in content.Cameras ?? [])
    {
      RequireUuid(camera.CameraId, "camera id");
      if (!cameraIds.Add(camera.CameraId))
        throw new NodeConfigApplyRejectedException($"camera '{camera.CameraId}' is listed twice");
      if (!string.Equals(camera.ServerId, serverId, StringComparison.Ordinal))
        throw new NodeConfigApplyRejectedException(
          $"camera '{camera.CameraId}' belongs to node '{camera.ServerId}', not '{serverId}'");
      if (!devices.TryGetValue(camera.CameraId, out var cameraDevice) ||
          cameraDevice.Kind != "camera")
        throw new NodeConfigApplyRejectedException(
          $"camera '{camera.CameraId}' has no matching camera device");
      if (camera.AssignmentRevision == 0 || camera.AssignmentRevision > long.MaxValue)
        throw new NodeConfigApplyRejectedException(
          $"camera '{camera.CameraId}' has an invalid assignment revision");
      RejectNul(camera.CredUser, $"camera '{camera.CameraId}' credential user");
      RejectNul(camera.CredPass, $"camera '{camera.CameraId}' credential password");
      RejectNul(camera.OnvifIp, $"camera '{camera.CameraId}' ONVIF address");
      RejectNul(camera.OnvifXaddr, $"camera '{camera.CameraId}' ONVIF xaddr");

      var explicitMtx = NullIfEmpty(camera.MediaMtxServerId);
      if (explicitMtx is not null)
      {
        if (!mtxServers.TryGetValue(explicitMtx, out var selected) ||
            (!string.IsNullOrEmpty(selected.ServerId) &&
             !string.Equals(selected.ServerId, serverId, StringComparison.Ordinal)))
          throw new NodeConfigApplyRejectedException(
            $"camera '{camera.CameraId}' MediaMTX server '{explicitMtx}' is not an allowed server in this slice");
      }
      var expectedEffective = explicitMtx ?? nodeDefaultMtx;
      if (!string.Equals(expectedEffective, NullIfEmpty(camera.EffectiveMediaMtxServerId),
            StringComparison.Ordinal))
        throw new NodeConfigApplyRejectedException(
          $"camera '{camera.CameraId}' effective MediaMTX server does not follow " +
          "explicit override -> node default -> none");

      var streamNames = new HashSet<string>(StringComparer.Ordinal);
      foreach (var stream in camera.Streams ?? [])
      {
        if (string.IsNullOrWhiteSpace(stream.StreamName) || !streamNames.Add(stream.StreamName))
          throw new NodeConfigApplyRejectedException(
            $"camera '{camera.CameraId}' has an empty or duplicate stream name");
        if (!string.IsNullOrWhiteSpace(stream.RecordingProfileId) &&
            !profiles.ContainsKey(stream.RecordingProfileId))
          throw new NodeConfigApplyRejectedException(
            $"camera '{camera.CameraId}' stream '{stream.StreamName}' references missing recording profile");
        if (!string.IsNullOrWhiteSpace(stream.OverrideProfileId) &&
            !profiles.ContainsKey(stream.OverrideProfileId))
          throw new NodeConfigApplyRejectedException(
            $"camera '{camera.CameraId}' stream '{stream.StreamName}' references missing override profile");
        if (stream.OverrideRevision > long.MaxValue)
          throw new NodeConfigApplyRejectedException(
            $"camera '{camera.CameraId}' stream '{stream.StreamName}' override revision is out of range");
      }

      var filterIds = new HashSet<string>(StringComparer.Ordinal);
      foreach (var filter in camera.OnvifFilters ?? [])
      {
        RequireUuid(filter.Id, "ONVIF filter id");
        if (!filterIds.Add(filter.Id))
          throw new NodeConfigApplyRejectedException(
            $"camera '{camera.CameraId}' has duplicate ONVIF filter '{filter.Id}'");
      }

      var scheduleIds = new HashSet<string>(StringComparer.Ordinal);
      foreach (var scheduleId in camera.ScheduleIds ?? [])
      {
        if (!schedules.ContainsKey(scheduleId) || !scheduleIds.Add(scheduleId))
          throw new NodeConfigApplyRejectedException(
            $"camera '{camera.CameraId}' references missing or duplicate schedule '{scheduleId}'");
      }

      var assignedStorageIds = new HashSet<string>(StringComparer.Ordinal);
      foreach (var assignment in camera.StorageAssignments ?? [])
      {
        if (!storages.ContainsKey(assignment.StorageId) || !assignedStorageIds.Add(assignment.StorageId))
          throw new NodeConfigApplyRejectedException(
            $"camera '{camera.CameraId}' references missing or duplicate storage '{assignment.StorageId}'");
      }

      if (camera.Watch is not null &&
          !string.Equals(camera.Watch.CameraId, camera.CameraId, StringComparison.Ordinal))
        throw new NodeConfigApplyRejectedException(
          $"camera '{camera.CameraId}' analytics watch names another camera");
      if (camera.PtzCalibration is not null &&
          !string.Equals(camera.PtzCalibration.CameraId, camera.CameraId, StringComparison.Ordinal))
        throw new NodeConfigApplyRejectedException(
          $"camera '{camera.CameraId}' PTZ calibration names another camera");
      if (camera.PtzTrackingPolicy is not null)
      {
        if (!string.Equals(camera.PtzTrackingPolicy.CameraId, camera.CameraId, StringComparison.Ordinal))
          throw new NodeConfigApplyRejectedException(
            $"camera '{camera.CameraId}' PTZ tracking policy names another camera");
        var master = NullIfEmpty(camera.PtzTrackingPolicy.MasterCameraId);
        if (master is not null && !cameraIds.Contains(master) &&
            !(content.Cameras ?? []).Any(c => string.Equals(c.CameraId, master, StringComparison.Ordinal)))
          throw new NodeConfigApplyRejectedException(
            $"camera '{camera.CameraId}' PTZ tracking policy names master '{master}' outside this slice");
      }
      if (camera.PtzSlaveBinding is not null)
      {
        if (!string.Equals(camera.PtzSlaveBinding.SlaveCameraId, camera.CameraId, StringComparison.Ordinal))
          throw new NodeConfigApplyRejectedException(
            $"camera '{camera.CameraId}' PTZ slave binding names another slave");
        if (!cameraIds.Contains(camera.PtzSlaveBinding.MasterCameraId) &&
            !(content.Cameras ?? []).Any(c =>
              string.Equals(c.CameraId, camera.PtzSlaveBinding.MasterCameraId, StringComparison.Ordinal)))
          throw new NodeConfigApplyRejectedException(
            $"camera '{camera.CameraId}' PTZ slave binding names master " +
            $"'{camera.PtzSlaveBinding.MasterCameraId}' outside this slice");
        var ordinals = new HashSet<int>();
        foreach (var point in camera.PtzSlaveBinding.Points ?? [])
        {
          if (!ordinals.Add(point.Ordinal))
            throw new NodeConfigApplyRejectedException(
              $"camera '{camera.CameraId}' PTZ slave binding has duplicate point ordinal {point.Ordinal}");
        }
      }
    }

    foreach (var device in devices.Values.Where(d => d.Kind == "camera"))
    {
      if (!cameraIds.Contains(device.Id))
        throw new NodeConfigApplyRejectedException(
          $"camera device '{device.Id}' has no camera configuration in this slice");
    }

    var stopCameras = new HashSet<string>(StringComparer.Ordinal);
    foreach (var stop in content.AssignmentStops ?? [])
    {
      if (!Guid.TryParse(stop.MoveId, out _))
        throw new NodeConfigApplyRejectedException("assignment stop move_id must be a UUID");
      RequireUuid(stop.CameraId, "assignment stop camera id");
      if (!stopCameras.Add(stop.CameraId))
        throw new NodeConfigApplyRejectedException(
          $"assignment stop for camera '{stop.CameraId}' is listed twice");
      if (stop.AssignmentRevision == 0 || stop.AssignmentRevision > long.MaxValue)
        throw new NodeConfigApplyRejectedException(
          $"assignment stop for camera '{stop.CameraId}' has an invalid revision");
      var camera = (content.Cameras ?? []).FirstOrDefault(
        c => string.Equals(c.CameraId, stop.CameraId, StringComparison.Ordinal));
      if (camera is null)
        throw new NodeConfigApplyRejectedException(
          $"assignment stop for camera '{stop.CameraId}' has no matching camera in this slice");
      if (camera.AssignmentRevision != stop.AssignmentRevision)
        throw new NodeConfigApplyRejectedException(
          $"assignment stop for camera '{stop.CameraId}' revision {stop.AssignmentRevision} " +
          $"does not match the camera revision {camera.AssignmentRevision}");
      var required = (stop.RequiredExecutors ?? [])
        .Select(id => (id ?? string.Empty).Trim())
        .Where(id => id.Length > 0)
        .Distinct(StringComparer.Ordinal)
        .ToList();
      if (required.Count == 0)
        throw new NodeConfigApplyRejectedException(
          $"assignment stop for camera '{stop.CameraId}' has no required executors");
    }

    var fencedCameras = new HashSet<string>(StringComparer.Ordinal);
    foreach (var fence in content.AssignmentFences ?? [])
    {
      RequireUuid(fence.CameraId, "assignment fence camera id");
      if (!fencedCameras.Add(fence.CameraId))
        throw new NodeConfigApplyRejectedException(
          $"assignment fence for camera '{fence.CameraId}' is listed twice");
      if (fence.AssignmentRevision == 0 || fence.AssignmentRevision > long.MaxValue)
        throw new NodeConfigApplyRejectedException(
          $"assignment fence for camera '{fence.CameraId}' has an invalid revision");
      var camera = (content.Cameras ?? []).FirstOrDefault(
        c => string.Equals(c.CameraId, fence.CameraId, StringComparison.Ordinal));
      if (camera is not null && fence.AssignmentRevision > camera.AssignmentRevision)
        throw new NodeConfigApplyRejectedException(
          $"assignment fence for camera '{fence.CameraId}' revision {fence.AssignmentRevision} " +
          $"is newer than the slice camera revision {camera.AssignmentRevision}");
    }

    var purgeDevices = new HashSet<string>(StringComparer.Ordinal);
    foreach (var purge in content.DevicePurges ?? [])
    {
      RequireUuid(purge.DeviceId, "device purge device id");
      if (!purgeDevices.Add(purge.DeviceId))
        throw new NodeConfigApplyRejectedException(
          $"device purge barrier for '{purge.DeviceId}' is listed twice");
      if (string.IsNullOrWhiteSpace(purge.Kind))
        throw new NodeConfigApplyRejectedException(
          $"device purge barrier for '{purge.DeviceId}' has no kind");
      if (!string.Equals(purge.ServerId, serverId, StringComparison.Ordinal))
        throw new NodeConfigApplyRejectedException(
          $"device purge barrier for '{purge.DeviceId}' belongs to node '{purge.ServerId}', not '{serverId}'");
      RequireUuid(purge.DeviceGeneration, "device purge device generation");
      if (purge.AssignmentRevision > long.MaxValue)
        throw new NodeConfigApplyRejectedException(
          $"device purge barrier for '{purge.DeviceId}' has an out-of-range assignment revision");
      var required = (purge.RequiredExecutors ?? [])
        .Select(id => (id ?? string.Empty).Trim())
        .Where(id => id.Length > 0)
        .Distinct(StringComparer.Ordinal)
        .ToList();
      if (required.Count == 0)
        throw new NodeConfigApplyRejectedException(
          $"device purge barrier for '{purge.DeviceId}' has no required executors");
    }

    var partKeys = new HashSet<(string CameraId, string Kind, string Token)>();
    foreach (var part in content.Parts ?? [])
    {
      if (!cameraIds.Contains(part.CameraId))
        throw new NodeConfigApplyRejectedException(
          $"camera part '{part.Kind}/{part.Token}' references unknown camera '{part.CameraId}'");
      if (part.Kind is not ("digital_input" or "relay") || string.IsNullOrWhiteSpace(part.Token))
        throw new NodeConfigApplyRejectedException(
          $"camera '{part.CameraId}' has a malformed part ('{part.Kind}', '{part.Token}')");
      if (!partKeys.Add((part.CameraId, part.Kind, part.Token)))
        throw new NodeConfigApplyRejectedException(
          $"camera '{part.CameraId}' part '{part.Kind}/{part.Token}' is listed twice");
      RejectNul(part.Name, $"camera '{part.CameraId}' part name");
    }

    if (content.MapSlice is { } slice)
      ValidateMapSlice(slice, serverId);
    ValidateLocalReactions(content.LocalReactions ?? [], cameraIds);

    foreach (var storage in content.Storages ?? [])
      await storageProbe.ValidateAsync(storage.RootPath, storage.Disabled, ct);
  }

  private static void ValidateMapSlice(NodeConfigMapSlice slice, string serverId)
  {
    if (slice.Revision <= 0)
      throw new NodeConfigApplyRejectedException("map slice revision is out of range");
    if (slice.Length < 0 || slice.Length > int.MaxValue)
      throw new NodeConfigApplyRejectedException("map slice length is out of range");
    if (!Sha256Pattern.IsMatch(slice.Sha256 ?? string.Empty))
      throw new NodeConfigApplyRejectedException("map slice sha256 is malformed");
    byte[] payload;
    try
    {
      payload = Convert.FromBase64String(slice.PayloadBase64 ?? string.Empty);
    }
    catch (FormatException ex)
    {
      throw new NodeConfigApplyRejectedException("map slice payload is not valid base64", ex);
    }
    if (payload.LongLength != slice.Length)
      throw new NodeConfigApplyRejectedException(
        $"map slice length {payload.LongLength} does not match descriptor {slice.Length}");
    var hash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    if (!string.Equals(hash, slice.Sha256, StringComparison.Ordinal))
      throw new NodeConfigApplyRejectedException("map slice hash does not match its descriptor");
    var names = new HashSet<string>(StringComparer.Ordinal);
    foreach (var input in slice.InputVersions ?? [])
    {
      if (string.IsNullOrWhiteSpace(input.Name) || !names.Add(input.Name))
        throw new NodeConfigApplyRejectedException(
          $"map slice for '{serverId}' has a duplicate or empty input version name");
      RejectNul(input.Version, "map slice input version");
    }
    try
    {
      var document = VmsJournal.MapSliceCodec.Deserialize(payload);
      VmsJournal.MapSliceCodec.Validate(document);
      if (!string.Equals(document.ServerId, serverId, StringComparison.Ordinal))
        throw new InvalidDataException(
          $"map slice addresses node '{document.ServerId}', not '{serverId}'");
    }
    catch (InvalidDataException ex)
    {
      throw new NodeConfigApplyRejectedException(
        $"map slice payload is invalid: {ex.Message}", ex);
    }
  }

  private static void ValidateLocalReactions(
    IReadOnlyList<VmsJournal.LocalReaction> reactions, HashSet<string> cameraIds)
  {
    var subscriptionIds = new HashSet<string>(StringComparer.Ordinal);
    foreach (var reaction in reactions)
    {
      if (!Guid.TryParse(reaction.SubscriptionId, out _) ||
          !subscriptionIds.Add(reaction.SubscriptionId))
        throw new NodeConfigApplyRejectedException(
          $"local reaction '{reaction.SubscriptionId}' has an invalid or duplicate subscription id");
      if (reaction.Version <= 0)
        throw new NodeConfigApplyRejectedException(
          $"local reaction '{reaction.SubscriptionId}' has an invalid version");
      if (!string.Equals(reaction.Scope, VmsJournal.LocalReactionScopes.Local, StringComparison.Ordinal))
        throw new NodeConfigApplyRejectedException(
          $"local reaction '{reaction.SubscriptionId}' has unsupported scope '{reaction.Scope}'");
      if (reaction.EventName is not (VmsJournal.LocalReactionEvents.Sensor or
          VmsJournal.LocalReactionEvents.DeviceState))
        throw new NodeConfigApplyRejectedException(
          $"local reaction '{reaction.SubscriptionId}' has unsupported event '{reaction.EventName}'");
      if (reaction.CooldownMs < 0)
        throw new NodeConfigApplyRejectedException(
          $"local reaction '{reaction.SubscriptionId}' has a negative cooldown");
      if (reaction.Selector is null)
        throw new NodeConfigApplyRejectedException(
          $"local reaction '{reaction.SubscriptionId}' has no selector");
      if (reaction.Selector.MinConfidence is not null)
        throw new NodeConfigApplyRejectedException(
          $"local reaction '{reaction.SubscriptionId}' cannot select min_confidence locally");
      if (reaction.Actions is null || reaction.Actions.Count == 0)
        throw new NodeConfigApplyRejectedException(
          $"local reaction '{reaction.SubscriptionId}' has no actions");

      for (var i = 0; i < reaction.Actions.Count; i++)
      {
        var action = reaction.Actions[i];
        if (action.Position != i || action.Kind != "retain_recording")
          throw new NodeConfigApplyRejectedException(
            $"local reaction '{reaction.SubscriptionId}' has an unsupported action at {i}");
        if (action.Parameters.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !action.Parameters.TryGetProperty("cameras", out var cameras) ||
            cameras.ValueKind != System.Text.Json.JsonValueKind.Array)
          throw new NodeConfigApplyRejectedException(
            $"local reaction '{reaction.SubscriptionId}' action {i} has no cameras");
        foreach (var item in cameras.EnumerateArray())
        {
          var camera = item.ValueKind == System.Text.Json.JsonValueKind.String
            ? item.GetString()
            : null;
          if (string.IsNullOrEmpty(camera))
            throw new NodeConfigApplyRejectedException(
              $"local reaction '{reaction.SubscriptionId}' action {i} has an empty camera");
          if (camera == "source_camera")
          {
            if (reaction.EventName != VmsJournal.LocalReactionEvents.Sensor)
              throw new NodeConfigApplyRejectedException(
                $"local reaction '{reaction.SubscriptionId}' cannot use source_camera for '{reaction.EventName}'");
            continue;
          }
          if (!cameraIds.Contains(camera))
            throw new NodeConfigApplyRejectedException(
              $"local reaction '{reaction.SubscriptionId}' targets camera '{camera}' outside this node");
        }
      }
    }
  }

  private static void ValidateWindow(string scheduleId, NodeConfigRecordingScheduleWindow window)
  {
    if (window.StartSecond < 0 || window.StartSecond > 86400 ||
        window.EndSecond < 0 || window.EndSecond > 86400)
      throw new NodeConfigApplyRejectedException(
        $"recording schedule '{scheduleId}' window has seconds outside 0..86400");
    if (window.Kind == "weekly")
    {
      if (window.DayOfWeek is < 0 or > 6 || !string.IsNullOrWhiteSpace(window.Date))
        throw new NodeConfigApplyRejectedException(
          $"recording schedule '{scheduleId}' has an invalid weekly window");
    }
    else if (window.Kind == "date")
    {
      if (window.DayOfWeek is not null ||
          !DateOnly.TryParseExact(window.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _))
        throw new NodeConfigApplyRejectedException(
          $"recording schedule '{scheduleId}' has an invalid date window");
    }
    else
    {
      throw new NodeConfigApplyRejectedException(
        $"recording schedule '{scheduleId}' window kind '{window.Kind}' is unknown");
    }
  }

  private static void RequireLocalPair(NodeConfigNode node, NodeConfigLocalIdentity identity)
  {
    if (string.IsNullOrWhiteSpace(identity.ServerId) || string.IsNullOrWhiteSpace(identity.FsId) ||
        string.IsNullOrWhiteSpace(identity.OnvifId) || string.IsNullOrWhiteSpace(identity.LoggerId))
      throw new NodeConfigApplyRejectedException(
        "local node pair is incomplete in MEDIA_SERVER_PAIRS");
    if (!string.Equals(node.FsId, identity.FsId, StringComparison.Ordinal) ||
        !string.Equals(node.OnvifId, identity.OnvifId, StringComparison.Ordinal) ||
        !string.Equals(node.LoggerId, identity.LoggerId, StringComparison.Ordinal) ||
        !string.Equals(node.RoiId ?? string.Empty, identity.RoiId ?? string.Empty, StringComparison.Ordinal) ||
        !string.Equals(node.AnalyticsId ?? string.Empty, identity.AnalyticsId ?? string.Empty, StringComparison.Ordinal))
      throw new NodeConfigApplyRejectedException(
        $"artifact node pair ({node.FsId}, {node.OnvifId}, {node.LoggerId}, {node.RoiId}, " +
        $"{node.AnalyticsId}) does not match the local pair ({identity.FsId}, {identity.OnvifId}, " +
        $"{identity.LoggerId}, {identity.RoiId}, {identity.AnalyticsId})");
  }

  private static void ValidatePort(int port, string name, string serverId)
  {
    if (port <= 0 || port > 65535)
      throw new NodeConfigApplyRejectedException(
        $"MediaMTX server '{serverId}' has an invalid {name} port {port}");
  }

  private static void RequireUuid(string? value, string what)
  {
    if (string.IsNullOrWhiteSpace(value) || !UuidPattern.IsMatch(value))
      throw new NodeConfigApplyRejectedException($"{what} '{value}' is not a UUID");
  }

  private static string? NullIfEmpty(string? value) =>
    string.IsNullOrWhiteSpace(value) ? null : value.Trim();

  private static void RejectNul(string? value, string what)
  {
    if (value is not null && value.Contains('\0'))
      throw new NodeConfigApplyRejectedException($"{what} contains a NUL character");
  }
}
