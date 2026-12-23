using Analytics;
using Microsoft.Extensions.Logging.Abstractions;

namespace VmsAnalyticsSingleton.Tests;

public sealed class IdentityResolverUnitTests
{
  private const string Camera = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  private const string Model = "reid";
  private const string Canonical = "obj-canonical";
  private const string ObjectA = "obj-a";
  private const string ObjectB = "obj-b";
  private const string StoreError = "database down";

  private static readonly DateTime Start = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

  private sealed class FakeStore : IObjectIdentityStore
  {
    public bool FailFindMatch { get; set; }
    public bool FailFindAndMerge { get; set; }
    public bool FailResolveCanonical { get; set; }

    public IdentityMatch? MatchResult { get; set; }
    public IdentitySearchResult SearchResult { get; set; } = new(Canonical, Matched: false);
    public string CanonicalResult { get; set; } = Canonical;

    public int FindMatchCalls { get; private set; }
    public int FindAndMergeCalls { get; private set; }
    public int ResolveCanonicalCalls { get; private set; }
    public string? LastFindAndMergeOwn { get; private set; }
    public List<(string Own, string Candidate)> MergesRequested { get; } = [];

    public Task<string> ResolveCanonicalAsync(string objectId, CancellationToken ct = default)
    {
      ResolveCanonicalCalls++;
      if (FailResolveCanonical)
        throw new InvalidOperationException(StoreError);
      return Task.FromResult(CanonicalResult);
    }

    public Task<IdentityMatch?> FindMatchAsync(IdentityQuery query, CancellationToken ct = default)
    {
      FindMatchCalls++;
      if (FailFindMatch)
        throw new InvalidOperationException(StoreError);
      return Task.FromResult(MatchResult);
    }

    public Task<IdentitySearchResult> FindAndMergeAsync(
      string ownObjectId, IdentityQuery query, CancellationToken ct = default)
    {
      FindAndMergeCalls++;
      LastFindAndMergeOwn = ownObjectId;
      if (FailFindAndMerge)
        throw new InvalidOperationException(StoreError);
      return Task.FromResult(SearchResult);
    }

    public Task<string> MergeAsync(
      string leftObjectId, string rightObjectId, CancellationToken ct = default)
    {
      MergesRequested.Add((leftObjectId, rightObjectId));
      return Task.FromResult(CanonicalResult);
    }

    public Task UnmergeAsync(
      string leftObjectId, string rightObjectId, CancellationToken ct = default) =>
      Task.CompletedTask;

    public IReadOnlyList<string> EventIds { get; set; } = [];

    public Task<IReadOnlyList<string>> ListEventIdsAsync(
      string objectId, CancellationToken ct = default) =>
      Task.FromResult(EventIds);
  }

  private static PostgresObjectIdentityResolver Resolver(FakeStore store, Func<DateTime>? clock = null)
  {
    AnalyticsPostgres.EnsureReidEnvironment();
    return new PostgresObjectIdentityResolver(
      store, NullLogger<PostgresObjectIdentityResolver>.Instance, clock ?? (() => Start));
  }

  private static Task<string> ResolvePerson(
    PostgresObjectIdentityResolver resolver, long trackId, DateTime at, bool fresh = true,
    string camera = Camera)
  {
    AnalyticsPostgres.EnsureReidEnvironment();
    return resolver.ResolveAsync(
      DetectionKind.Person, [1f, 0f], Model, fresh, camera, trackId, at, null);
  }

