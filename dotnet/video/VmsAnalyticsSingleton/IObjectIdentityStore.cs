using Pgvector;

namespace VmsAnalyticsSingleton;

/// <summary>One nearest-candidate query, already constrained to a single kind/model/dimension.</summary>
public sealed record IdentityQuery(
  string Kind,
  string Model,
  int Dim,
  Vector Embedding,
  DateTime FromUtc,
  DateTime ToUtc,
  float MinScore);

/// <summary>A candidate row's stored object_id and the canonical id of its component.</summary>
public sealed record IdentityMatch(string CandidateObjectId, string CanonicalObjectId);

/// <summary>
/// Result of a fresh-vector search. Matched is true when a candidate above the threshold was found
/// (and merged into the caller's component when they differed); false means there was no match and
/// the component was left as it was.
/// </summary>
public sealed record IdentitySearchResult(string CanonicalObjectId, bool Matched);

/// <summary>
/// Database side of object identity: component canonicalization and nearest-embedding lookup.
/// An interface so the resolver's degradation and cache behaviour can be tested without a database.
/// </summary>
public interface IObjectIdentityStore
{
  /// <summary>Returns the lexicographically smallest id in the component of <paramref name="objectId"/>.</summary>
  Task<string> ResolveCanonicalAsync(string objectId, CancellationToken ct = default);

  /// <summary>Finds the nearest embedding of the same kind/model/dimension above the threshold.</summary>
  Task<IdentityMatch?> FindMatchAsync(IdentityQuery query, CancellationToken ct = default);

  /// <summary>
  /// Fresh-vector repair: finds a match that is not in <paramref name="ownObjectId"/>'s component,
  /// merges the original endpoints when the components differ, and returns the canonical id of
  /// the caller's component. A failure is thrown, never confused with "no match".
  /// </summary>
  Task<IdentitySearchResult> FindAndMergeAsync(
    string ownObjectId, IdentityQuery query, CancellationToken ct = default);

  /// <summary>Merges two object ids as an undirected edge and returns the resulting canonical id.</summary>
  Task<string> MergeAsync(string leftObjectId, string rightObjectId, CancellationToken ct = default);

  /// <summary>Removes one stored edge (the undo of a mistaken merge).</summary>
  Task UnmergeAsync(string leftObjectId, string rightObjectId, CancellationToken ct = default);

  /// <summary>
  /// Distinct event_id groups stored for any label in the component of <paramref name="objectId"/>.
  /// Historical groups of merged aliases stay separate but are found together.
  /// </summary>
  Task<IReadOnlyList<string>> ListEventIdsAsync(
    string objectId, CancellationToken ct = default);
}
