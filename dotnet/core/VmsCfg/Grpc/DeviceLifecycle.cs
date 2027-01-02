using System.Text.Json.Nodes;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Vms.Cfg;
using VmsIntegration.Manifest;

namespace VmsCfg;

// One write's draft: the summary fields, the typed or generic configuration already normalised,
// and the assignment decision. The dispatcher owns identity, the assignment lock and the events;
// a handler owns the kind-specific rows.
public sealed record DeviceDraft(
  string Id,
  string Kind,
  string Integration,
  string Name,
  bool Enabled,
  bool HasConfig,
  CameraSetup? Camera,
  GenericConfig? Generic,
  JsonObject NormalizedConfig,
  string? InstanceAppId);

// A kind's lifecycle. Camera and manifest-driven devices differ in where the detail lives and in
// their side effects, not in the contract the RPCs expose. AfterCommit runs once the dispatcher's
// transaction has committed: the default storage and the runtime signal must not be sent from an
// uncommitted write. PreviousContainerId is the container the device left — a camera's old server
// on a move — so the dispatcher can address both ends of the handover.
public sealed record DeviceWriteResult(
  Device Device,
  Func<CancellationToken, Task>? AfterCommit,
  string? PreviousContainerId = null);

public interface IDeviceLifecycleHandler
{
  bool Handles(DeviceKindDescriptor descriptor);

  Task<DeviceWriteResult> CreateAsync(
    VmsCfgDbContext db, DeviceDraft draft, DeviceKindDescriptor descriptor, CancellationToken ct);

  Task<DeviceWriteResult> UpdateAsync(
    VmsCfgDbContext db, DeviceDraft draft, DeviceKindDescriptor descriptor, CancellationToken ct);

  Task<Device> LoadAsync(
    DbDevice row, DeviceKindDescriptor descriptor, string containerId, CancellationToken ct);

  Task<DeviceWriteResult> SetEnabledAsync(
    VmsCfgDbContext db, DbDevice row, bool enabled, CancellationToken ct);

  Task<DeviceWriteResult> DeleteAsync(
    VmsCfgDbContext db, DbDevice row, CancellationToken ct);
}

