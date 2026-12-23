using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace VmsAnalyticsSingleton.Tests;

[Collection("analytics-postgres")]
public sealed class ObjectSessionPostgresTests
{
  private const string ObjectA = "obj-a";
  private const string ObjectB = "obj-b";
  private static readonly TimeSpan DefaultGap = TimeSpan.FromMinutes(5);

  private static ObjectSessionPolicy Policy(TimeSpan? gap = null) =>
    new(gap ?? DefaultGap);

  private static PostgresObjectSessionStore Store(
    AnalyticsPostgres.Fixture fixture, ObjectSessionPolicy policy) =>
    new(fixture.Factory, policy);

  private static ObjectSessionService Service(
    AnalyticsPostgres.Fixture fixture, ObjectSessionPolicy policy) =>
    new(
      Store(fixture, policy), policy,
      NullLogger<ObjectSessionService>.Instance,
      () => DateTime.UtcNow);

  private static async Task<DbObjectSession?> SessionRowAsync(
    AnalyticsPostgres.Fixture fixture, string objectId)
  {
    await using var db = await fixture.Factory.CreateDbContextAsync();
    return await db.ObjectSessions.AsNoTracking()
      .SingleOrDefaultAsync(s => s.ObjectId == objectId);
  }

  private static async Task SeedDetectionAsync(
    AnalyticsPostgres.Fixture fixture, string objectId, string eventId, DateTime detectedAt)
  {
    await using var db = await fixture.Factory.CreateDbContextAsync();
    db.Detections.Add(new DbDetection
    {
      Uid = Guid.NewGuid(),
      CameraId = TestDetection.CameraA,
      TrackId = 1,
      Kind = TestDetection.PersonKind,
      Confidence = 0.9f,
      DetectedAt = detectedAt,
      EventId = eventId,
      ObjectId = objectId,
    });
    await db.SaveChangesAsync();
  }

