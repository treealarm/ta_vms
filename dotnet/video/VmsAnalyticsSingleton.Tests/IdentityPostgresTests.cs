using Analytics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace VmsAnalyticsSingleton.Tests;

[Collection("analytics-postgres")]
public sealed class IdentityPostgresTests
{
  private const string CameraA = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  private const string CameraB = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
  private const string CameraC = "cccccccc-cccc-cccc-cccc-cccccccccccc";
  private const string Model = "reid";
  private const string PersonKind = "person";
  private const string FaceKind = "face";
  private const string OtherModel = "other";
  private const string ObjectA = "obj-a";
  private const string ObjectB = "obj-b";
  private const string ObjectC = "obj-c";

  private static PostgresObjectIdentityResolver Resolver(IObjectIdentityStore store)
  {
    AnalyticsPostgres.EnsureReidEnvironment();
    return new PostgresObjectIdentityResolver(
      store, NullLogger<PostgresObjectIdentityResolver>.Instance);
  }

  private static Task<string> Resolve(
    PostgresObjectIdentityResolver resolver, string cameraId, long trackId,
    float[] embedding, DateTime detectedAt, bool fresh = true, string? model = Model)
  {
    AnalyticsPostgres.EnsureReidEnvironment();
    return resolver.ResolveAsync(
      DetectionKind.Person, embedding, model, fresh, cameraId, trackId, detectedAt, null);
  }

  private static async Task<int> EdgeCountAsync(AnalyticsPostgres.Fixture fixture)
  {
    await using var db = await fixture.Factory.CreateDbContextAsync();
    return await db.Database
      .SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM object_merges")
      .SingleAsync();
  }

  private static async Task<List<(string Left, string Right)>> EdgesAsync(AnalyticsPostgres.Fixture fixture)
  {
    await using var db = await fixture.Factory.CreateDbContextAsync();
    var rows = await db.Database
      .SqlQueryRaw<MergeEdgeRow>(
        "SELECT left_id AS \"Left\", right_id AS \"Right\" FROM object_merges ORDER BY left_id, right_id")
      .ToListAsync();
    return rows.Select(r => (r.Left, r.Right)).ToList();
  }

  private sealed class MergeEdgeRow
  {
    public string Left { get; set; } = string.Empty;
    public string Right { get; set; } = string.Empty;
  }

  private static string OrdinalMin(string a, string b) =>
    string.CompareOrdinal(a, b) <= 0 ? a : b;

  [PostgresFact]
  public async Task TwoResolversAssignTheSameObjectSequentially()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var store = new PostgresObjectIdentityStore(fixture.Factory);
    var first = Resolver(store);
    var second = Resolver(store);
    var at = DateTime.UtcNow;

