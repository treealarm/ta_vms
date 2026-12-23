using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace VmsAnalytics.Tests;

[Collection("analytics-postgres")]
public sealed class TwoDatabasesPostgresTests
{
  private const long TrackId = 7;
  private const uint TimeoutSeconds = 30;
  private const long SessionLockSeed = 7743512886;
  private static readonly ObjectSessionPolicy Policy = new(TimeSpan.FromMinutes(5));

  private static PostgresObjectSessionStore SessionStore(
    AnalyticsPostgres.Fixture fixture) =>
    new(fixture.Factory, Policy);

  private static DetectionSaveService SaveService(
    AnalyticsPostgres.Fixture fixture,
    FakeObjectIdentityResolver resolver,
    IRetainEventSender sender)
  {
    var writer = new DetectionEmbeddingWriter(fixture.Factory, new EmbeddingSpaceRegistry());
    var store = new PostgresDetectionDeliveryStore(fixture.DataSource, fixture.Factory, writer);
    var sessions = new ObjectSessionService(
      SessionStore(fixture), Policy, NullLogger<ObjectSessionService>.Instance,
      () => DateTime.UtcNow);
    return new DetectionSaveService(
      store, resolver, sessions,
      new FakeCropWriter { PlanResult = null }, sender,
      new AnalyticsNode(TestDetection.ServerId),
      NullLogger<DetectionSaveService>.Instance);
  }

  private static Task<DetectionSaveResult> SaveAsync(
    DetectionSaveService service, Analytics.DetectionEvent evt) =>
    service.SaveAsync(
      evt, TestDetection.Effective(evt), TestDetection.CameraA, TestDetection.PersonKind,
      evt.DetectedAt.ToDateTime(), retain: true, storeEmbeddings: true, TimeoutSeconds, default);

  private static async Task SeedDetectionAsync(
    AnalyticsPostgres.Fixture fixture, string objectId, string eventId, DateTime at)
  {
    await using var db = await fixture.Factory.CreateDbContextAsync();
    db.Detections.Add(new DbDetection
    {
      Uid = Guid.NewGuid(),
      CameraId = TestDetection.CameraA,
      TrackId = 1,
      Kind = TestDetection.PersonKind,
      Confidence = 0.9f,
      DetectedAt = at,
      EventId = eventId,
      ObjectId = objectId,
    });
    await db.SaveChangesAsync();
  }

  [PostgresFact]
  public async Task BothDatabasesMigrateAloneAndTheirLocksDoNotBlockEachOther()
  {
    await using var two = await AnalyticsPostgres.OpenTwoDatabasesAsync();
    if (two is null) return;
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);

    var firstStore = SessionStore(two.First);
    var secondStore = SessionStore(two.Second);
    var firstEvent = await firstStore.SelectEventIdAsync("obj-shared", at);
    var secondEvent = await secondStore.SelectEventIdAsync("obj-shared", at);
    Assert.NotEqual(firstEvent.EventId, secondEvent.EventId);

    await using (var db = await two.First.Factory.CreateDbContextAsync())
      Assert.Equal(1, await db.ObjectSessions.CountAsync());
    await using (var db = await two.Second.Factory.CreateDbContextAsync())
      Assert.Equal(1, await db.ObjectSessions.CountAsync());

    var key = DetectionDeliveryKey.Create(
      TestDetection.CameraA, TrackId, TestDetection.PersonKind, at);
    var firstDelivery = new PostgresDetectionDeliveryStore(
      two.First.DataSource, two.First.Factory,
      new DetectionEmbeddingWriter(two.First.Factory, new EmbeddingSpaceRegistry()));
    var secondDelivery = new PostgresDetectionDeliveryStore(
      two.Second.DataSource, two.Second.Factory,
      new DetectionEmbeddingWriter(two.Second.Factory, new EmbeddingSpaceRegistry()));

    await using (var leaseInFirst = await firstDelivery.AcquireAsync(key, default))
    {
      using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
      await using var leaseInSecond = await secondDelivery.AcquireAsync(key, timeout.Token);
      Assert.NotNull(leaseInSecond);
    }

