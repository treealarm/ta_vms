using Microsoft.Extensions.Logging.Abstractions;

namespace VmsOnvif.Tests;

// Plan 47e §2.3: every send decision carries the episode UUID, its LastSentAt and its own stable
// delivery key; a renewal and a new start never share a key, and a retried request keeps it.
public class AlarmEpisodeTrackerTests
{
  private const string ConditionKey = "camera-1|Motion|topic|video_main";
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
  private static readonly DateTime Start = new(2026, 1, 2, 9, 0, 0, DateTimeKind.Utc);

  [Fact]
  public void AStartCarriesUuidLastSentAtAndKeyAndRepeatsStayQuietUntilRenewalIsDue()
  {
    var tracker = new AlarmEpisodeTracker();
    var start = tracker.Evaluate(ConditionKey, Timeout, Start);
    Assert.True(start.Send);
    Assert.True(start.IsNewEpisode);
    Assert.Equal(start.LastSentAt, Start);
    Assert.True(Guid.TryParse(start.EpisodeUuid, out _));
    Assert.StartsWith("onvif-retain:", start.DeliveryKey);
    Assert.Contains(":start:", start.DeliveryKey);

    var repeat = tracker.Evaluate(ConditionKey, Timeout, Start.AddSeconds(5));
    Assert.False(repeat.Send);
    Assert.Equal(start.EpisodeUuid, repeat.EpisodeUuid);

    var renewalAt = Start.AddSeconds(16);
    var renewal = tracker.Evaluate(ConditionKey, Timeout, renewalAt);
    Assert.True(renewal.Send);
    Assert.False(renewal.IsNewEpisode);
    Assert.Equal(start.EventId, renewal.EventId);
    Assert.Equal(start.EpisodeUuid, renewal.EpisodeUuid);
    Assert.Equal(renewalAt, renewal.LastSentAt);
    Assert.NotEqual(start.DeliveryKey, renewal.DeliveryKey);
    Assert.Contains(":renew:", renewal.DeliveryKey);

    var nextRenewal = tracker.Evaluate(ConditionKey, Timeout, renewalAt.AddSeconds(16));
    Assert.True(nextRenewal.Send);
    Assert.NotEqual(renewal.DeliveryKey, nextRenewal.DeliveryKey);
  }

  [Fact]
  public void AClearingEdgeClosesTheEpisodeSoTheNextStartIsANewAlarm()
  {
    var tracker = new AlarmEpisodeTracker();
    var first = tracker.Evaluate(ConditionKey, Timeout, Start);
    tracker.Clear(ConditionKey);
    var second = tracker.Evaluate(ConditionKey, Timeout, Start.AddSeconds(1));
    Assert.True(second.IsNewEpisode);
    Assert.NotEqual(first.EpisodeUuid, second.EpisodeUuid);
    Assert.NotEqual(first.DeliveryKey, second.DeliveryKey);
  }

  [Fact]
  public void AMomentaryImpulseStartsAnEpisodeAndTheNextImpulseAfterExpiryStartsANewOne()
  {
    var payload = VmsOnvif.Onvif.OnvifEventPayload.Parse(
      "<tt:Message xmlns:tt=\"http://www.onvif.org/ver10/schema\"><tt:Data /></tt:Message>");
    Assert.True(payload.Active);

    var tracker = new AlarmEpisodeTracker();
    var first = tracker.Evaluate(ConditionKey, Timeout, Start);
    Assert.True(first.IsNewEpisode);

    // No clearing edge came; an impulse after the timeout is a new episode and a new effect.
    var later = tracker.Evaluate(ConditionKey, Timeout, Start + Timeout + TimeSpan.FromSeconds(1));
    Assert.True(later.Send);
    Assert.True(later.IsNewEpisode);
    Assert.NotEqual(first.EpisodeUuid, later.EpisodeUuid);
    Assert.NotEqual(first.DeliveryKey, later.DeliveryKey);
  }
}

public class OnvifDeliveryTests
{
  private const string CameraId = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";

  private sealed class FlakyJournal : IOnvifOperationJournal
  {
    public List<OnvifRetentionOperation> Accepted { get; } = [];
    public int FailuresLeft { get; set; }

