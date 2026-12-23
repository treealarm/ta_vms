using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;

namespace VmsAnalyticsSingleton;

/// <summary>
/// Process-local memory of embedding spaces whose row has been committed to embedding_spaces.
/// A space is marked only after the inserting transaction commits; a rolled-back write retries on
/// the next embedding of the same space.
/// </summary>
public sealed class EmbeddingSpaceRegistry
{
  private readonly ConcurrentDictionary<(string Kind, string Model, int Dim), byte> _registered = new();

  /// <summary>Raised once per process after a space is marked registered.</summary>
  public event Action? SpaceRegistered;

  public bool IsRegistered(string kind, string model, int dim) =>
    _registered.ContainsKey((kind, model, dim));

  /// <summary>
  /// Inserts the space row inside the caller's transaction if this process has not registered the
  /// space yet. Returns true when the caller must call <see cref="MarkRegistered"/> after commit.
  /// </summary>
  public async Task<bool> InsertIfMissingAsync(
    AnalyticsDbContext db, string kind, string model, int dim, CancellationToken ct)
  {
    if (_registered.ContainsKey((kind, model, dim)))
      return false;
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO embedding_spaces (kind, model, dim) VALUES ({0}, {1}, {2}) " +
      "ON CONFLICT (kind, model, dim) DO NOTHING",
      new object[] { kind, model, dim }, ct);
    return true;
  }

  public void MarkRegistered(string kind, string model, int dim)
  {
    if (_registered.TryAdd((kind, model, dim), 0))
      SpaceRegistered?.Invoke();
  }
}