  [Fact]
  public async Task NewTrackFailureGetsAProvisionalIdAndRepairsOnTheNextFreshFrame()
  {
    var store = new FakeStore { FailFindMatch = true };
    var resolver = Resolver(store);

    var provisional = await ResolvePerson(resolver, 1, Start);
    Assert.Equal(provisional, resolver.Peek(Camera, 1));
    Assert.NotEqual(Canonical, provisional);

    store.FailFindMatch = false;
    store.SearchResult = new IdentitySearchResult(ObjectA, Matched: true);
    store.CanonicalResult = ObjectA;

    var repaired = await ResolvePerson(resolver, 1, Start.AddSeconds(1));
    Assert.Equal(ObjectA, repaired);
    Assert.Equal(provisional, store.LastFindAndMergeOwn);
    Assert.Equal(1, store.FindAndMergeCalls);
    Assert.Equal(ObjectA, resolver.Peek(Camera, 1));

    // Once repaired, a later database failure keeps the canonical id: it is a known track, not a
    // provisional one waiting to be repaired again.
    store.FailFindAndMerge = true;
    store.FailResolveCanonical = true;
    Assert.Equal(ObjectA, await ResolvePerson(resolver, 1, Start.AddSeconds(2), fresh: false));
    Assert.Equal(ObjectA, await ResolvePerson(resolver, 1, Start.AddSeconds(3)));
  }

  [Fact]
  public async Task RepairPassesTheProvisionalIdAndRawCandidateToMerge()
  {
    var store = new FakeStore { FailFindMatch = true };
    var resolver = Resolver(store);
    var provisional = await ResolvePerson(resolver, 1, Start);

    store.FailFindMatch = false;
    store.SearchResult = new IdentitySearchResult(Canonical, Matched: true);

    var repaired = await ResolvePerson(resolver, 1, Start.AddSeconds(1));

    Assert.Equal(Canonical, repaired);
    Assert.Equal(provisional, store.LastFindAndMergeOwn);
    Assert.Equal(1, store.FindAndMergeCalls);
  }

  [Fact]
  public async Task KnownTrackKeepsItsLastLocalIdWhenTheStoreFails()
  {
    var store = new FakeStore
    {
      MatchResult = new IdentityMatch(ObjectB, ObjectB),
      CanonicalResult = ObjectB,
    };
    var resolver = Resolver(store);
    var known = await ResolvePerson(resolver, 7, Start);
    Assert.Equal(ObjectB, known);
    var findMatchCalls = store.FindMatchCalls;

    store.FailResolveCanonical = true;
    store.FailFindAndMerge = true;

    Assert.Equal(ObjectB, await ResolvePerson(resolver, 7, Start.AddSeconds(1), fresh: false));
    Assert.Equal(ObjectB, await ResolvePerson(resolver, 7, Start.AddSeconds(2)));
    Assert.Equal(findMatchCalls, store.FindMatchCalls);
    Assert.Equal(ObjectB, resolver.Peek(Camera, 7));
  }

  [Fact]
  public async Task NewTrackWithoutAMatchGetsANormalIdThatSurvivesLaterFailures()
  {
    var store = new FakeStore { MatchResult = null };
    var resolver = Resolver(store);

    var id = await ResolvePerson(resolver, 3, Start);
    Assert.Equal(1, store.FindMatchCalls);
    Assert.Equal(0, store.FindAndMergeCalls);

    store.FailResolveCanonical = true;
    store.FailFindAndMerge = true;
    Assert.Equal(id, await ResolvePerson(resolver, 3, Start.AddSeconds(1), fresh: false));
    Assert.Equal(id, await ResolvePerson(resolver, 3, Start.AddSeconds(2)));
    Assert.Equal(1, store.FindAndMergeCalls);
  }

  [Fact]
  public async Task PeekUsesOnlyTheLocalTableAndHonoursTheWindow()
  {
    var store = new FakeStore();
    var now = Start;
    var resolver = Resolver(store, () => now);

    var id = await resolver.ResolveAsync(
      DetectionKind.Vehicle, [], null, true, Camera, 5, now, null);
    Assert.Equal(id, resolver.Peek(Camera, 5));
    Assert.Equal(0, store.FindMatchCalls + store.FindAndMergeCalls + store.ResolveCanonicalCalls);

    store.FailFindMatch = true;
    store.FailFindAndMerge = true;
    store.FailResolveCanonical = true;
    Assert.Equal(id, resolver.Peek(Camera, 5));

    now = now.Add(AnalyticsPostgres.Window).AddSeconds(1);
    Assert.Null(resolver.Peek(Camera, 5));
  }
}
