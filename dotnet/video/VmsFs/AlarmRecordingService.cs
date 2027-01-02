using VmsLog;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Vms.Cfg;
using Vms.Control;
using web_srv.Types.Recording;
using RecordingMode = Vms.Cfg.RecordingMode;

namespace VmsFs;

// Applies durable alarm-recording jobs (plan 47e §1). Retention writes the job in the same
// transaction as the episode and outbox fact; this service asks the local VmsCfg to raise the
// alarm lease with the fact-time revision checks, re-reads the current per-stream recording
// decision and brings it to the media server. A job is completed only after every target stream
// acknowledged the decision, so a retry after a lost response re-applies the *current* decision
// instead of trusting an unchanged deadline.
public sealed class AlarmRecordingService(
  CfgService.CfgServiceClient cfgClient,
  CameraSetupCache setupCache,
  ILogger<AlarmRecordingService> logger,
  NodeConfigConsumerTracker? consumerTracker = null,
  AlarmRecordingJobStore? jobs = null,
  Func<string, CameraControlService.CameraControlServiceClient>? mediaClientFactory = null)
{
  private readonly Func<string, CameraControlService.CameraControlServiceClient> _mediaClientFactory =
    mediaClientFactory ?? GetMediaClient;

  private static readonly TimeSpan CfgCallTimeout = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan MediaCallTimeout = TimeSpan.FromSeconds(5);

  private static CallOptions CfgOptions(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.Add(CfgCallTimeout), cancellationToken: ct);

  private static CallOptions MediaOptions(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.Add(MediaCallTimeout), cancellationToken: ct);

  private static CameraControlService.CameraControlServiceClient GetMediaClient(string serverId) =>
    new(DaprInvocation.CreateInvoker(serverId));

  /// <summary>
  /// Processes every pending job of one retention episode. Called immediately after RetainEvent
  /// commits (also for a duplicate delivery key, which may be the retry after a crash between the
  /// commit and the executor call) and by the retry loop.
  /// </summary>
  public async Task ProcessEventAsync(Guid eventUuid, CancellationToken ct)
  {
    if (jobs is null)
      return;
    var pending = await jobs.ListPendingForEventAsync(eventUuid, ct);
    foreach (var job in pending)
      await ProcessJobAsync(job, ct);
  }

  public async Task ProcessJobAsync(AlarmRecordingJob job, CancellationToken ct)
  {
    if (jobs is null)
      return;
    try
    {
      if (job.Until <= DateTime.UtcNow)
      {
        logger.LogInformation(
          "Alarm recording job for camera '{CameraId}' stream='{StreamName}' already expired; not applying",
          job.CameraId, job.StreamName);
        await jobs.CompleteAsync(job.EventUuid, job.Revision, "expired", ct);
        return;
      }

      var streamName = string.IsNullOrWhiteSpace(job.StreamName) ? null : job.StreamName;
      var request = new ActivateAlarmOverrideRequest
      {
        CameraId = job.CameraId,
        Until = Timestamp.FromDateTime(DateTime.SpecifyKind(job.Until, DateTimeKind.Utc)),
        ExpectedAssignmentRevision = job.AssignmentRevision,
      };
      if (streamName is not null)
        request.StreamName = streamName;
      foreach (var (name, revision) in job.OverrideRevisions)
      {
        if (!string.IsNullOrWhiteSpace(name) && revision >= 0)
          request.ExpectedOverrideRevisions[name] = (ulong)revision;
      }

      ActivateAlarmOverrideResponse activation;
      try
      {
        activation = await cfgClient.ActivateAlarmOverrideAsync(request, CfgOptions(ct));
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        await FailAsync(job, $"alarm override activation failed: {ex.Message}", ct);
        return;
      }

      if (activation.Activated)
        logger.LogInformation(
          "Alarm recording activated for camera '{CameraId}' stream='{StreamName}' until={Until}",
          job.CameraId, streamName, job.Until);

      // The activation answer only says whether the lease transitioned; it cannot prove the
      // executor received the recording mode (a retry sees an unchanged deadline). Always
      // re-read the current decision and deliver it to the owning media server.
      CameraDevice? device;
      try
      {
        device = await CameraDevices.GetAsync(cfgClient, job.CameraId, ct);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        await FailAsync(job, $"reading camera decision failed: {ex.Message}", ct);
        return;
      }

      if (device is null || string.IsNullOrWhiteSpace(device.Setup.ServerId))
      {
        logger.LogWarning(
          "Alarm recording job: camera '{CameraId}' is gone; not enabling recording", job.CameraId);
        await jobs.CompleteAsync(job.EventUuid, job.Revision, "camera_missing", ct);
        return;
      }

      var setup = device.Setup;
      var targets = streamName is not null
        ? setup.Streams.Where(s => string.Equals(s.StreamName, streamName, StringComparison.Ordinal)).ToList()
        : setup.Streams.ToList();
      if (targets.Count == 0)
      {
        logger.LogWarning(
          "Alarm recording job: stream '{StreamName}' does not exist on camera '{CameraId}'",
          streamName, job.CameraId);
        await jobs.CompleteAsync(job.EventUuid, job.Revision, "stream_missing", ct);
        return;
      }

      var requiredGeneration = consumerTracker?.ConfirmedGeneration ?? 0;
      foreach (var stream in targets)
      {
        var state = BuildState(setup, stream, requiredGeneration);
        try
        {
          var response = await _mediaClientFactory(setup.ServerId).SetCameraStateAsync(
            state, MediaOptions(ct));
          if (!response.Success)
          {
            await FailAsync(
              job,
              $"SetCameraState failed for '{job.CameraId}/{stream.StreamName}' on server " +
              $"'{setup.ServerId}': {response.Message}",
              ct);
            return;
          }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          await FailAsync(
            job,
            $"SetCameraState failed for '{job.CameraId}/{stream.StreamName}' on server " +
            $"'{setup.ServerId}': {ex.Message}",
            ct);
          return;
        }
      }

      await jobs.CompleteAsync(job.EventUuid, job.Revision, "applied", ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "AlarmRecordingService job processing '{CameraId}'", job.CameraId);
      await FailAsync(job, ex.Message, CancellationToken.None);
    }
  }

  /// <summary>
  /// Computes the stream's current recording decision from the configuration VmsCfg just
  /// returned: recordable=false off, open window continuous, override profile, base profile.
  /// </summary>
  internal static CameraState BuildState(
    Vms.Cfg.CameraSetup setup, Vms.Cfg.CameraStream stream, ulong requiredGeneration)
  {
    var recordable = !stream.HasRecordable || stream.Recordable;
    var overrideMode = stream.OverrideProfile is not null
      ? RecordingModeProto.FromProto(stream.OverrideProfile.Mode)
      : (RecordingModeKind?)null;
    var baseMode = stream.RecordingProfile is not null
      ? RecordingModeProto.FromProto(stream.RecordingProfile.Mode)
      : (RecordingModeKind?)null;
    var mode = RecordingRules.Effective(setup.ScheduleActive, recordable, overrideMode, baseMode);
    var profile = stream.OverrideProfile is not null ? stream.OverrideProfile : stream.RecordingProfile;

    // WebRtc deliberately left unset: alarm overrides only change the recording policy, and
    // setting it would stop a MediaMTX push started on demand (live view, analytics).
    var state = new CameraState
    {
      CameraId = setup.CameraId,
      StreamName = stream.StreamName,
      RecordingMode = mode switch
      {
        RecordingModeKind.Continuous => RecordingMode.RecordingContinuous,
        RecordingModeKind.Prealarm => RecordingMode.RecordingPrealarm,
        _ => RecordingMode.RecordingOff,
      },
      AssignmentRevision = setup.AssignmentRevision,
      RequiredGeneration = requiredGeneration,
    };
    if (mode == RecordingModeKind.Prealarm)
      state.SegmentSeconds = profile is { SegmentSeconds: > 0 } ? profile.SegmentSeconds : 5;
    return state;
  }

  private async Task FailAsync(AlarmRecordingJob job, string error, CancellationToken ct)
  {
    logger.LogWarning(
      "Alarm recording job '{EventUuid}' r{Revision} for '{CameraId}' failed; will retry: {Error}",
      job.EventUuid, job.Revision, job.CameraId, error);
    try
    {
      await jobs!.FailAsync(job.EventUuid, job.Revision, error, ct);
    }
    catch (Exception ex)
    {
      logger.LogDebug(ex, "Recording alarm job failure failed");
    }
  }
}

/// <summary>
/// Retries pending alarm-recording jobs from ta_fs. Runs one pass at startup before waiting for
/// its interval, so a restart after a crash between commit and executor call catches up at once.
/// </summary>
public sealed class AlarmRecordingRetryService(
  AlarmRecordingJobStore jobs,
  AlarmRecordingService handler,
  ILogger<AlarmRecordingRetryService> logger) : BackgroundService
{
  private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
  private const int BatchSize = 100;

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await PassAsync(stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Alarm recording retry pass failed; retrying");
      }
      try
      {
        await Task.Delay(Interval, stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        return;
      }
    }
  }

  internal async Task PassAsync(CancellationToken ct)
  {
    var pending = await jobs.ListPendingAsync(BatchSize, ct);
    foreach (var job in pending)
      await handler.ProcessJobAsync(job, ct);
  }
}