// The device registry's public surface, in front of the handlers. The RPCs delegate here; the
// dispatcher is the one place that resolves a kind, takes the assignment lock, writes the summary
// and announces the result.
public sealed class DeviceLifecycleService(
  DeviceRegistryStorage storage,
  IDbContextFactory<VmsCfgDbContext> dbFactory,
  IntegrationRegistry integrations,
  IEnumerable<IDeviceLifecycleHandler> handlers,
  IDeviceConfigNotifier notifier,
  IDevicePurgeNotifier purgeNotifier,
  ILogger<DeviceLifecycleService> logger,
  DeploymentProfile? profile = null)
{
  private readonly DeploymentProfile _profile = profile ?? DeploymentProfile.FromEnvironment();

  public async Task<ListDevicesResponse> ListAsync(
    ListDevicesRequest request, CancellationToken ct)
  {
    var page = await storage.ListAsync(
      request.Kind,
      request.Integration,
      request.ContainerId,
      request.InstanceAppId,
      request.Name,
      request.Unassigned,
      request.UnassignedInstance,
      string.IsNullOrEmpty(request.OrderBy) ? "name" : request.OrderBy,
      request.PageSize,
      request.PageToken,
      ct);

    var response = new ListDevicesResponse { NextPageToken = page.NextPageToken };
    response.Devices.AddRange(page.Rows.Select(row =>
      ToSummary(row.Device, row.ContainerId, row.RuntimeVersion)));
    return response;
  }

  public async Task<GetDeviceResponse> GetAsync(string id, CancellationToken ct)
  {
    var row = await storage.GetAsync(id, ct);
    if (row is null)
      return new GetDeviceResponse { Found = false };

    var kind = await KindAsync(row.Kind, row.Integration, ct);
    var handler = Handler(kind.Descriptor);
    var containerId = await ContainerIdAsync(row, ct);
    var device = await handler.LoadAsync(row, kind.Descriptor, containerId, ct);
    if (device.Summary is not null
        && string.Equals(row.Kind, DeviceKinds.Camera, StringComparison.Ordinal))
    {
      device.Summary.RuntimeVersion =
        await storage.GetCameraRuntimeVersionAsync(row.Id, ct);
    }
    return new GetDeviceResponse { Found = true, Device = device };
  }

  public async Task<CreateDeviceResponse> CreateAsync(
    CreateDeviceRequest request, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(request.Kind) || string.IsNullOrWhiteSpace(request.Integration))
      throw InvalidArgument("kind and integration are required");

    var kind = await integrations.GetKindAsync(request.Kind, request.Integration, ct)
      ?? throw InvalidArgument(
        $"kind '{request.Kind}' of integration '{request.Integration}' is not registered");

    var descriptor = kind.Descriptor;
    var generic = NormalizeConfig(
      descriptor,
      hasConfig: request.ConfigCase != CreateDeviceRequest.ConfigOneofCase.None,
      genericProvided: request.ConfigCase == CreateDeviceRequest.ConfigOneofCase.Generic,
      request.Generic,
      kind.Kind);
    var (id, identityError) = Identity(kind.Kind, request.Id, generic);
    if (id is null)
      throw InvalidArgument(identityError);

    var draft = new DeviceDraft(
      id,
      descriptor.Kind,
      descriptor.Integration,
      request.Name ?? string.Empty,
      request.HasEnabled ? request.Enabled : true,
      request.ConfigCase != CreateDeviceRequest.ConfigOneofCase.None,
      request.ConfigCase == CreateDeviceRequest.ConfigOneofCase.Camera ? request.Camera : null,
      request.ConfigCase == CreateDeviceRequest.ConfigOneofCase.Generic ? request.Generic : null,
      generic,
      request.HasInstanceAppId ? request.InstanceAppId : null);

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    await IntegrationLocks.AcquireDeviceAssignmentAsync(db, descriptor.Integration, ct);

    if (await db.Devices.AnyAsync(d => d.Id == id, ct))
      throw new RpcException(new Status(StatusCode.AlreadyExists, $"device '{id}' already exists"));

    await RequireKnownCameraServerAsync(db, descriptor, draft.Camera?.ServerId, ct);
    draft = draft with
    {
      InstanceAppId = await ResolveCreateAssignmentAsync(db, draft, descriptor, ct),
    };

    var handler = Handler(descriptor);
    var result = await handler.CreateAsync(db, draft, descriptor, ct);
    await tx.CommitAsync(ct);
    await AfterCommitAsync(result, ct);
    await NotifyAsync(result, descriptor, ct);
    return new CreateDeviceResponse { Device = result.Device };
  }

  public async Task<UpdateDeviceResponse> UpdateAsync(
    UpdateDeviceRequest request, CancellationToken ct)
  {
    var row = await storage.GetAnyAsync(request.Id, ct)
      ?? throw NotFound(request.Id);
    var kind = await KindAsync(row.Kind, row.Integration, ct);
    var descriptor = kind.Descriptor;
    var handler = Handler(descriptor);

    var generic = NormalizeConfig(
      descriptor,
      hasConfig: request.ConfigCase != UpdateDeviceRequest.ConfigOneofCase.None,
      genericProvided: request.ConfigCase == UpdateDeviceRequest.ConfigOneofCase.Generic,
      request.Generic,
      kind.Kind);

    if (string.Equals(kind.Kind.Identity.Rule, "uuid5", StringComparison.Ordinal))
    {
      var identity = Identity(kind.Kind, null, generic);
      if (identity.Id is null)
        throw InvalidArgument(identity.Error);
      if (!string.Equals(identity.Id, row.Id, StringComparison.Ordinal))
        throw InvalidArgument("an identity field cannot change on update");
    }

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    await IntegrationLocks.AcquireDeviceAssignmentAsync(db, descriptor.Integration, ct);

    var current = await storage.GetForUpdateAsync(db, request.Id, ct)
      ?? throw NotFound(request.Id);
    RequireStatus(current, DeviceStatuses.Active, "update");

    // Until 47i the shared-configuration contours (dev without TAVMS_ROLE, legacy standalone)
    // keep the baseline write path: a camera is moved to another server by an ordinary update
    // and never passes through a Site move operation. The new Site always fences the move.
    if (_profile.NewSiteProfile
        && string.Equals(descriptor.Kind, DeviceKinds.Camera, StringComparison.Ordinal))
    {
      await StorageLocks.AcquireCameraAsync(db, current.Id, ct);
      var oldServer = await db.CameraSetups.AsNoTracking()
        .Where(c => c.CameraId == current.Id)
        .Select(c => c.ServerId)
        .FirstOrDefaultAsync(ct) ?? string.Empty;
      var requestedServer = request.ConfigCase == UpdateDeviceRequest.ConfigOneofCase.Camera
        ? request.Camera?.ServerId ?? string.Empty
        : oldServer;
      if (!string.IsNullOrEmpty(requestedServer)
          && !string.Equals(oldServer, requestedServer, StringComparison.Ordinal))
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition,
          "moving a camera between nodes is a Site move operation; use BeginCameraMove"));
      var activeMoves = await db.CameraMoveOperations
        .Where(m => m.CameraId == current.Id &&
                    (m.Phase == CameraMovePhases.Preparing || m.Phase == CameraMovePhases.StoppingOld))
        .ToListAsync(ct);
      if (activeMoves.Count > 0)
      {
        var setup = await db.CameraSetups.SingleOrDefaultAsync(c => c.CameraId == current.Id, ct);
        if (setup is not null)
        {
          var now = DateTime.UtcNow;
          setup.AssignmentRevision = Math.Max(
            setup.AssignmentRevision, activeMoves.Max(m => m.AssignmentRevision)) + 1;
          foreach (var move in activeMoves)
          {
            move.Phase = CameraMovePhases.Cancelled;
            move.Detail = "cancelled by a new camera declaration";
            move.CancelledAt = now;
            move.UpdatedAt = now;
          }
          await db.SaveChangesAsync(ct);
        }
      }
    }

    // The read-modify-write caller (web_srv's partial PUT) read the config and is sending it back
    // whole; if anything moved in between, writing would silently drop that change.
    if (request.HasExpectedConfigRevision
        && request.ExpectedConfigRevision != (ulong)current.ConfigRevision)
    {
      throw new RpcException(new Status(
        StatusCode.Aborted, "device configuration changed; re-read and retry"));
    }

    await RequireKnownCameraServerAsync(db, descriptor,
      request.ConfigCase == UpdateDeviceRequest.ConfigOneofCase.Camera
        ? request.Camera?.ServerId
        : await CameraServerAsync(db, request.Id, ct),
      ct);

    var draft = new DeviceDraft(
      current.Id,
      descriptor.Kind,
      descriptor.Integration,
      request.HasName ? request.Name : current.Name,
      request.HasEnabled ? request.Enabled : current.Enabled,
      request.ConfigCase != UpdateDeviceRequest.ConfigOneofCase.None,
      request.ConfigCase == UpdateDeviceRequest.ConfigOneofCase.Camera ? request.Camera : null,
      request.ConfigCase == UpdateDeviceRequest.ConfigOneofCase.Generic ? request.Generic : null,
      generic,
      await ResolveUpdateAssignmentAsync(db, current, request, descriptor, ct));

    var device = await handler.UpdateAsync(db, draft, descriptor, ct);
    await tx.CommitAsync(ct);
    await AfterCommitAsync(device, ct);
    await NotifyAsync(device, descriptor, ct);
    return new UpdateDeviceResponse { Device = device.Device };
  }

  public async Task<OperationStatus> SetEnabledAsync(
    string id, bool enabled, CancellationToken ct)
  {
    var row = await storage.GetAnyAsync(id, ct) ?? throw NotFound(id);
    var kind = await KindAsync(row.Kind, row.Integration, ct);
    var handler = Handler(kind.Descriptor);

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var current = await storage.GetForUpdateAsync(db, id, ct) ?? throw NotFound(id);
    RequireStatus(current, DeviceStatuses.Active, "change enabled");
    var result = await handler.SetEnabledAsync(db, current, enabled, ct);
    await tx.CommitAsync(ct);
    await AfterCommitAsync(result, ct);
    await NotifyAsync(result, kind.Descriptor, ct);
    return new OperationStatus { Success = true };
  }

  public async Task<OperationStatus> TrashAsync(string id, CancellationToken ct)
  {
    var row = await storage.GetAnyAsync(id, ct) ?? throw NotFound(id);
    var kind = await KindAsync(row.Kind, row.Integration, ct);

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    await IntegrationLocks.AcquireDeviceAssignmentAsync(db, kind.Descriptor.Integration, ct);
    var current = await storage.GetForUpdateAsync(db, id, ct) ?? throw NotFound(id);
    RequireStatus(current, DeviceStatuses.Active, "move it to the trash");
    if (_profile.NewSiteProfile
        && string.Equals(kind.Descriptor.Kind, DeviceKinds.Camera, StringComparison.Ordinal))
    {
      await StorageLocks.AcquireCameraAsync(db, current.Id, ct);
      var activeMove = await db.CameraMoveOperations.AsNoTracking()
        .Where(m => m.CameraId == current.Id &&
                    (m.Phase == CameraMovePhases.Preparing || m.Phase == CameraMovePhases.StoppingOld))
        .OrderByDescending(m => m.CreatedAt)
        .FirstOrDefaultAsync(ct);
      if (activeMove is not null)
      {
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition,
          $"camera '{current.Id}' has an active move '{activeMove.MoveId}' ({activeMove.Phase}) " +
          $"to node '{activeMove.ToServerId}'; cancel the move before moving it to the trash"));
      }
    }
    current.Status = DeviceStatuses.Trashed;
    current.TrashedAt = DateTime.UtcNow;
    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);

    await NotifyStatusChangeAsync(current, kind.Descriptor, ct);
    return new OperationStatus { Success = true };
  }

  public async Task<OperationStatus> RestoreAsync(string id, CancellationToken ct)
  {
    var row = await storage.GetAnyAsync(id, ct) ?? throw NotFound(id);
    var kind = await KindAsync(row.Kind, row.Integration, ct);

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var current = await storage.GetForUpdateAsync(db, id, ct) ?? throw NotFound(id);
    RequireStatus(current, DeviceStatuses.Trashed, "restore");
    current.Status = DeviceStatuses.Active;
    current.TrashedAt = null;
    // The restored map node is a new incarnation: snapshots and events from the removed one carry
    // the old generation and must be dropped rather than accepted by the recreated node.
    current.Generation = Guid.NewGuid();
    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);

    await NotifyStatusChangeAsync(current, kind.Descriptor, ct);
    return new OperationStatus { Success = true };
  }

  public async Task<OperationStatus> BeginPurgeAsync(string id, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var current = await storage.GetForUpdateAsync(db, id, ct) ?? throw NotFound(id);

    if (string.Equals(current.Status, DeviceStatuses.Deleting, StringComparison.Ordinal))
    {
      if (_profile.NewSiteProfile)
      {
        // Legacy deleting rows from before the purge barrier existed get one lazily.
        await DevicePurgeBarrierStorage.EnsureAsync(db, current, ct);
        await db.SaveChangesAsync(ct);
      }
      await tx.CommitAsync(ct);
      return new OperationStatus { Success = true };
    }

    RequireStatus(current, DeviceStatuses.Trashed, "delete it permanently");
    current.Status = DeviceStatuses.Deleting;
    await db.SaveChangesAsync(ct);
    if (_profile.NewSiteProfile)
    {
      await DevicePurgeBarrierStorage.EnsureAsync(db, current, ct);
      await db.SaveChangesAsync(ct);
    }
    await tx.CommitAsync(ct);

    await NotifyPurgeRequestedAsync(current, ct);
    return new OperationStatus { Success = true };
  }

  public async Task<ListDevicesPendingPurgeResponse> ListPendingPurgeAsync(
    CancellationToken ct)
  {
    var rows = await storage.ListPendingPurgeAsync(ct);
    var response = new ListDevicesPendingPurgeResponse();
    if (!_profile.NewSiteProfile)
    {
      // The shared-configuration contour has no Node executors to wait for: the history owners
      // purge directly and VmsCfg finishes the device at once. Reported from the explicit profile,
      // never guessed from whether a link happens to be configured.
      response.Devices.AddRange(rows.Select(row => new PendingPurgeDevice
      {
        Id = row.Id,
        Kind = row.Kind,
        BarrierReady = true,
      }));
      return response;
    }

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var ids = rows
      .Where(row => Guid.TryParse(row.Id, out _))
      .Select(row => Guid.Parse(row.Id))
      .ToList();
    var snapshots = await DevicePurgeBarrierStorage.GetSnapshotsAsync(db, ids, ct);
    foreach (var row in rows)
    {
      var proto = new PendingPurgeDevice
      {
        Id = row.Id,
        Kind = row.Kind,
      };
      if (Guid.TryParse(row.Id, out var id) && snapshots.TryGetValue(id, out var snapshot))
      {
        proto.BarrierReady = snapshot.Ready;
        proto.DeviceGeneration = snapshot.DeviceGeneration;
        proto.Owners.AddRange(snapshot.Owners.Select(ToOwnerProto));
      }
      response.Devices.Add(proto);
    }
    return response;
  }

  public async Task<OperationStatus> CompletePurgeAsync(
    CompleteDevicePurgeRequest request, CancellationToken ct)
  {
    if (!Guid.TryParse(request.Id, out _))
      return new OperationStatus { Success = true };

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var current = await storage.GetForUpdateAsync(db, request.Id, ct);
    if (current is null)
      return new OperationStatus { Success = true };

    if (!string.IsNullOrEmpty(request.Kind)
        && !string.Equals(request.Kind, current.Kind, StringComparison.Ordinal))
    {
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition,
        $"device '{current.Id}' is of kind '{current.Kind}', not '{request.Kind}'"));
    }

    RequireStatus(current, DeviceStatuses.Deleting, "finish deleting it");
    if (_profile.NewSiteProfile)
    {
      // The history purge barrier is the durable gate: a device stays deleting until every known
      // owner of its intervals and queues confirmed the stop (or a retired node's carrier fate was
      // confirmed by an administrator). VmsCfg re-checks it here so a direct call cannot bypass it.
      await DevicePurgeBarrierStorage.RequireReadyAsync(db, current, ct);
    }
    var kind = await integrations.GetKindAsync(current.Kind, current.Integration, ct);
    if (kind is null)
    {
      // The integration was unregistered after the device entered the trash; the registry row is
      // still VmsCfg's and its foreign keys cascade the kind's detail tables.
      db.Devices.Remove(current);
      if (_profile.NewSiteProfile)
        await DevicePurgeBarrierStorage.RemoveAsync(db, ParseDeviceGuid(current.Id), ct);
      await db.SaveChangesAsync(ct);
      await tx.CommitAsync(ct);
      return new OperationStatus { Success = true };
    }

    var handler = Handler(kind.Value.Descriptor);
    var result = await handler.DeleteAsync(db, current, ct);
    if (_profile.NewSiteProfile)
      await DevicePurgeBarrierStorage.RemoveAsync(db, ParseDeviceGuid(current.Id), ct);
    await tx.CommitAsync(ct);
    await AfterCommitAsync(result, ct);
    return new OperationStatus { Success = true };
  }

  private async Task NotifyPurgeRequestedAsync(DbDevice row, CancellationToken ct)
  {
    try
    {
      await purgeNotifier.NotifyAsync(row.Kind, row.Id, ct);
    }
    catch (Exception ex)
    {
      // The status is committed; the pending-device poll recovers a missed event.
      logger.LogWarning(
        ex, "Announcing the purge of device '{DeviceId}' failed; polling will be the backstop",
        row.Id);
    }
  }

  public async Task<ListTrashedDevicesResponse> ListTrashedAsync(
    ListTrashedDevicesRequest request, CancellationToken ct)
  {
    var page = await storage.ListTrashedAsync(request.PageSize, request.PageToken, ct);
    var deletingIds = page.Rows
      .Where(row => row.Status == DeviceStatuses.Deleting && Guid.TryParse(row.Id, out _))
      .Select(row => Guid.Parse(row.Id))
      .ToList();
    IReadOnlyDictionary<Guid, DevicePurgeBarrierSnapshot> snapshots =
      new Dictionary<Guid, DevicePurgeBarrierSnapshot>();
    if (_profile.NewSiteProfile && deletingIds.Count > 0)
    {
      await using var db = await dbFactory.CreateDbContextAsync(ct);
      snapshots = await DevicePurgeBarrierStorage.GetSnapshotsAsync(db, deletingIds, ct);
    }

    var response = new ListTrashedDevicesResponse { NextPageToken = page.NextPageToken };
    foreach (var row in page.Rows)
    {
      var proto = new TrashedDevice
      {
        Id = row.Id,
        Kind = row.Kind,
        Integration = row.Integration,
        Name = row.Name,
        Status = row.Status,
        TrashedAt = row.TrashedAt is { } at
          ? Timestamp.FromDateTime(DateTime.SpecifyKind(at, DateTimeKind.Utc))
          : null,
      };
      if (row.Status == DeviceStatuses.Deleting && Guid.TryParse(row.Id, out var id))
      {
        if (!_profile.NewSiteProfile)
        {
          proto.PurgeReady = true;
        }
        else if (snapshots.TryGetValue(id, out var snapshot))
        {
          proto.PurgeReady = snapshot.Ready;
          proto.PurgeOwners.AddRange(snapshot.Owners.Select(ToOwnerProto));
        }
      }
      response.Devices.Add(proto);
    }
    return response;
  }

  private static Guid ParseDeviceGuid(string id) =>
    Guid.TryParse(id, out var parsed) ? parsed : Guid.Empty;

  private static DevicePurgeOwnerState ToOwnerProto(DevicePurgeOwnerSnapshot owner) => new()
  {
    ServerId = owner.ServerId,
    ExecutorId = owner.ExecutorId,
    Confirmed = owner.Confirmed,
    Error = owner.Error,
    Retired = owner.Retired,
    Disposition = owner.Disposition,
    ConfirmedBy = owner.ConfirmedBy,
  };

  private async Task NotifyStatusChangeAsync(
    DbDevice row, DeviceKindDescriptor descriptor, CancellationToken ct)
  {
    var containerId = await ContainerIdAsync(row, ct);
    var result = new DeviceWriteResult(
      new Device { Summary = ToSummary(row, containerId) },
      AfterCommit: null);
    await NotifyAsync(result, descriptor, ct);
  }

  private static void RequireStatus(DbDevice row, string expected, string operation)
  {
    if (string.Equals(row.Status, expected, StringComparison.Ordinal))
      return;

    throw new RpcException(new Status(
      StatusCode.FailedPrecondition,
      $"device '{row.Id}' is '{row.Status}'; cannot {operation}"));
  }

  // The write is already committed. A notification failure — the real notifier swallows its own,
  // but a test double or a future implementation may not — must not turn a saved device into an
  // error: the version key and the periodic resync are what recover a missed signal.
  private async Task NotifyAsync(
    DeviceWriteResult result, DeviceKindDescriptor descriptor, CancellationToken ct)
  {
    try
    {
      var device = result.Device;
      var containerId = device.Summary?.ContainerId ?? string.Empty;
      await notifier.NotifyAsync(
        descriptor.Kind, descriptor.Integration,
        device.Summary is null ? [] : [device.Summary.Id],
        DeviceConfigNotifier.Containers(result.PreviousContainerId, containerId),
        ct);
    }
    catch (Exception ex)
    {
      logger.LogWarning(
        ex, "Announcing device '{DeviceId}' failed; resync will be the backstop",
        result.Device.Summary?.Id);
    }
  }

  private async Task AfterCommitAsync(DeviceWriteResult result, CancellationToken ct)
  {
    if (result.AfterCommit is null)
      return;

    try
    {
      await result.AfterCommit(ct);
    }
    catch (Exception ex)
    {
      // The configuration is committed; the next resync or an operator can repair the side effect.
      logger.LogWarning(ex, "Post-commit work for device '{DeviceId}' failed", result.Device.Summary?.Id);
    }
  }

  private async Task<(ManifestKind Kind, DeviceKindDescriptor Descriptor)> KindAsync(
    string kind, string integration, CancellationToken ct)
  {
    return await integrations.GetKindAsync(kind, integration, ct)
      ?? throw InvalidArgument(
        $"kind '{kind}' of integration '{integration}' is no longer registered");
  }

  private IDeviceLifecycleHandler Handler(DeviceKindDescriptor descriptor) =>
    handlers.FirstOrDefault(h => h.Handles(descriptor))
    ?? throw InvalidArgument(
      $"kind '{descriptor.Kind}' of integration '{descriptor.Integration}' has no handler");

  private static JsonObject NormalizeConfig(
    DeviceKindDescriptor descriptor,
    bool hasConfig,
    bool genericProvided,
    GenericConfig? generic,
    ManifestKind kind)
  {
    if (!hasConfig)
      return new JsonObject();

    if (string.Equals(descriptor.ConfigStorage, "typed", StringComparison.Ordinal))
    {
      if (genericProvided)
        throw InvalidArgument($"kind '{descriptor.Kind}' requires a camera configuration");
      return new JsonObject();
    }

    if (!genericProvided)
      throw InvalidArgument($"kind '{descriptor.Kind}' requires a generic configuration");

    var input = ProtoJson.ToJsonObject(generic?.Fields);
    if (!DeviceConfigValidator.TryNormalize(kind, input, out var normalized, out var errors))
    {
      var first = errors[0];
      throw InvalidArgument($"{first.Path}: {first.Message}");
    }

    return normalized;
  }

  private static (string? Id, string Error) Identity(
    ManifestKind kind, string? requestedId, JsonObject config)
  {
    if (!DeviceIdentity.TryResolve(
        kind.Identity, requestedId, config, out var id, out var error))
      return (null, error);
    return (id, string.Empty);
  }

  private async Task<string?> ResolveCreateAssignmentAsync(
    VmsCfgDbContext db,
    DeviceDraft draft,
    DeviceKindDescriptor descriptor,
    CancellationToken ct)
  {
    if (!string.IsNullOrEmpty(draft.InstanceAppId))
    {
      await RequireInstanceAsync(db, descriptor.Integration, draft.InstanceAppId, ct);
      return draft.InstanceAppId;
    }

    if (string.Equals(descriptor.Kind, DeviceKinds.Camera, StringComparison.Ordinal))
      return await CameraAssignmentAsync(db, descriptor.Integration, draft.Camera?.ServerId, ct);

    var appIds = await InstanceAppIdsAsync(db, descriptor.Integration, ct);
    return appIds.Count switch
    {
      0 => null,
      1 => appIds[0],
      _ => throw new RpcException(new Status(
        StatusCode.FailedPrecondition,
        $"integration '{descriptor.Integration}' has {appIds.Count} instances; " +
        "the assignment must be explicit")),
    };
  }

  private async Task<string?> ResolveUpdateAssignmentAsync(
    VmsCfgDbContext db,
    DbDevice current,
    UpdateDeviceRequest request,
    DeviceKindDescriptor descriptor,
    CancellationToken ct)
  {
    if (request.ClearInstanceAssignment)
    {
      if (request.HasInstanceAppId)
        throw InvalidArgument("instance_app_id and clear_instance_assignment cannot both be set");
      return null;
    }

    if (request.HasInstanceAppId)
    {
      if (string.IsNullOrEmpty(request.InstanceAppId))
        throw InvalidArgument("instance_app_id must not be empty; use clear_instance_assignment");
      await RequireInstanceAsync(db, descriptor.Integration, request.InstanceAppId, ct);
      return request.InstanceAppId;
    }

    if (string.Equals(descriptor.Kind, DeviceKinds.Camera, StringComparison.Ordinal))
    {
      var oldServer = await CameraServerAsync(db, current.Id, ct);
      var newServer = request.ConfigCase == UpdateDeviceRequest.ConfigOneofCase.Camera
        ? request.Camera?.ServerId
        : oldServer;

      if (!string.Equals(oldServer, newServer, StringComparison.Ordinal))
        return await CameraAssignmentAsync(db, descriptor.Integration, newServer, ct);
    }

    if (!string.IsNullOrEmpty(current.InstanceAppId)
        && await InstanceExistsAsync(db, descriptor.Integration, current.InstanceAppId, ct))
      return current.InstanceAppId;

    var appIds = await InstanceAppIdsAsync(db, descriptor.Integration, ct);
    return appIds.Count == 1 ? appIds[0] : current.InstanceAppId;
  }

  // A camera can only be assigned to a node that is active in this Site's registry: an unknown or
  // registered-without-admission node is refused rather than stored as a dangling assignment.
  private static async Task RequireKnownCameraServerAsync(
    VmsCfgDbContext db,
    DeviceKindDescriptor descriptor,
    string? serverId,
    CancellationToken ct)
  {
    if (!string.Equals(descriptor.Kind, DeviceKinds.Camera, StringComparison.Ordinal) ||
        !string.Equals(descriptor.Integration, DeviceKinds.Onvif, StringComparison.Ordinal))
      return;
    if (string.IsNullOrWhiteSpace(serverId))
      throw InvalidArgument("server_id must not be empty");
    if (!await db.MediaServerNodes.AsNoTracking()
        .AnyAsync(n => n.ServerId == serverId && n.Active, ct))
      throw InvalidArgument($"server_id '{serverId}' is not a known media server");
  }

  private static async Task<string?> CameraAssignmentAsync(
    VmsCfgDbContext db,
    string integration,
    string? serverId,
    CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(serverId)
        || !string.Equals(integration, DeviceKinds.Onvif, StringComparison.Ordinal))
      return null;

    var onvifId = await db.MediaServerNodes.AsNoTracking()
      .Where(n => n.ServerId == serverId && n.Active)
      .Select(n => n.OnvifId)
      .FirstOrDefaultAsync(ct);

    if (string.IsNullOrEmpty(onvifId)
        || !await InstanceExistsAsync(db, integration, onvifId, ct))
      return null;

    return onvifId;
  }

  private static async Task<bool> InstanceExistsAsync(
    VmsCfgDbContext db, string integration, string appId, CancellationToken ct) =>
    await db.IntegrationInstances.AsNoTracking()
      .AnyAsync(i => i.IntegrationId == integration && i.AppId == appId, ct);

  private static async Task RequireInstanceAsync(
    VmsCfgDbContext db, string integration, string appId, CancellationToken ct)
  {
    if (!await InstanceExistsAsync(db, integration, appId, ct))
      throw new RpcException(new Status(
        StatusCode.NotFound,
        $"integration instance '{integration}/{appId}' is not registered"));
  }

  private static async Task<List<string>> InstanceAppIdsAsync(
    VmsCfgDbContext db, string integration, CancellationToken ct) =>
    await db.IntegrationInstances.AsNoTracking()
      .Where(i => i.IntegrationId == integration)
      .Select(i => i.AppId)
      .ToListAsync(ct);

  private static async Task<string> CameraServerAsync(
    VmsCfgDbContext db, string cameraId, CancellationToken ct) =>
    await db.CameraSetups.AsNoTracking()
      .Where(c => c.CameraId == cameraId)
      .Select(c => c.ServerId)
      .FirstOrDefaultAsync(ct) ?? string.Empty;

  private async Task<string> ContainerIdAsync(DbDevice row, CancellationToken ct)
  {
    if (!string.Equals(row.Kind, DeviceKinds.Camera, StringComparison.Ordinal))
      return string.Empty;

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    return await CameraServerAsync(db, row.Id, ct);
  }

  internal static DeviceSummary ToSummary(
    DbDevice row, string containerId, ulong runtimeVersion = 0) => new()
  {
    Id = row.Id,
    Kind = row.Kind,
    Integration = row.Integration,
    Name = row.Name,
    Enabled = row.Enabled,
    Generation = row.Generation.ToString(),
    ConfigRevision = (ulong)row.ConfigRevision,
    CreatedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc)),
    ContainerId = containerId,
    InstanceAppId = row.InstanceAppId ?? string.Empty,
    RuntimeVersion = runtimeVersion,
  };

  private static RpcException InvalidArgument(string message) =>
    new(new Status(StatusCode.InvalidArgument, message));

  private static RpcException NotFound(string id) =>
    new(new Status(StatusCode.NotFound, $"device '{id}' is not known"));
}

internal static class ProtoJson
{
  public static JsonObject ToJsonObject(Struct? fields)
  {
    if (fields is null)
      return new JsonObject();

    return JsonNode.Parse(JsonFormatter.Default.Format(fields)) as JsonObject
      ?? new JsonObject();
  }

  public static Struct ToStruct(JsonObject fields) =>
    JsonParser.Default.Parse<Struct>(fields.ToJsonString());
}
