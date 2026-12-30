using Dapr.Client;
using Grpc.Core;
using Vms.Cfg;

namespace VmsCfg;

public class StorageServiceImpl(
  StorageDb db,
  CameraConfigService cameraConfig,
  DaprClient daprClient,
  ILogger<StorageServiceImpl> logger) : StorageService.StorageServiceBase
{
  private const string CameraStorageChangedTopic = "camera-storage-changed";
  // A change to a storage itself: its path, its reservation, whether it takes writes at all, or
  // its removal. Separate from camera-storage-changed, which is about one camera's assignments.
  private const string StorageConfigChangedTopic = "storage-config-changed";
  private static readonly string PubSubName =
    Environment.GetEnvironmentVariable("PUBSUB_NAME")
      ?? throw new InvalidOperationException("Required environment variable 'PUBSUB_NAME' is not set");

  /// <summary>
  /// Announces that a storage changed. Without this, disabling one takes effect only when every
  /// cache downstream happens to expire — VmsFs's and video_srv's TTLs run in series, so a
  /// storage taken out of service kept accepting recordings for up to two minutes.
  /// </summary>
  private void PublishStorageConfigChanged(string storageId) =>
    _ = Task.Run(async () =>
    {
      try { await daprClient.PublishEventAsync(PubSubName, StorageConfigChangedTopic, storageId); }
      catch (Exception ex) { logger.LogWarning(ex, "storage-config-changed publish failed for '{StorageId}'", storageId); }
    });

  private void PublishStorageChanged(string cameraId) =>
    _ = Task.Run(async () =>
    {
      try { await daprClient.PublishEventAsync(PubSubName, CameraStorageChangedTopic, cameraId); }
      catch (Exception ex) { logger.LogWarning(ex, "camera-storage-changed publish failed for '{CameraId}'", cameraId); }
    });
  public override async Task<OperationStatus> AddStorage(Storage request, ServerCallContext context)
  {
    // The id is the row's key and nothing a person reads — root_path is the storage's name. A
    // caller that does not name one gets a fresh UUID; one that names a non-UUID is refused here
    // rather than by a uuid column deep in the insert.
    if (string.IsNullOrWhiteSpace(request.StorageId))
      request.StorageId = Guid.NewGuid().ToString();
    if (!Guid.TryParse(request.StorageId, out _))
      return new OperationStatus { Success = false, Message = "storage_id must be a UUID" };
    if (string.IsNullOrWhiteSpace(request.RootPath))
      return new OperationStatus { Success = false, Message = "root_path must not be empty" };
    if (string.IsNullOrWhiteSpace(request.OwnerServerId))
      return new OperationStatus { Success = false, Message = "owner_server_id is required" };

    try
    {
      await db.AddStorageAsync(request, context.CancellationToken);
    }
    catch (InvalidOperationException ex)
    {
      return new OperationStatus { Success = false, Message = ex.Message };
    }
    logger.LogInformation(
      "Storage '{StorageId}' added (root={RootPath}, disabled={Disabled})",
      request.StorageId, request.RootPath, request.Disabled);
    // A volume that just arrived (or became enabled) may be the one pending cameras waited for.
    await cameraConfig.CompletePendingStorageAssignmentsAsync(null, context.CancellationToken);
    PublishStorageConfigChanged(request.StorageId);
    return new OperationStatus { Success = true };
  }

  public override async Task<OperationStatus> RemoveStorage(StorageRequest request, ServerCallContext context)
  {
    var removed = await db.RemoveStorageAsync(request.StorageId, context.CancellationToken);
    if (removed)
    {
      logger.LogInformation("Storage '{StorageId}' removed", request.StorageId);
      PublishStorageConfigChanged(request.StorageId);
    }
    return new OperationStatus { Success = removed, Message = removed ? "" : "Storage not found" };
  }

  public override async Task<ListStoragesResponse> ListStorages(
    ListStoragesRequest request, ServerCallContext context)
  {
    var response = new ListStoragesResponse();
    response.Storages.AddRange(await db.ListStoragesAsync(context.CancellationToken));
    return response;
  }

  public override async Task<OperationStatus> SetCameraStorages(
    SetCameraStoragesRequest request, ServerCallContext context)
  {
    if (!Guid.TryParse(request.CameraId, out _))
      return new OperationStatus { Success = false, Message = "camera_id must be a UUID" };

    try
    {
      await db.SetCameraStoragesAsync(request.CameraId, request.Assignments, context.CancellationToken);
    }
    catch (InvalidOperationException ex)
    {
      return new OperationStatus { Success = false, Message = ex.Message };
    }
    logger.LogInformation("Camera '{CameraId}' storage assignments updated ({Count} entries)", request.CameraId, request.Assignments.Count);
    // The revision bump committed with the rows; the declarative announcement addresses the
    // camera's node, while camera-storage-changed stays for the consumers already subscribed.
    await cameraConfig.AnnounceCameraConfigAsync(request.CameraId, context.CancellationToken);
    PublishStorageChanged(request.CameraId);
    return new OperationStatus { Success = true };
  }

  public override async Task<GetCameraStoragesResponse> GetCameraStorages(
    CameraStoragesRequest request, ServerCallContext context)
  {
    var assignments = await db.GetCameraStoragesAsync(request.CameraId, context.CancellationToken);
    var response = new GetCameraStoragesResponse();
    response.Assignments.AddRange(assignments);
    return response;
  }

}