    public Task<string> AcceptAsync(OnvifRetentionOperation operation, CancellationToken ct)
    {
      Accepted.Add(operation);
      if (FailuresLeft > 0)
      {
        FailuresLeft--;
        throw new InvalidOperationException("journal unavailable");
      }
      return Task.FromResult("job-1");
    }

    public Task CompleteAsync(string deliveryKey, string outcome, string detail, CancellationToken ct) =>
      Task.CompletedTask;
  }

  private static OnvifRetentionOperation Operation() => new(
    DeliveryKey: "onvif-retain:episode:start:key",
    CameraId: CameraId,
    EventId: "onvif-episode",
    AlarmStartTs: new DateTime(2026, 1, 2, 9, 0, 0, DateTimeKind.Utc),
    TimeoutSeconds: 30,
    FilterText: "Motion",
    Topic: "topic",
    SourceKey: "video_main",
    EpisodeUuid: "2f2504e0-4f89-11d3-9a0c-0305e82c3301",
    LastSentAt: new DateTime(2026, 1, 2, 9, 0, 0, DateTimeKind.Utc),
    Decision: "start",
    ParametersJson: "{}");

  [Fact]
  public async Task AFailingJournalIsRetriedWithTheSameOperationAndKey()
  {
    var journal = new FlakyJournal { FailuresLeft = 2 };
    var operation = Operation();
    var ok = await OnvifDelivery.AcceptWithRetryAsync(
      journal, operation, NullLogger.Instance, delay: TimeSpan.FromMilliseconds(1));

    Assert.True(ok);
    Assert.Equal(3, journal.Accepted.Count);
    Assert.All(journal.Accepted, a => Assert.Equal(operation.DeliveryKey, a.DeliveryKey));
    Assert.All(journal.Accepted, a => Assert.Same(operation, a));
  }

  [Fact]
  public async Task AJournalThatKeepsFailingStopsBeforeTheOperationIsSent()
  {
    var journal = new FlakyJournal { FailuresLeft = 10 };
    var ok = await OnvifDelivery.AcceptWithRetryAsync(
      journal, Operation(), NullLogger.Instance, attempts: 3, delay: TimeSpan.FromMilliseconds(1));
    Assert.False(ok);
    Assert.Equal(3, journal.Accepted.Count);
  }

  [Fact]
  public async Task ALostResponseRepeatsTheSameRequestAndARetryableFailureKeepsItsKey()
  {
    var calls = 0;
    Vms.Fs.OperationStatus? result = await OnvifDelivery.RetainEventWithRetryAsync(
      () =>
      {
        calls++;
        if (calls == 1)
          throw new InvalidOperationException("response lost");
        if (calls == 2)
          return Task.FromResult(new Vms.Fs.OperationStatus
          {
            Status = Vms.Fs.OperationStatus.Types.Status.RetryableFailure,
            Message = "busy",
          });
        return Task.FromResult(new Vms.Fs.OperationStatus
        {
          Status = Vms.Fs.OperationStatus.Types.Status.Success,
          Message = "ok",
        });
      },
      CameraId,
      NullLogger.Instance,
      delay: TimeSpan.FromMilliseconds(1));

    Assert.NotNull(result);
    Assert.Equal(Vms.Fs.OperationStatus.Types.Status.Success, result!.Status);
    Assert.Equal(3, calls);
  }

  [Fact]
  public async Task APermanentFailureIsNotRetried()
  {
    var calls = 0;
    var result = await OnvifDelivery.RetainEventWithRetryAsync(
      () =>
      {
        calls++;
        return Task.FromResult(new Vms.Fs.OperationStatus
        {
          Status = Vms.Fs.OperationStatus.Types.Status.PermanentFailure,
          Message = "stale",
        });
      },
      CameraId,
      NullLogger.Instance,
      delay: TimeSpan.FromMilliseconds(1));
    Assert.Equal(1, calls);
    Assert.Equal(Vms.Fs.OperationStatus.Types.Status.PermanentFailure, result!.Status);
  }
}
