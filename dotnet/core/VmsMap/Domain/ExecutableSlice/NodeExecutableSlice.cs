using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using VmsMap.Db;

namespace VmsMap.Domain;

public sealed record MapSliceInputVersion(string Name, string Version);

public sealed record NodeExecutableSliceAssembly(
  ulong Revision,
  IReadOnlyList<MapSliceInputVersion> InputVersions,
  byte[] Payload);

public sealed record PublishedNodeExecutableSlice(
  string ServerId,
  ulong Revision,
  IReadOnlyList<MapSliceInputVersion> InputVersions,
  long Length,
  string Sha256);

public sealed record StoredNodeExecutableSlice(
  PublishedNodeExecutableSlice Descriptor,
  byte[] Payload);

/// <summary>
/// The map-owned part of node executable slice assembly. Plan 47e provides the real
/// EffectiveArmingResolver/NodeArmingService-backed implementation; 47d tests supply a revision
/// fixture so the publication, CAS and fetch contract can be exercised before it exists.
/// </summary>
public interface INodeExecutableSliceAssembler
{
  Task<NodeExecutableSliceAssembly> AssembleAsync(
    string serverId, IReadOnlyList<MapSliceInputVersion> inputVersions, CancellationToken ct);
}

/// <summary>
/// Immutable executable map slice storage. One (server_id, revision) slot holds one byte set;
/// a concurrent replica losing the publish returns the already saved descriptor, a conflicting
/// byte set for the same revision is an integrity error, and publishing a newer revision prunes
/// older bytes so a downloader of a vanished revision restarts with the new one.
/// </summary>
public sealed class NodeExecutableSliceStore(VmsMapDbContext db)
{
  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    WriteIndented = false,
  };

  public async Task<PublishedNodeExecutableSlice> PublishAsync(
    string serverId,
    ulong revision,
    IReadOnlyList<MapSliceInputVersion> inputVersions,
    byte[] payload,
    CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(serverId))
      throw new InvalidOperationException("server_id must not be empty");
    if (revision == 0 || revision > long.MaxValue)
      throw new InvalidOperationException("map slice revision is out of range");
    if (payload.Length == 0 || payload.LongLength > int.MaxValue)
      throw new InvalidOperationException("map slice payload has an unsupported length");

    var normalized = inputVersions
      .OrderBy(v => v.Name, StringComparer.Ordinal)
      .ThenBy(v => v.Version, StringComparer.Ordinal)
      .Select(v => new MapSliceInputVersion(v.Name, v.Version))
      .ToList();
    var canonicalInputs = JsonSerializer.Serialize(normalized, JsonOptions);
    var sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    var descriptor = new PublishedNodeExecutableSlice(
      serverId, revision, normalized, payload.LongLength, sha256);

    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var connection = (NpgsqlConnection)db.Database.GetDbConnection();
    var transaction = (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
    await MapLocks.AcquireNodeExecutableSliceAsync(db, serverId, ct);

    var latest = await db.NodeExecutableSlices.AsNoTracking()
      .Where(s => s.server_id == serverId)
      .OrderByDescending(s => s.revision)
      .FirstOrDefaultAsync(ct);
    if (latest is not null)
    {
      if ((ulong)latest.revision == revision)
      {
        if (!string.Equals(latest.sha256, sha256, StringComparison.Ordinal) ||
            latest.length != payload.LongLength ||
            !SameVersions(ParseInputVersions(latest.input_versions), normalized))
          throw new InvalidOperationException(
            $"map slice for node '{serverId}' revision {revision} already exists with different content");
        await tx.CommitAsync(ct);
        return DescriptorFrom(latest);
      }
      if ((ulong)latest.revision > revision)
        throw new InvalidOperationException(
          $"map slice revision {revision} for node '{serverId}' is older than current revision {latest.revision}");
    }

    db.NodeExecutableSlices.Add(new DBNodeExecutableSlice
    {
      server_id = serverId,
      revision = (long)revision,
      input_versions = canonicalInputs,
      sha256 = sha256,
      length = payload.LongLength,
      payload = payload,
    });
    await db.SaveChangesAsync(ct);
    await using (var prune = new NpgsqlCommand(
      "DELETE FROM node_executable_slice WHERE server_id = $1 AND revision <> $2;",
      connection, transaction))
    {
      prune.Parameters.AddWithValue(serverId);
      prune.Parameters.AddWithValue((long)revision);
      await prune.ExecuteNonQueryAsync(ct);
    }
    await tx.CommitAsync(ct);
    return descriptor;
  }

  public async Task<StoredNodeExecutableSlice?> GetAsync(
    string serverId, ulong revision, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(serverId) || revision == 0 || revision > long.MaxValue)
      return null;
    var row = await db.NodeExecutableSlices.AsNoTracking()
      .SingleOrDefaultAsync(s => s.server_id == serverId && s.revision == (long)revision, ct);
    return row is null ? null : new StoredNodeExecutableSlice(DescriptorFrom(row), row.payload);
  }

  private static PublishedNodeExecutableSlice DescriptorFrom(DBNodeExecutableSlice row) => new(
    row.server_id, (ulong)row.revision, ParseInputVersions(row.input_versions),
    row.length, row.sha256);

  private static IReadOnlyList<MapSliceInputVersion> ParseInputVersions(string json)
  {
    if (string.IsNullOrWhiteSpace(json))
      return [];
    return JsonSerializer.Deserialize<List<MapSliceInputVersion>>(json, JsonOptions) ?? [];
  }

  private static bool SameVersions(
    IReadOnlyList<MapSliceInputVersion> left, IReadOnlyList<MapSliceInputVersion> right)
  {
    if (left.Count != right.Count)
      return false;
    for (var i = 0; i < left.Count; i++)
    {
      if (!string.Equals(left[i].Name, right[i].Name, StringComparison.Ordinal) ||
          !string.Equals(left[i].Version, right[i].Version, StringComparison.Ordinal))
        return false;
    }
    return true;
  }
}

public sealed class NodeExecutableSliceService(
  NodeExecutableSliceStore store, INodeExecutableSliceAssembler assembler)
{
  public async Task<PublishedNodeExecutableSlice> GetOrPublishAsync(
    string serverId,
    IReadOnlyList<MapSliceInputVersion> inputVersions,
    CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(serverId))
      throw new InvalidOperationException("server_id must not be empty");
    const int maxAttempts = 4;
    for (var attempt = 0; ; attempt++)
    {
      var assembly = await assembler.AssembleAsync(serverId, inputVersions, ct);
      if (assembly.Revision == 0 || assembly.Payload.Length == 0)
        throw new InvalidOperationException("assembled map slice is incomplete");
      try
      {
        return await store.PublishAsync(
          serverId, assembly.Revision, assembly.InputVersions, assembly.Payload, ct);
      }
      catch (InvalidOperationException ex) when (attempt + 1 < maxAttempts &&
          (ex.Message.Contains("older than current", StringComparison.Ordinal) ||
           ex.Message.Contains("already exists with different content", StringComparison.Ordinal)))
      {
        // A concurrent replica assembled a different byte set for the same slot; re-read the
        // store's latest revision and assemble again against it.
      }
    }
  }

  public Task<StoredNodeExecutableSlice?> FindAsync(
    string serverId, ulong revision, CancellationToken ct) =>
    store.GetAsync(serverId, revision, ct);
}
