namespace VmsAnalyticsSingleton.Tests;

public sealed class ObjectSessionPolicyTests
{
  private const int GapSeconds = 300;
  private static readonly TimeSpan Gap = TimeSpan.FromSeconds(GapSeconds);
  private static readonly DateTime Now = TestDetection.Start;
  private readonly ObjectSessionPolicy _policy = new(Gap);

  private static ObjectSessionRow Session(string eventId, DateTime started, DateTime lastSeen) =>
    new(eventId, started, lastSeen);

  [Fact]
  public void ReusesWithinGapAndKeepsTheStart()
  {
    var existing = Session("evt-1", Now.AddSeconds(-60), Now.AddSeconds(-30));
    var decision = _policy.Decide(existing, Now, Now);

    Assert.Equal("evt-1", decision.EventId);
    Assert.NotNull(decision.Session);
    Assert.Equal(Now.AddSeconds(-60), decision.Session!.StartedAt);
    Assert.Equal(Now, decision.Session.LastSeen);
  }

  [Fact]
  public void ExactlyAtGapStartsANewGroup()
  {
    var existing = Session("evt-1", Now, Now);
    var decision = _policy.Decide(existing, Now + Gap, Now + Gap);

    Assert.NotEqual("evt-1", decision.EventId);
    Assert.NotNull(decision.Session);
    Assert.Equal(Now + Gap, decision.Session!.StartedAt);
    Assert.Equal(Now + Gap, decision.Session.LastSeen);
  }

  [Fact]
  public void ExactlyAtMaxDurationStartsANewGroup()
  {
    var existing = Session("evt-1", Now, Now + ObjectSessionPolicy.MaxEventDuration - TimeSpan.FromSeconds(1));
    var at = Now + ObjectSessionPolicy.MaxEventDuration;
    var decision = _policy.Decide(existing, at, at);

    Assert.NotEqual("evt-1", decision.EventId);
    Assert.Equal(at, decision.Session!.StartedAt);
  }

  [Fact]
  public void ContinuousPresenceRollsOverAfterMaxDuration()
  {
    var existing = Session("evt-1", Now, Now + ObjectSessionPolicy.MaxEventDuration - TimeSpan.FromSeconds(10));
    var at = Now + ObjectSessionPolicy.MaxEventDuration + TimeSpan.FromSeconds(1);
    var decision = _policy.Decide(existing, at, at);

    Assert.NotEqual("evt-1", decision.EventId);
    Assert.Equal(at, decision.Session!.StartedAt);
  }

  [Fact]
  public void OutOfOrderEventInsideWindowReusesAndDoesNotRollBackLastSeen()
  {
    var started = Now.AddMinutes(-2);
    var lastSeen = Now.AddMinutes(-1);
    var existing = Session("evt-1", started, lastSeen);
    var lateButInside = Now.AddSeconds(-90);

    var decision = _policy.Decide(existing, lateButInside, Now);

    Assert.Equal("evt-1", decision.EventId);
    Assert.Equal(started, decision.Session!.StartedAt);
    Assert.Equal(lastSeen, decision.Session.LastSeen);
  }

  [Fact]
  public void EventExactlyAtStartedMinusGapStillReuses()
  {
    var started = Now.AddMinutes(-2);
    var existing = Session("evt-1", started, Now);
    var boundary = started - Gap;

    var decision = _policy.Decide(existing, boundary, Now);

    Assert.Equal("evt-1", decision.EventId);
    Assert.Equal(started, decision.Session!.StartedAt);
    Assert.Equal(Now, decision.Session.LastSeen);
  }

  [Fact]
  public void EventOlderThanStartedMinusGapIsOneOffAndLeavesTheSessionAlone()
  {
    var started = Now.AddMinutes(-2);
    var existing = Session("evt-1", started, Now);
    var tooLate = started - Gap - TimeSpan.FromSeconds(1);

    var decision = _policy.Decide(existing, tooLate, Now);

    Assert.NotEqual("evt-1", decision.EventId);
    Assert.Null(decision.Session);
    Assert.StartsWith("evt-", decision.EventId);
    Assert.True(Guid.TryParse(decision.EventId["evt-".Length..], out _));
  }

  [Fact]
  public void EventAtStaleWindowBoundaryIsStillGrouped()
  {
    var at = Now - _policy.StaleWindow;
    var decision = _policy.Decide(null, at, Now);

    Assert.NotNull(decision.Session);
    Assert.Equal(at, decision.Session!.StartedAt);
  }

  [Fact]
  public void EventOlderThanStaleWindowIsOneOff()
  {
    var at = Now - _policy.StaleWindow - TimeSpan.FromTicks(10);
    var existing = Session("evt-1", Now.AddMinutes(-1), Now.AddMinutes(-1));

    var decision = _policy.Decide(existing, at, Now);

    Assert.NotEqual("evt-1", decision.EventId);
    Assert.Null(decision.Session);
  }

  [Fact]
  public void EventAtReorderingSlackBoundaryIsStillGrouped()
  {
    var at = Now + ObjectSessionPolicy.ReorderingSlack;
    var decision = _policy.Decide(null, at, Now);

    Assert.NotNull(decision.Session);
    Assert.Equal(at, decision.Session!.StartedAt);
  }

  [Fact]
  public void EventBeyondReorderingSlackIsOneOff()
  {
    var at = Now + ObjectSessionPolicy.ReorderingSlack + TimeSpan.FromTicks(10);
    var existing = Session("evt-1", Now, Now);

    var decision = _policy.Decide(existing, at, Now);

    Assert.NotEqual("evt-1", decision.EventId);
    Assert.Null(decision.Session);
  }

  [Fact]
  public void NewGroupUsesTheEventIdFormat()
  {
    var decision = _policy.Decide(null, Now, Now);

    Assert.StartsWith("evt-", decision.EventId);
    Assert.True(Guid.TryParse(decision.EventId["evt-".Length..], out _));
  }
}