    var firstId = await Resolve(first, CameraA, 1, [1f, 0f], at);
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 1, PersonKind, at, [1f, 0f], Model, firstId);

    var secondId = await Resolve(second, CameraB, 2, [1f, 0f], at.AddSeconds(1));

    Assert.Equal(firstId, secondId);
  }

  private sealed class SynchronizedFindMatchStore(IObjectIdentityStore inner) : IObjectIdentityStore
  {
    private int _arrived;
    private readonly TaskCompletionSource _both =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<IdentityMatch?> FindMatchAsync(IdentityQuery query, CancellationToken ct = default)
    {
      if (Interlocked.Increment(ref _arrived) <= 2)
      {
        if (Volatile.Read(ref _arrived) == 2)
          _both.TrySetResult();
        await _both.Task.WaitAsync(ct);
      }
      return await inner.FindMatchAsync(query, ct);
    }

    public Task<string> ResolveCanonicalAsync(string objectId, CancellationToken ct = default) =>
      inner.ResolveCanonicalAsync(objectId, ct);

    public Task<IdentitySearchResult> FindAndMergeAsync(
      string ownObjectId, IdentityQuery query, CancellationToken ct = default) =>
      inner.FindAndMergeAsync(ownObjectId, query, ct);

    public Task<string> MergeAsync(string leftObjectId, string rightObjectId, CancellationToken ct = default) =>
      inner.MergeAsync(leftObjectId, rightObjectId, ct);

    public Task UnmergeAsync(string leftObjectId, string rightObjectId, CancellationToken ct = default) =>
      inner.UnmergeAsync(leftObjectId, rightObjectId, ct);

    public Task<IReadOnlyList<string>> ListEventIdsAsync(
      string objectId, CancellationToken ct = default) =>
      inner.ListEventIdsAsync(objectId, ct);
  }

  [PostgresFact]
  public async Task TwoResolversRacingOnANewObjectConvergeThroughAMerge()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var store = new PostgresObjectIdentityStore(fixture.Factory);
    var synchronized = new SynchronizedFindMatchStore(store);
    var first = Resolver(synchronized);
    var second = Resolver(synchronized);
    var at = DateTime.UtcNow;

    var minted = await Task.WhenAll(
      Resolve(first, CameraA, 1, [1f, 0f], at),
      Resolve(second, CameraB, 2, [1f, 0f], at));

    Assert.NotEqual(minted[0], minted[1]);
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 1, PersonKind, at, [1f, 0f], Model, minted[0]);
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraB, 2, PersonKind, at, [1f, 0f], Model, minted[1]);

    var repaired = await Task.WhenAll(
      Resolve(first, CameraA, 1, [1f, 0f], at.AddSeconds(1)),
      Resolve(second, CameraB, 2, [1f, 0f], at.AddSeconds(1)));

    Assert.Equal(repaired[0], repaired[1]);
    Assert.Equal(OrdinalMin(minted[0], minted[1]), repaired[0]);
    Assert.Equal(await store.ResolveCanonicalAsync(minted[0]), await store.ResolveCanonicalAsync(minted[1]));
    Assert.Equal(1, await EdgeCountAsync(fixture));
  }

  [PostgresFact]
  public async Task TwoDifferentPeopleAreNotMerged()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var store = new PostgresObjectIdentityStore(fixture.Factory);
    var first = Resolver(store);
    var second = Resolver(store);
    var at = DateTime.UtcNow;

    var personA = await Resolve(first, CameraA, 1, [1f, 0f], at);
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 1, PersonKind, at, [1f, 0f], Model, personA);

    var personB = await Resolve(second, CameraB, 2, [0f, 1f], at.AddSeconds(1));

    Assert.NotEqual(personA, personB);
    Assert.Equal(0, await EdgeCountAsync(fixture));
  }

  [PostgresFact]
  public async Task SameCameraReentryMatchesTheSameObject()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var store = new PostgresObjectIdentityStore(fixture.Factory);
    var resolver = Resolver(store);
    var at = DateTime.UtcNow;

    var first = await Resolve(resolver, CameraA, 1, [1f, 0f], at);
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 1, PersonKind, at, [1f, 0f], Model, first);

    var reentry = await Resolve(resolver, CameraA, 2, [1f, 0f], at.AddSeconds(5));
    var other = await Resolve(resolver, CameraA, 3, [0f, 1f], at.AddSeconds(5));

    Assert.Equal(first, reentry);
    Assert.NotEqual(first, other);
  }

  [PostgresFact]
  public async Task MergeIsIdempotentForTheSameAndReversedPair()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var store = new PostgresObjectIdentityStore(fixture.Factory);

    Assert.Equal(ObjectA, await store.MergeAsync(ObjectB, ObjectA));
    Assert.Equal(ObjectA, await store.MergeAsync(ObjectA, ObjectB));
    Assert.Equal(ObjectA, await store.MergeAsync(ObjectB, ObjectA));
    Assert.Equal(ObjectA, await store.MergeAsync(ObjectA, ObjectA));
    Assert.Equal(1, await EdgeCountAsync(fixture));
  }


  [PostgresFact]
  public async Task MergingAlreadyConnectedIdsDoesNotAddAnotherEdge()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var store = new PostgresObjectIdentityStore(fixture.Factory);

    await store.MergeAsync(ObjectA, ObjectB);
    await store.MergeAsync(ObjectB, ObjectC);
    Assert.Equal(ObjectA, await store.MergeAsync(ObjectA, ObjectC));

    Assert.Equal(
      [(ObjectA, ObjectB), (ObjectB, ObjectC)],
      await EdgesAsync(fixture));
  }

  [PostgresFact]
  public async Task SelfAndReversedEdgesAreRejectedByTheCheckConstraint()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    await using var db = await fixture.Factory.CreateDbContextAsync();

    var self = await Assert.ThrowsAsync<PostgresException>(() =>
      db.Database.ExecuteSqlRawAsync(
        "INSERT INTO object_merges (left_id, right_id) VALUES ('obj-a', 'obj-a')"));
    Assert.Equal(PostgresErrorCodes.CheckViolation, self.SqlState);

    var reversed = await Assert.ThrowsAsync<PostgresException>(() =>
      db.Database.ExecuteSqlRawAsync(
        "INSERT INTO object_merges (left_id, right_id) VALUES ('obj-b', 'obj-a')"));
    Assert.Equal(PostgresErrorCodes.CheckViolation, reversed.SqlState);
  }

  [PostgresFact]
  public async Task OriginalEdgeEndpointsAreStoredAndUndoRemovesOnlyThatEdge()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var store = new PostgresObjectIdentityStore(fixture.Factory);

    Assert.Equal(ObjectA, await store.MergeAsync(ObjectA, ObjectB));
    Assert.Equal(ObjectA, await store.MergeAsync(ObjectB, ObjectC));

    Assert.Equal(
      [(ObjectA, ObjectB), (ObjectB, ObjectC)],
      await EdgesAsync(fixture));

    await store.UnmergeAsync(ObjectA, ObjectB);
    Assert.Equal(ObjectA, await store.ResolveCanonicalAsync(ObjectA));
    Assert.Equal(ObjectB, await store.ResolveCanonicalAsync(ObjectB));
    Assert.Equal(ObjectB, await store.ResolveCanonicalAsync(ObjectC));
  }

  [PostgresFact]
  public async Task UndoingOneEdgeOfACycleLeavesTheComponentConnected()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var store = new PostgresObjectIdentityStore(fixture.Factory);
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      await db.Database.ExecuteSqlRawAsync("""
        INSERT INTO object_merges (left_id, right_id) VALUES
          ('obj-a', 'obj-b'), ('obj-b', 'obj-c'), ('obj-a', 'obj-c');
        """);
    }

    Assert.Equal(ObjectA, await store.ResolveCanonicalAsync(ObjectA));
    Assert.Equal(ObjectA, await store.ResolveCanonicalAsync(ObjectB));
    Assert.Equal(ObjectA, await store.ResolveCanonicalAsync(ObjectC));

    // Removing one edge of the triangle leaves a path through the remaining two edges.
    await store.UnmergeAsync(ObjectA, ObjectC);
    Assert.Equal(ObjectA, await store.ResolveCanonicalAsync(ObjectA));
    Assert.Equal(ObjectA, await store.ResolveCanonicalAsync(ObjectB));
    Assert.Equal(ObjectA, await store.ResolveCanonicalAsync(ObjectC));

    // Removing a bridge does split.
    await store.UnmergeAsync(ObjectA, ObjectB);
    Assert.Equal(ObjectA, await store.ResolveCanonicalAsync(ObjectA));
    Assert.Equal(ObjectB, await store.ResolveCanonicalAsync(ObjectB));
    Assert.Equal(ObjectB, await store.ResolveCanonicalAsync(ObjectC));
  }

  [PostgresFact]
  public async Task RestartPreservesIdentityAndChainComponents()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var store = new PostgresObjectIdentityStore(fixture.Factory);
    var first = Resolver(store);
    var at = DateTime.UtcNow;

    var idA = await Resolve(first, CameraA, 1, [1f, 0f, 0f], at);
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 1, PersonKind, at, [1f, 0f, 0f], Model, idA);
    var idB = await Resolve(first, CameraB, 2, [0f, 1f, 0f], at.AddSeconds(1));
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraB, 2, PersonKind, at.AddSeconds(1), [0f, 1f, 0f], Model, idB);
    var idC = await Resolve(first, CameraC, 3, [0f, 0f, 1f], at.AddSeconds(2));
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraC, 3, PersonKind, at.AddSeconds(2), [0f, 0f, 1f], Model, idC);

    await store.MergeAsync(idA, idB);
    await store.MergeAsync(idB, idC);
    var canonical = OrdinalMin(idA, OrdinalMin(idB, idC));

    // The first resolver's local cache still holds the old id of every track. Pick one that is not
    // the canonical alias and check that a non-fresh resolve refreshes it.
    var cached = new (string Camera, long Track, string Id, float[] Vector)[]
    {
      (CameraA, 1, idA, [1f, 0f, 0f]),
      (CameraB, 2, idB, [0f, 1f, 0f]),
      (CameraC, 3, idC, [0f, 0f, 1f]),
    };
    var stale = cached.First(entry => entry.Id != canonical);
    Assert.Equal(canonical, await Resolve(
      first, stale.Camera, stale.Track, stale.Vector, at.AddSeconds(3), fresh: false));

    // A restarted process starts with an empty local table and rebuilds identity from vectors and
    // the merge chain.
    var restarted = Resolver(store);
    Assert.Equal(canonical, await Resolve(restarted, CameraA, 11, [1f, 0f, 0f], at.AddSeconds(4)));
    Assert.Equal(canonical, await Resolve(restarted, CameraB, 12, [0f, 1f, 0f], at.AddSeconds(4)));
    Assert.Equal(canonical, await Resolve(restarted, CameraC, 13, [0f, 0f, 1f], at.AddSeconds(4)));
    Assert.Equal(2, await EdgeCountAsync(fixture));
  }

  [PostgresFact]
  public async Task CandidatesWithAnotherKindModelDimensionOrTimeDoNotMatch()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var store = new PostgresObjectIdentityStore(fixture.Factory);
    var at = DateTime.UtcNow;

    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 1, PersonKind, at, [1f, 0f], Model, ObjectA);

    Assert.NotNull(await store.FindMatchAsync(AnalyticsPostgres.Query([1f, 0f], anchor: at)));
    Assert.Null(await store.FindMatchAsync(AnalyticsPostgres.Query([1f, 0f], kind: FaceKind, anchor: at)));
    Assert.Null(await store.FindMatchAsync(AnalyticsPostgres.Query([1f, 0f], model: OtherModel, anchor: at)));
    Assert.Null(await store.FindMatchAsync(AnalyticsPostgres.Query([1f, 0f, 0f], anchor: at)));
    Assert.Null(await store.FindMatchAsync(
      AnalyticsPostgres.Query([1f, 0f], anchor: at.Add(AnalyticsPostgres.Window).AddSeconds(2))));

    var resolver = Resolver(store);
    Assert.NotEqual(ObjectA, await Resolve(resolver, CameraA, 2, [1f, 0f], at, model: OtherModel));
  }
}