    // A transaction-scoped session lock in one database does not block selection in the other.
    await using (var connection = await two.First.DataSource.OpenConnectionAsync())
    await using (var tx = await connection.BeginTransactionAsync())
    {
      await using (var lockCmd = new NpgsqlCommand(
        "SELECT pg_advisory_xact_lock(hashtextextended($1, $2))", connection, tx))
      {
        lockCmd.Parameters.AddWithValue("obj-locked");
        lockCmd.Parameters.AddWithValue(SessionLockSeed);
        await lockCmd.ExecuteNonQueryAsync();
      }

      using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
      var chosen = await secondStore.SelectEventIdAsync("obj-locked", at, timeout.Token);
      Assert.StartsWith("evt-", chosen.EventId);
      await tx.RollbackAsync();
    }
  }

  [PostgresFact]
  public async Task SameDeliveryInTwoDatabasesIsIndependentAndDeduplicatedPerDatabase()
  {
    await using var two = await AnalyticsPostgres.OpenTwoDatabasesAsync();
    if (two is null) return;
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);
    var evt = TestDetection.Event(
      cameraId: TestDetection.CameraA, trackId: TrackId, detectedAt: at);

    var resolver1 = new FakeObjectIdentityResolver { ObjectId = "obj-local" };
    var resolver2 = new FakeObjectIdentityResolver { ObjectId = "obj-local" };
    var retain1 = new FakeRetainSender();
    var retain2 = new FakeRetainSender();
    var service1 = SaveService(two.First, resolver1, retain1);
    var service2 = SaveService(two.Second, resolver2, retain2);

    var results = await Task.WhenAll(
      SaveAsync(service1, evt), SaveAsync(service2, evt));

    Assert.Equal(DetectionSaveStatus.Saved, results[0].Status);
    Assert.Equal(DetectionSaveStatus.Saved, results[1].Status);
    Assert.NotEqual(results[0].DetectionUid, results[1].DetectionUid);
    Assert.NotEqual(results[0].EventId, results[1].EventId);

    var duplicate1 = await SaveAsync(service1, evt);
    var duplicate2 = await SaveAsync(service2, evt);
    Assert.Equal(DetectionSaveStatus.AlreadySaved, duplicate1.Status);
    Assert.Equal(DetectionSaveStatus.AlreadySaved, duplicate2.Status);
    Assert.Equal(results[0].DetectionUid, duplicate1.DetectionUid);
    Assert.Equal(results[1].DetectionUid, duplicate2.DetectionUid);

    foreach (var fixture in new[] { two.First, two.Second })
    {
      await using var db = await fixture.Factory.CreateDbContextAsync();
      Assert.Equal(1, await db.Detections.CountAsync());
      Assert.Equal(1, await db.DetectionDeliveries.CountAsync());
      Assert.Equal(1, await db.DetectionEmbeddings.CountAsync());
    }
    Assert.Single(retain1.Calls);
    Assert.Single(retain2.Calls);
  }

  [PostgresFact]
  public async Task MergesConvergeAndHistoricalGroupsStayLocalPerDatabase()
  {
    await using var two = await AnalyticsPostgres.OpenTwoDatabasesAsync();
    if (two is null) return;
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);
    var identity1 = new PostgresObjectIdentityStore(two.First.Factory);
    var identity2 = new PostgresObjectIdentityStore(two.Second.Factory);
    var sessions1 = SessionStore(two.First);
    var sessions2 = SessionStore(two.Second);

    var before1 = await sessions1.SelectEventIdAsync("obj-b", at);
    var before2 = await sessions2.SelectEventIdAsync("obj-b", at);
    Assert.NotEqual(before1.EventId, before2.EventId);
    await SeedDetectionAsync(two.First, "obj-b", before1.EventId, at);
    await SeedDetectionAsync(two.Second, "obj-b", before2.EventId, at);

    await identity1.MergeAsync("obj-b", "obj-c");
    await identity1.MergeAsync("obj-a", "obj-b");
    await identity2.MergeAsync("obj-a", "obj-b");
    await identity2.MergeAsync("obj-b", "obj-c");
    await identity2.MergeAsync("obj-c", "obj-a");

    foreach (var identity in new[] { identity1, identity2 })
    {
      foreach (var label in new[] { "obj-a", "obj-b", "obj-c" })
        Assert.Equal("obj-a", await identity.ResolveCanonicalAsync(label));
    }

    var canonical1 = await identity1.ResolveCanonicalAsync("obj-c");
    var canonical2 = await identity2.ResolveCanonicalAsync("obj-b");
    Assert.Equal("obj-a", canonical1);
    Assert.Equal("obj-a", canonical2);

    var after1 = await sessions1.SelectEventIdAsync(canonical1, at.AddSeconds(30));
    var after2 = await sessions2.SelectEventIdAsync(canonical2, at.AddSeconds(30));
    Assert.NotEqual(before1.EventId, after1.EventId);
    Assert.NotEqual(before2.EventId, after2.EventId);
    Assert.NotEqual(after1.EventId, after2.EventId);
    await SeedDetectionAsync(two.First, canonical1, after1.EventId, at.AddSeconds(30));
    await SeedDetectionAsync(two.Second, canonical2, after2.EventId, at.AddSeconds(30));

    await using (var db = await two.First.Factory.CreateDbContextAsync())
    {
      var oldSession = await db.ObjectSessions.AsNoTracking().SingleAsync(s => s.ObjectId == "obj-b");
      Assert.Equal(at, oldSession.LastSeen);
      Assert.Equal(before1.EventId, oldSession.EventId);
    }
    await using (var db = await two.Second.Factory.CreateDbContextAsync())
    {
      var oldSession = await db.ObjectSessions.AsNoTracking().SingleAsync(s => s.ObjectId == "obj-b");
      Assert.Equal(at, oldSession.LastSeen);
      Assert.Equal(before2.EventId, oldSession.EventId);
    }

    var groups1 = (await identity1.ListEventIdsAsync("obj-a")).OrderBy(x => x, StringComparer.Ordinal).ToList();
    var groups2 = (await identity2.ListEventIdsAsync("obj-c")).OrderBy(x => x, StringComparer.Ordinal).ToList();
    Assert.Equal(
      new[] { before1.EventId, after1.EventId }.OrderBy(x => x, StringComparer.Ordinal),
      groups1);
    Assert.Equal(
      new[] { before2.EventId, after2.EventId }.OrderBy(x => x, StringComparer.Ordinal),
      groups2);
    Assert.Equal(
      groups1,
      (await identity1.ListEventIdsAsync("obj-b")).OrderBy(x => x, StringComparer.Ordinal).ToList());
    await using (var db = await two.First.Factory.CreateDbContextAsync())
    {
      var seeded = await db.Detections.AsNoTracking().SingleAsync(d => d.Id == 1);
      Assert.Equal(before1.EventId, seeded.EventId);
      Assert.Equal("obj-b", seeded.ObjectId);
    }
  }
}