  [PostgresFact]
  public async Task SequentialSelectionsReuseWithinGapAndStartNewAfterGap()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var policy = Policy(TimeSpan.FromSeconds(30));
    var store = Store(fixture, policy);
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);

    var first = await store.SelectEventIdAsync(ObjectA, at);
    var second = await store.SelectEventIdAsync(ObjectA, at.AddSeconds(20));
    var third = await store.SelectEventIdAsync(ObjectA, at.AddSeconds(51));

    Assert.Equal(first.EventId, second.EventId);
    Assert.NotEqual(first.EventId, third.EventId);
    var row = await SessionRowAsync(fixture, ObjectA);
    Assert.NotNull(row);
    Assert.Equal(third.EventId, row!.EventId);
    Assert.Equal(at.AddSeconds(51), row.StartedAt);
    Assert.Equal(at.AddSeconds(51), row.LastSeen);
  }

  [PostgresFact]
  public async Task ContinuousSessionRollsOverAfterMaxDuration()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var policy = Policy();
    var store = Store(fixture, policy);
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);

    var first = await store.SelectEventIdAsync(ObjectA, at);
    var inside = await store.SelectEventIdAsync(ObjectA, at.AddMinutes(2).AddSeconds(59));
    var past = await store.SelectEventIdAsync(ObjectA, at.AddMinutes(3));

    Assert.Equal(first.EventId, inside.EventId);
    Assert.NotEqual(first.EventId, past.EventId);
  }

  [PostgresFact]
  public async Task RestartContinuesTheGroupFromObjectSessions()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var policy = Policy();
    var firstInstance = Service(fixture, policy);
    var secondInstance = Service(fixture, policy);
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);

    var first = await firstInstance.SelectEventIdAsync(ObjectA, at);
    var second = await secondInstance.SelectEventIdAsync(ObjectA, at.AddSeconds(10));

    Assert.Equal(first, second);
    var row = await SessionRowAsync(fixture, ObjectA);
    Assert.Equal(first, row!.EventId);
    Assert.Equal(at.AddSeconds(10), row.LastSeen);
  }

  [PostgresFact]
  public async Task ConcurrentInstancesSelectingOneNewObjectShareOneGroup()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var policy = Policy();
    var first = Service(fixture, policy);
    var second = Service(fixture, policy);
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);

    var results = await Task.WhenAll(
      first.SelectEventIdAsync(ObjectA, at),
      second.SelectEventIdAsync(ObjectA, at));

    Assert.Equal(results[0], results[1]);
    await using var db = await fixture.Factory.CreateDbContextAsync();
    Assert.Equal(1, await db.ObjectSessions.CountAsync(s => s.ObjectId == ObjectA));

    var other = await Task.WhenAll(
      first.SelectEventIdAsync("obj-x", at),
      second.SelectEventIdAsync("obj-y", at));
    Assert.NotEqual(other[0], other[1]);
    Assert.Equal(2, await db.ObjectSessions.CountAsync(s => s.ObjectId == "obj-x" || s.ObjectId == "obj-y"));
  }

  [PostgresFact]
  public async Task LateAndAnomalousEventsGetOneOffIdsWithoutChangingTheSession()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var policy = Policy();
    var store = Store(fixture, policy);
    var now = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);
    var started = now.AddMinutes(-2);

    var first = await store.SelectEventIdAsync(ObjectA, started);
    var inOrder = await store.SelectEventIdAsync(ObjectA, started.AddSeconds(60));
    Assert.Equal(first.EventId, inOrder.EventId);

    var outOfOrder = await store.SelectEventIdAsync(ObjectA, started.AddSeconds(10));
    Assert.Equal(first.EventId, outOfOrder.EventId);
    var rowAfterOutOfOrder = await SessionRowAsync(fixture, ObjectA);
    Assert.Equal(started.AddSeconds(60), rowAfterOutOfOrder!.LastSeen);

    var olderThanStartMinusGap = await store.SelectEventIdAsync(
      ObjectA, started - policy.Gap - TimeSpan.FromSeconds(1));
    Assert.NotEqual(first.EventId, olderThanStartMinusGap.EventId);
    Assert.Null(olderThanStartMinusGap.Session);

    var stale = await store.SelectEventIdAsync(
      ObjectA, now - policy.StaleWindow - TimeSpan.FromMinutes(1));
    Assert.NotEqual(first.EventId, stale.EventId);
    Assert.NotEqual(olderThanStartMinusGap.EventId, stale.EventId);
    Assert.Null(stale.Session);

    var future = await store.SelectEventIdAsync(
      ObjectA, now + ObjectSessionPolicy.ReorderingSlack + TimeSpan.FromMinutes(1));
    Assert.NotEqual(first.EventId, future.EventId);
    Assert.Null(future.Session);

    var row = await SessionRowAsync(fixture, ObjectA);
    Assert.Equal(first.EventId, row!.EventId);
    Assert.Equal(started, row.StartedAt);
    Assert.Equal(started.AddSeconds(60), row.LastSeen);
  }

  [PostgresFact]
  public async Task AfterMergeNewDetectionsUseCanonicalSessionAndFindAllComponentGroups()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var policy = Policy();
    var identity = new PostgresObjectIdentityStore(fixture.Factory);
    var service = Service(fixture, policy);
    var now = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);
    var at = now.AddMinutes(-1);

    var eventA = await service.SelectEventIdAsync(ObjectA, at);
    var eventB = await service.SelectEventIdAsync(ObjectB, at);
    Assert.NotEqual(eventA, eventB);
    await SeedDetectionAsync(fixture, ObjectA, eventA, at);
    await SeedDetectionAsync(fixture, ObjectB, eventB, at);

    var merged = await identity.MergeAsync(ObjectB, ObjectA);
    Assert.Equal(ObjectA, merged);
    Assert.Equal(ObjectA, await identity.ResolveCanonicalAsync(ObjectB));

    var canonical = await identity.ResolveCanonicalAsync(ObjectB);
    var continued = await service.SelectEventIdAsync(canonical, at.AddSeconds(30));
    Assert.Equal(eventA, continued);

    var rowA = await SessionRowAsync(fixture, ObjectA);
    var rowB = await SessionRowAsync(fixture, ObjectB);
    Assert.Equal(at.AddSeconds(30), rowA!.LastSeen);
    Assert.Equal(at, rowB!.LastSeen);
    Assert.Equal(eventB, rowB.EventId);

    var eventC = await service.SelectEventIdAsync(canonical, at.AddMinutes(5));
    Assert.NotEqual(eventA, eventC);
    await SeedDetectionAsync(fixture, canonical, eventC, at.AddMinutes(5));

    var expected = new[] { eventA, eventB, eventC }
      .OrderBy(x => x, StringComparer.Ordinal).ToList();
    var byCanonical = (await identity.ListEventIdsAsync(canonical))
      .OrderBy(x => x, StringComparer.Ordinal).ToList();
    var byAlias = (await identity.ListEventIdsAsync(ObjectB))
      .OrderBy(x => x, StringComparer.Ordinal).ToList();
    Assert.Equal(expected, byCanonical);
    Assert.Equal(expected, byAlias);

    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var seeded = await db.Detections.AsNoTracking()
        .Where(d => d.ObjectId == ObjectA || d.ObjectId == ObjectB)
        .ToListAsync();
      Assert.Contains(seeded, d => d.ObjectId == ObjectB && d.EventId == eventB);
      Assert.Contains(seeded, d => d.ObjectId == ObjectA && d.EventId == eventA);
    }

    await identity.UnmergeAsync(ObjectB, ObjectA);
    var afterUnmergeA = await identity.ListEventIdsAsync(ObjectA);
    var afterUnmergeB = await identity.ListEventIdsAsync(ObjectB);
    Assert.DoesNotContain(eventB, afterUnmergeA);
    Assert.Contains(eventA, afterUnmergeA);
    Assert.Contains(eventC, afterUnmergeA);
    Assert.Equal(new[] { eventB }, afterUnmergeB);
  }
}
