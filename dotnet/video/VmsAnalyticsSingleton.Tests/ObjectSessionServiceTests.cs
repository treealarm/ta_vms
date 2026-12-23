namespace VmsAnalyticsSingleton.Tests;

public sealed class ObjectSessionServiceTests
{
  private static readonly TimeSpan Gap = TimeSpan.FromSeconds(5);
  private readonly ObjectSessionPolicy _policy = new(Gap);

  private static ObjectSessionService Service(
    IObjectSessionStore store, ObjectSessionPolicy policy, Func<DateTime> clock,
    RecordingLogger<ObjectSessionService>? logger = null) =>
    new(store, policy, logger ?? new RecordingLogger<ObjectSessionService>(), clock);

  [Fact]
  public async Task StoreFailureFallsBackToLocalGroupingAndLogsWarning()
  {
    var store = new FakeObjectSessionStore
    {
      ThrowOnSelect = new InvalidOperationException("database down"),
    };
    var logger = new RecordingLogger<ObjectSessionService>();
    var clock = TestDetection.Start;
    var service = Service(store, _policy, () => clock, logger);

    var first = await service.SelectEventIdAsync("obj-a", clock);
    var second = await service.SelectEventIdAsync("obj-a", clock.AddSeconds(1));

    Assert.Equal(first, second);
    Assert.Equal(2, store.Calls);
    Assert.Contains(logger.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
  }

  [Fact]
  public async Task StoreRecoveryUsesDatabaseDecisionAndUpdatesCache()
  {
    var store = new FakeObjectSessionStore
    {
      ThrowOnSelect = new InvalidOperationException("database down"),
    };
    var clock = TestDetection.Start;
    var service = Service(store, _policy, () => clock);

    var fallback = await service.SelectEventIdAsync("obj-a", clock);
    store.ThrowOnSelect = null;
    store.Decision = new SessionDecision(
      "evt-db", new ObjectSessionRow("evt-db", clock, clock));
    var fromDb = await service.SelectEventIdAsync("obj-a", clock.AddSeconds(1));

    Assert.Equal("evt-db", fromDb);
    Assert.NotEqual(fallback, fromDb);

    // Once the store is authoritative, it stays authoritative for the next call; the cache is
    // not a fast path.
    var callsBefore = store.Calls;
    store.Decision = new SessionDecision(
      "evt-db", new ObjectSessionRow("evt-db", clock, clock.AddSeconds(2)));
    var again = await service.SelectEventIdAsync("obj-a", clock.AddSeconds(2));
    Assert.Equal("evt-db", again);
    Assert.Equal(callsBefore + 1, store.Calls);
  }

  [Fact]
  public async Task CallerCancellationPropagatesInsteadOfFallingBack()
  {
    using var cts = new CancellationTokenSource();
    cts.Cancel();
    var store = new FakeObjectSessionStore
    {
      ThrowOnSelect = new OperationCanceledException(),
    };
    var service = Service(store, _policy, () => TestDetection.Start);

    await Assert.ThrowsAnyAsync<OperationCanceledException>(
      () => service.SelectEventIdAsync("obj-a", TestDetection.Start, cts.Token));
  }

  [Fact]
  public async Task StoreTimeoutFallsBackToLocalGrouping()
  {
    // Cancellation raised by the store itself while the caller did not cancel is what the
    // service's store-timeout wrapper converts into a timeout; the decision falls back locally.
    var store = new FakeObjectSessionStore
    {
      ThrowOnSelect = new OperationCanceledException(),
    };
    var logger = new RecordingLogger<ObjectSessionService>();
    var clock = TestDetection.Start;
    var service = Service(store, _policy, () => clock, logger);

    var first = await service.SelectEventIdAsync("obj-a", clock);
    var second = await service.SelectEventIdAsync("obj-a", clock.AddSeconds(1));

    Assert.Equal(first, second);
    Assert.Contains(logger.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
  }
}
