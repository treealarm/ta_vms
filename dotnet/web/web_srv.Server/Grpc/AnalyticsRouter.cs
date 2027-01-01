using Grpc.Core;
using Vms.Analytics;

namespace web_srv;

/// <summary>
/// The deployment's VmsAnalytics instances, as read from VmsCfg's node registry. A node's
/// analytics_id is empty when that node runs no analytics (callers skip it).
/// </summary>
public interface IAnalyticsDirectory
{
  /// <summary>Why archive analytics cannot be addressed in this profile, or null when it can.</summary>
  string? UnavailableReason { get; }
  IReadOnlyList<string> AllAnalyticsIds { get; }
  string? AnalyticsIdForServer(string? serverId);
  VmsAnalyticsService.VmsAnalyticsServiceClient ClientFor(string analyticsId);
}

/// <summary>Which node owns a camera — implemented by <see cref="OnvifRouter"/>.</summary>
public interface ICameraNodeResolver
{
  Task<string> ResolveServerIdAsync(string cameraId, CancellationToken ct);
}

/// <summary>
/// Routes analytics RPCs to the right node and fans out where every node has an answer.
/// </summary>
/// <remarks>
/// Shared database reads/writes (list, search over stored vectors) can be served by any instance;
/// local-disk work (crop bytes, probe re-embedding from a crop) must go to the node named in the
/// row's server_id; the live streams and the debug activity ring exist per instance and are merged.
/// </remarks>
public sealed class AnalyticsRouter(
  IAnalyticsDirectory directory,
  ICameraNodeResolver cameras,
  ILogger<AnalyticsRouter> logger)
{
  private static readonly TimeSpan FanOutTimeout = TimeSpan.FromSeconds(3);

  /// <summary>True when this deployment profile can address archive analytics at all.</summary>
  public bool Available => directory.UnavailableReason is null;

  /// <summary>Why archive analytics is unavailable in this profile, or null when it is available.</summary>
  public string? UnavailableReason => directory.UnavailableReason;

  /// <summary>A failure that means "this instance is not the one to ask, try another".</summary>
  internal static bool RetryAnotherInstance(RpcException ex, CancellationToken ct) =>
    !ct.IsCancellationRequested
    && ex.StatusCode is StatusCode.Unavailable or StatusCode.Cancelled or StatusCode.DeadlineExceeded;

  /// <summary>The camera's node analytics id, or null when the camera is unknown or its node names none.</summary>
  public async Task<string?> AnalyticsIdForCameraAsync(string cameraId, CancellationToken ct)
  {
    if (directory.UnavailableReason is not null)
      return null;

    try
    {
      var serverId = await cameras.ResolveServerIdAsync(cameraId, ct);
      return directory.AnalyticsIdForServer(serverId);
    }
    catch (InvalidOperationException ex)
    {
      // Unknown camera or no media server assigned: nothing to route to.
      logger.LogDebug(ex, "No analytics route for camera '{CameraId}'", cameraId);
      return null;
    }
  }

  public async Task<ListDetectionsResponse> ListDetectionsAsync(
    ListDetectionsRequest request, CancellationToken ct)
  {
    var (_, response) = await CallAnyAsync(
      (client, token) => client.ListDetectionsAsync(request, new CallOptions(cancellationToken: token)).ResponseAsync,
      ct);
    return response;
  }

  /// <summary>
  /// Crop JPEG of a detection. Metadata (camera and origin node) is read from any instance, since
  /// the database is shared; the file itself is on the origin node's disk and is fetched there.
  /// </summary>
  public async Task<GetDetectionCropResponse> GetDetectionCropAsync(string detectionUid, CancellationToken ct)
  {
    var (answeringId, response) = await CallAnyAsync(
      (client, token) => client.GetDetectionCropAsync(
        new GetDetectionCropRequest { DetectionUid = detectionUid },
        new CallOptions(cancellationToken: token)).ResponseAsync,
      ct);

    if (string.IsNullOrEmpty(response.CameraId) || !response.Jpeg.IsEmpty)
      return response;

    var ownerId = directory.AnalyticsIdForServer(response.ServerId);
    if (string.IsNullOrWhiteSpace(ownerId)
        || string.Equals(ownerId, answeringId, StringComparison.OrdinalIgnoreCase))
      return response;

    try
    {
      var owned = await directory.ClientFor(ownerId).GetDetectionCropAsync(
        new GetDetectionCropRequest { DetectionUid = detectionUid },
        new CallOptions(cancellationToken: ct)).ResponseAsync;
      // Keep the metadata from the first answer if a degraded owner returned none.
      return string.IsNullOrEmpty(owned.CameraId) ? response : owned;
    }
    catch (RpcException ex) when (ex.StatusCode is StatusCode.Unavailable or StatusCode.NotFound or StatusCode.Cancelled)
    {
      // The origin node is gone or restarting: answer without the JPEG (the controller turns that
      // into 404 like a missing crop).
      logger.LogWarning(ex,
        "Crop for detection '{DetectionUid}' lives on node '{ServerId}' ('{AnalyticsId}'), which did not answer",
        detectionUid, response.ServerId, ownerId);
      return response;
    }
  }

  public async Task<SearchSimilarDetectionsResponse> SearchSimilarDetectionsAsync(
    SearchSimilarDetectionsRequest request, CancellationToken ct)
  {
    switch (request.ProbeCase)
    {
      case SearchSimilarDetectionsRequest.ProbeOneofCase.DetectionProbe:
      {
        // The probe and its crop fallback live on the node that wrote the detection.
        var meta = await GetDetectionCropAsync(request.DetectionProbe.DetectionUid, ct);
        var analyticsId = string.IsNullOrEmpty(meta.CameraId)
          ? null
          : directory.AnalyticsIdForServer(meta.ServerId);
        return await CallOnOrAnyAsync(analyticsId, SearchCall(request), ct);
      }
      case SearchSimilarDetectionsRequest.ProbeOneofCase.ArchiveProbe:
      {
        // Vectors are in the shared database; the crop fallback can only see the current node.
        var analyticsId = await AnalyticsIdForCameraAsync(request.ArchiveProbe.CameraId, ct);
        return await CallOnOrAnyAsync(analyticsId, SearchCall(request), ct);
      }
      case SearchSimilarDetectionsRequest.ProbeOneofCase.ImageProbe:
        return await CallAnyWorkerAsync(SearchCall(request), ct);
      default:
        throw new RpcException(new Status(StatusCode.InvalidArgument, "exactly one probe must be set"));
    }
  }

  private static Func<VmsAnalyticsService.VmsAnalyticsServiceClient, CancellationToken, Task<SearchSimilarDetectionsResponse>>
    SearchCall(SearchSimilarDetectionsRequest request) =>
    (client, token) => client.SearchSimilarDetectionsAsync(request, new CallOptions(cancellationToken: token)).ResponseAsync;

  /// <summary>
  /// The stateless motion estimate needs a worker, not a particular node: try instances in order
  /// until one with a worker answers. "no analytics workers configured" is a node without workers,
  /// not a final answer, while there are other instances to try.
  /// </summary>
  public async Task<EstimateGlobalMotionResponse> EstimateGlobalMotionAsync(
    EstimateGlobalMotionRequest request, CancellationToken ct)
  {
    var ids = RequireInstances();
    RpcException? lastError = null;
    EstimateGlobalMotionResponse? lastResponse = null;
    foreach (var id in ids)
    {
      try
      {
        var response = await directory.ClientFor(id).EstimateGlobalMotionAsync(
          request, new CallOptions(cancellationToken: ct)).ResponseAsync;
        if (response.Success)
          return response;
        lastResponse = response;
        if (!string.Equals(response.Error, "no analytics workers configured", StringComparison.OrdinalIgnoreCase))
          return response;
      }
      catch (RpcException ex) when (RetryAnotherInstance(ex, ct))
      {
        lastError = ex;
        logger.LogWarning(ex, "Analytics instance '{AnalyticsId}' did not answer EstimateGlobalMotion", id);
      }
    }
    if (lastResponse is not null)
      return lastResponse;
    throw lastError ?? new RpcException(new Status(StatusCode.Unavailable, "no analytics instance answered"));
  }

  /// <summary>The calibration probe must stay on the camera's own node: two JPEG frames are camera
  /// data, and a node that cannot estimate motion must answer rather than have its frames sent to
  /// an arbitrary neighbour.</summary>
  public async Task<EstimateGlobalMotionResponse> EstimateGlobalMotionAsync(
    EstimateGlobalMotionRequest request, string cameraId, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(cameraId))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "camera_id is required"));
    var analyticsId = await AnalyticsIdForCameraAsync(cameraId, ct)
      ?? throw new ServiceNotReadyException(
        $"No analytics instance is assigned to camera '{cameraId}'");
    try
    {
      return await directory.ClientFor(analyticsId).EstimateGlobalMotionAsync(
        request, new CallOptions(cancellationToken: ct)).ResponseAsync;
    }
    catch (RpcException ex) when (RetryAnotherInstance(ex, ct))
    {
      logger.LogWarning(ex,
        "Analytics instance '{AnalyticsId}' of camera '{CameraId}' did not answer EstimateGlobalMotion",
        analyticsId, cameraId);
      throw;
    }
  }

  /// <summary>
  /// The debug activity ring is in memory in each instance: ask every node and merge the latest
  /// entries. A node that does not answer is skipped rather than failing the whole feed.
  /// </summary>
  public async Task<GetAnalyticsActivityResponse> GetAnalyticsActivityAsync(uint limit, CancellationToken ct)
  {
    var ids = RequireInstances();
    var options = new CallOptions(
      deadline: DateTime.UtcNow.Add(FanOutTimeout), cancellationToken: ct);
    var tasks = ids.Select(async id =>
    {
      try
      {
        var response = await directory.ClientFor(id).GetAnalyticsActivityAsync(
          new GetAnalyticsActivityRequest { Limit = limit }, options).ResponseAsync;
        return response.Events;
      }
      catch (RpcException ex) when (!ct.IsCancellationRequested)
      {
        logger.LogWarning(ex, "Analytics instance '{AnalyticsId}' did not answer GetAnalyticsActivity", id);
        return null;
      }
    });

    var lists = await Task.WhenAll(tasks);
    var merged = new GetAnalyticsActivityResponse();
    merged.Events.AddRange(lists
      .Where(list => list is not null)
      .SelectMany(list => list!)
      .OrderByDescending(e => e.DetectedAt?.ToDateTime() ?? DateTime.MinValue)
      .Take(limit > 0 ? (int)limit : 50));
    return merged;
  }

  private async Task<T> CallOnOrAnyAsync<T>(
    string? analyticsId,
    Func<VmsAnalyticsService.VmsAnalyticsServiceClient, CancellationToken, Task<T>> call,
    CancellationToken ct)
  {
    if (!string.IsNullOrWhiteSpace(analyticsId))
      return await call(directory.ClientFor(analyticsId), ct);
    return (await CallAnyAsync(call, ct)).Value;
  }

  private async Task<SearchSimilarDetectionsResponse> CallAnyWorkerAsync(
    Func<VmsAnalyticsService.VmsAnalyticsServiceClient, CancellationToken, Task<SearchSimilarDetectionsResponse>> call,
    CancellationToken ct) =>
    (await CallAnyWithPredicateAsync(call, (ex, token) =>
      RetryAnotherInstance(ex, token)
      || (ex.StatusCode == StatusCode.FailedPrecondition
          && ex.Status.Detail is "photo search unavailable" or "kind space unavailable"),
      ct)).Value;

  private async Task<(string AnalyticsId, T Value)> CallAnyAsync<T>(
    Func<VmsAnalyticsService.VmsAnalyticsServiceClient, CancellationToken, Task<T>> call,
    CancellationToken ct) =>
    await CallAnyWithPredicateAsync(call, RetryAnotherInstance, ct);

  private async Task<(string AnalyticsId, T Value)> CallAnyWithPredicateAsync<T>(
    Func<VmsAnalyticsService.VmsAnalyticsServiceClient, CancellationToken, Task<T>> call,
    Func<RpcException, CancellationToken, bool> tryNext,
    CancellationToken ct)
  {
    var ids = RequireInstances();
    RpcException? last = null;
    foreach (var id in ids)
    {
      try
      {
        var value = await call(directory.ClientFor(id), ct);
        return (id, value);
      }
      catch (RpcException ex) when (tryNext(ex, ct))
      {
        last = ex;
        logger.LogWarning(ex, "Analytics instance '{AnalyticsId}' failed; trying the next instance", id);
      }
    }
    throw last ?? new RpcException(new Status(StatusCode.Unavailable, "no analytics instance answered"));
  }

  private IReadOnlyList<string> RequireInstances()
  {
    if (directory.UnavailableReason is { } reason)
      throw new ServiceNotReadyException(reason);

    var ids = directory.AllAnalyticsIds;
    if (ids.Count == 0)
      throw new ServiceNotReadyException(
        "No VmsAnalytics instance is registered in the deployment (node registry has no analytics_id)");
    return ids;
  }
}
