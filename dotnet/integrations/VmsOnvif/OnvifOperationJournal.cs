using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Vms.Reactions;

namespace VmsOnvif;

/// <summary>One accepted ONVIF retention decision before it is sent to the local VmsFs.</summary>
public sealed record OnvifRetentionOperation(
  string DeliveryKey,
  string CameraId,
  string EventId,
  DateTime AlarmStartTs,
  uint TimeoutSeconds,
  string FilterText,
  string Topic,
  string SourceKey,
  string EpisodeUuid,
  DateTime LastSentAt,
  string Decision,
  string ParametersJson);

/// <summary>Durable ingress journal of accepted ONVIF operations on the Node's VmsSingleton.</summary>
public interface IOnvifOperationJournal
{
  /// <summary>Persists the operation atomically before RetainEvent is sent. Throws on failure so
  /// the caller retries the same key instead of sending an unrecorded operation.</summary>
  Task<string> AcceptAsync(OnvifRetentionOperation operation, CancellationToken ct);

  Task CompleteAsync(string deliveryKey, string outcome, string detail, CancellationToken ct);
}

/// <summary>The legacy contour has no local reactions database: the direct RetainEvent path runs
/// unchanged (plan 47 contract: do not replace the working run before 47i).</summary>
public sealed class NullOnvifOperationJournal : IOnvifOperationJournal
{
  public Task<string> AcceptAsync(OnvifRetentionOperation operation, CancellationToken ct) =>
    Task.FromResult(string.Empty);

  public Task CompleteAsync(string deliveryKey, string outcome, string detail, CancellationToken ct) =>
    Task.CompletedTask;
}

/// <summary>
/// Retry rules of an ONVIF retention delivery (plan 47e §2.3): the ingress journal is retried with
/// the same operation/key before any send, and a lost or retryable RetainEvent response repeats
/// the same request (same event id and delivery key) instead of opening a new alarm.
/// </summary>
public static class OnvifDelivery
{
  public const int DefaultAttempts = 3;
  public static readonly TimeSpan DefaultDelay = TimeSpan.FromMilliseconds(250);

  public static async Task<bool> AcceptWithRetryAsync(
    IOnvifOperationJournal journal,
    OnvifRetentionOperation operation,
    ILogger logger,
    int attempts = DefaultAttempts,
    TimeSpan? delay = null,
    CancellationToken ct = default)
  {
    Exception? last = null;
    for (var attempt = 1; attempt <= attempts; attempt++)
    {
      try
      {
        await journal.AcceptAsync(operation, ct);
        return true;
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        last = ex;
        logger.LogWarning(ex,
          "Accepting ONVIF operation '{DeliveryKey}' failed (attempt {Attempt}/{Attempts})",
          operation.DeliveryKey, attempt, attempts);
        if (attempt < attempts)
        {
          try { await Task.Delay(delay ?? DefaultDelay, ct); }
          catch (OperationCanceledException) { break; }
        }
      }
    }
    if (last is not null)
      logger.LogWarning(last, "Giving up accepting ONVIF operation '{DeliveryKey}'",
        operation.DeliveryKey);
    return false;
  }

  public static async Task<Vms.Fs.OperationStatus?> RetainEventWithRetryAsync(
    Func<Task<Vms.Fs.OperationStatus>> send,
    string cameraId,
    ILogger logger,
    int attempts = DefaultAttempts,
    TimeSpan? delay = null,
    CancellationToken ct = default)
  {
    Vms.Fs.OperationStatus? lastStatus = null;
    Exception? lastError = null;
    for (var attempt = 1; attempt <= attempts; attempt++)
    {
      try
      {
        var status = await send();
        lastStatus = status;
        lastError = null;
        if (status.Status != Vms.Fs.OperationStatus.Types.Status.RetryableFailure)
          return status;
        logger.LogWarning(
          "RetainEvent for camera {CameraId} retryable failure (attempt {Attempt}/{Attempts}): {Message}",
          cameraId, attempt, attempts, status.Message);
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        lastError = ex;
        logger.LogWarning(ex,
          "RetainEvent for camera {CameraId} failed (attempt {Attempt}/{Attempts})",
          cameraId, attempt, attempts);
      }
      if (attempt < attempts)
      {
        try { await Task.Delay(delay ?? DefaultDelay, ct); }
        catch (OperationCanceledException) { break; }
      }
    }
    if (lastError is not null)
      logger.LogError(lastError,
        "RetainEvent for camera {CameraId} failed after {Attempts} attempts",
        cameraId, attempts);
    return lastError is null ? lastStatus : null;
  }
}

public sealed class DaprOnvifOperationJournal(
  ReactionsService.ReactionsServiceClient client,
  ILogger<DaprOnvifOperationJournal> logger) : IOnvifOperationJournal
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

  public async Task<string> AcceptAsync(
    OnvifRetentionOperation operation, CancellationToken ct)
  {
    var request = new AcceptRetentionOperationRequest
    {
      DeliveryKey = operation.DeliveryKey,
      CameraId = operation.CameraId,
      EventId = operation.EventId,
      AlarmStartTs = Timestamp.FromDateTime(
        DateTime.SpecifyKind(operation.AlarmStartTs, DateTimeKind.Utc)),
      TimeoutSeconds = operation.TimeoutSeconds,
      FilterText = operation.FilterText,
      Topic = operation.Topic,
      SourceKey = operation.SourceKey,
      EpisodeUuid = operation.EpisodeUuid,
      LastSentAt = Timestamp.FromDateTime(
        DateTime.SpecifyKind(operation.LastSentAt, DateTimeKind.Utc)),
      Decision = operation.Decision,
      ParametersJson = ByteString.CopyFromUtf8(operation.ParametersJson),
    };
    var response = await client.AcceptRetentionOperationAsync(
      request, deadline: DateTime.UtcNow.Add(CallTimeout), cancellationToken: ct);
    if (!response.Accepted)
      throw new InvalidOperationException(
        $"ONVIF operation '{operation.DeliveryKey}' was not accepted by the ingress journal");
    return response.JobId;
  }

  public async Task CompleteAsync(
    string deliveryKey, string outcome, string detail, CancellationToken ct)
  {
    try
    {
      await client.CompleteOperationAsync(
        new CompleteOperationRequest
        {
          DeliveryKey = deliveryKey,
          Outcome = outcome,
          Detail = detail,
        },
        deadline: DateTime.UtcNow.Add(CallTimeout), cancellationToken: ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      // The operation itself already reached VmsFs; a failed completion only leaves the job
      // pending in the journal for diagnosis.
      logger.LogWarning(ex,
        "Recording the outcome of ONVIF operation '{DeliveryKey}' failed", deliveryKey);
    }
  }
}
