using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VmsJournal;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace VmsCfg;

/// <summary>Descriptor of one immutable node configuration artifact.</summary>
public sealed record NodeConfigArtifactInfo(
  string AuthorityId,
  string MembershipId,
  string ServerId,
  long Generation,
  int SchemaVersion,
  long Length,
  string Sha256,
  byte[] WrappedKey,
  byte[] Nonce,
  long CiphertextLength);

/// <summary>An artifact's descriptor and encrypted ciphertext for chunked delivery.</summary>
public sealed record NodeConfigArtifactDownload(
  NodeConfigArtifactInfo Descriptor,
  byte[] Ciphertext);

/// <summary>
/// Builds the immutable per-node configuration artifact of plan 47d §1 from one repeatable-read
/// snapshot of the Site's ta_cfg, encrypts it for the node's active link membership, and stores
/// only the ciphertext envelope. The same (authority, membership, server, generation) slot always
/// returns the first saved byte set; a second, different byte set for that slot is an integrity
/// error. Reads never call export RPCs with side effects such as MediaMTX auto-assignment.
/// </summary>
public sealed class NodeConfigArtifactService(
  IDbContextFactory<VmsCfgDbContext> dbFactory,
  NpgsqlDataSource dataSource,
  ILogger<NodeConfigArtifactService> logger,
  IMapExecutableSliceSource? mapSlices = null,
  MapSliceStagingBudget? stagingBudget = null)
{
  public const int SchemaVersion = 1;
  public const int MaxChunkBytes = 1024 * 1024;
  private const int MaxMapSliceAttempts = 32;
  private const string CameraKind = "camera";
  private const string ActiveStatus = "active";

  private readonly MapSliceStagingBudget _stagingBudget = stagingBudget ?? new MapSliceStagingBudget();

  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    WriteIndented = false,
    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
  };

  private static readonly JsonSerializerOptions MapInputJsonOptions = new()
  {
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    WriteIndented = false,
  };

  public bool HasMapSource => mapSlices is not null;

  public Task<NodeConfigArtifactInfo> PrepareAsync(string serverId, CancellationToken ct) =>
    PrepareAsync(serverId, afterSnapshot: null, ct);

  internal async Task<NodeConfigArtifactInfo> PrepareAsync(
    string serverId,
    Func<CancellationToken, Task>? afterSnapshot,
    CancellationToken ct)
  {
    serverId = serverId?.Trim() ?? string.Empty;
    if (serverId.Length == 0)
      throw new InvalidOperationException("server_id must not be empty");
    if (mapSlices is null)
      return await PrepareWithoutMapSliceAsync(serverId, afterSnapshot, ct);
    return await PrepareWithMapSliceAsync(serverId, afterSnapshot, ct);
  }

  private async Task<NodeConfigArtifactInfo> PrepareWithoutMapSliceAsync(
    string serverId,
    Func<CancellationToken, Task>? afterSnapshot,
    CancellationToken ct)
  {
    NodeConfigArtifactContent content;
    DbLinkMembership membership;

    await using (var db = await dbFactory.CreateDbContextAsync(ct))
    await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct))
    {
      // The first read establishes the snapshot, so every table below sees one committed state
      // even when declaration writes land while the artifact is being assembled.
      var generation = await db.NodeConfigGenerations.AsNoTracking()
        .LongCountAsync(g => g.ServerId == serverId, ct);
      if (afterSnapshot is not null)
        await afterSnapshot(ct);

      (membership, var node) = await RequireActiveScopeAsync(db, serverId, ct);
      content = await BuildContentAsync(db, serverId, membership, node, generation, null, ct);
      await tx.CommitAsync(ct);
    }
    return await EncryptAndSaveAsync(serverId, content, membership, ct);
  }

  /// <summary>
  /// Plan 47d §1 map-slice assembly. Input versions are read from ta_cfg, the map slice is
  /// requested and downloaded without any database transaction open, and the inputs are checked
  /// again under the map-reference lock in a fresh snapshot before the reference is saved and the
  /// artifact is materialized. A changed input or vanished revision restarts the whole loop.
  /// </summary>
  private async Task<NodeConfigArtifactInfo> PrepareWithMapSliceAsync(
    string serverId,
    Func<CancellationToken, Task>? afterSnapshot,
    CancellationToken ct)
  {
    var hookCalled = false;
    for (var attempt = 0; attempt < MaxMapSliceAttempts; attempt++)
    {
      IReadOnlyList<MapInputVersion> requestedInputs;
      await using (var inputDb = await dbFactory.CreateDbContextAsync(ct))
      {
        requestedInputs = await NodeMapInputVersions.CollectAsync(inputDb, serverId, ct);
        if (!hookCalled && afterSnapshot is not null)
        {
          hookCalled = true;
          await afterSnapshot(ct);
        }
      }

      MapExecutableSliceInfo info;
      byte[] payload;
      try
      {
        info = await mapSlices!.GetSliceAsync(serverId, requestedInputs, ct);
        ValidateMapSliceInfo(serverId, info);
        if (!MapSliceStagingBudget.ConfirmedMatchesCurrent(info.InputVersions, requestedInputs))
          continue; // the map result was for an input state other than the one we read
        payload = await DownloadMapSliceAsync(info, ct);
      }
      catch (MapSliceVersionMissingException)
      {
        // The immutable revision was pruned while parts were being fetched: start again from a
        // fresh input read; the next descriptor names the newer revision.
        continue;
      }

      NodeConfigArtifactContent content;
      DbLinkMembership membership;
      await using (var db = await dbFactory.CreateDbContextAsync(ct))
      await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct))
      {
        // The generation/reference lock serializes assembly saves for this node while the
        // repeatable-read snapshot gives the content one consistent state. No network read is
        // performed inside this transaction.
        await AcquireMapReferenceLockAsync(db, serverId, ct);
        var currentInputs = await NodeMapInputVersions.CollectAsync(db, serverId, ct);
        if (!MapSliceStagingBudget.SameVersions(requestedInputs, currentInputs) ||
            !MapSliceStagingBudget.ConfirmedMatchesCurrent(info.InputVersions, currentInputs))
        {
          await tx.RollbackAsync(ct);
          continue;
        }

        (membership, var node) = await RequireActiveScopeAsync(db, serverId, ct);
        var reference = await db.NodeMapSliceReferences.AsNoTracking()
          .SingleOrDefaultAsync(r => r.ServerId == serverId, ct);
        var confirmedInputs = MapSliceStagingBudget.CanonicalJson(info.InputVersions);
        var referenceChanged = reference is null ||
          reference.Revision != (long)info.Revision ||
          !MapSliceStagingBudget.SameVersions(ParseInputVersions(reference.InputVersions), info.InputVersions);
        if (referenceChanged)
          await SaveMapSliceReferenceAsync(db, serverId, info, confirmedInputs, ct);

        var generation = await db.NodeConfigGenerations.AsNoTracking()
          .LongCountAsync(g => g.ServerId == serverId, ct);
        content = await BuildContentAsync(db, serverId, membership, node, generation, payload, ct);
        content = content with
        {
          MapSlice = new NodeConfigMapSlice
          {
            Revision = (long)info.Revision,
            InputVersions = info.InputVersions
              .OrderBy(v => v.Name, StringComparer.Ordinal)
              .ThenBy(v => v.Version, StringComparer.Ordinal)
              .Select(v => new NodeConfigMapInputVersion { Name = v.Name, Version = v.Version })
              .ToList(),
            Length = info.Length,
            Sha256 = info.Sha256,
            PayloadBase64 = Convert.ToBase64String(payload),
          },
        };
        await tx.CommitAsync(ct);
      }
      return await EncryptAndSaveAsync(serverId, content, membership, ct);
    }

    throw new InvalidOperationException(
      $"Node '{serverId}' map updates did not settle after {MaxMapSliceAttempts} attempts");
  }

  /// <summary>
  /// Periodically compares the current map revision for one node with the stored reference and
  /// saves a changed reference (raising the node generation in the same transaction). A missed
  /// map-config signal is caught here; artifact issuance also checks revision before every build.
  /// </summary>
  public async Task<bool> RefreshMapSliceReferenceAsync(string serverId, CancellationToken ct)
  {
    if (mapSlices is null)
      return false;
    serverId = serverId?.Trim() ?? string.Empty;
    if (serverId.Length == 0)
      return false;

    for (var attempt = 0; attempt < MaxMapSliceAttempts; attempt++)
    {
      IReadOnlyList<MapInputVersion> requestedInputs;
      await using (var inputDb = await dbFactory.CreateDbContextAsync(ct))
        requestedInputs = await NodeMapInputVersions.CollectAsync(inputDb, serverId, ct);

      MapExecutableSliceInfo info;
      try
      {
        info = await mapSlices.GetSliceAsync(serverId, requestedInputs, ct);
      }
      catch (MapSliceVersionMissingException)
      {
        continue;
      }
      ValidateMapSliceInfo(serverId, info);
      if (!MapSliceStagingBudget.ConfirmedMatchesCurrent(info.InputVersions, requestedInputs))
        continue;

      await using var db = await dbFactory.CreateDbContextAsync(ct);
      await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
      await AcquireMapReferenceLockAsync(db, serverId, ct);
      var currentInputs = await NodeMapInputVersions.CollectAsync(db, serverId, ct);
      if (!MapSliceStagingBudget.SameVersions(requestedInputs, currentInputs) ||
          !MapSliceStagingBudget.ConfirmedMatchesCurrent(info.InputVersions, currentInputs))
      {
        await tx.RollbackAsync(ct);
        continue;
      }

      var reference = await db.NodeMapSliceReferences.AsNoTracking()
        .SingleOrDefaultAsync(r => r.ServerId == serverId, ct);
      var changed = reference is null ||
        reference.Revision != (long)info.Revision ||
        !MapSliceStagingBudget.SameVersions(ParseInputVersions(reference.InputVersions), info.InputVersions);
      if (!changed)
      {
        await tx.CommitAsync(ct);
        return false;
      }
      await SaveMapSliceReferenceAsync(
        db, serverId, info, MapSliceStagingBudget.CanonicalJson(info.InputVersions), ct);
      await tx.CommitAsync(ct);
      return true;
    }
    return false;
  }

  private async Task<byte[]> DownloadMapSliceAsync(MapExecutableSliceInfo info, CancellationToken ct)
  {
    if (info.Length <= 0 || info.Length > int.MaxValue)
      throw new InvalidOperationException(
        $"Map slice for '{info.ServerId}' revision {info.Revision} has an unsupported length {info.Length}");
    using var reservation = _stagingBudget.Reserve(info.Length);
    using var buffer = new MemoryStream((int)info.Length);
    long offset = 0;
    await foreach (var part in mapSlices!.FetchAsync(info.ServerId, info.Revision, ct)
                     .WithCancellation(ct))
    {
      if (part.Data.Length > MaxChunkBytes)
        throw new InvalidOperationException(
          $"Map slice part for '{info.ServerId}' revision {info.Revision} exceeds {MaxChunkBytes} bytes");
      if (part.Offset != offset || part.TotalLength != info.Length)
        throw new InvalidOperationException(
          $"Map slice part for '{info.ServerId}' revision {info.Revision} is out of order");
      offset += part.Data.Length;
      if (offset > info.Length)
        throw new InvalidOperationException(
          $"Map slice bytes for '{info.ServerId}' revision {info.Revision} exceed the declared length");
      await buffer.WriteAsync(part.Data, ct);
    }
    if (offset != info.Length)
      throw new InvalidOperationException(
        $"Map slice bytes for '{info.ServerId}' revision {info.Revision} are truncated");
    var payload = buffer.ToArray();
    var sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    if (!string.Equals(sha256, info.Sha256, StringComparison.OrdinalIgnoreCase))
      throw new InvalidOperationException(
        $"Map slice hash for '{info.ServerId}' revision {info.Revision} does not match its descriptor");
    return payload;
  }

  private static void ValidateMapSliceInfo(string serverId, MapExecutableSliceInfo info)
  {
    if (!string.Equals(info.ServerId, serverId, StringComparison.Ordinal))
      throw new InvalidOperationException("Map slice descriptor addresses another node");
    if (info.Revision == 0 || info.Revision > long.MaxValue)
      throw new InvalidOperationException("Map slice revision is out of range");
    if (info.Length < 0)
      throw new InvalidOperationException("Map slice length is negative");
    if (info.Sha256.Length != 64 || info.Sha256.Any(c => !Uri.IsHexDigit(c)))
      throw new InvalidOperationException("Map slice descriptor has an invalid sha256");
  }

  private static async Task<(DbLinkMembership Membership, DbMediaServerNode Node)> RequireActiveScopeAsync(
    VmsCfgDbContext db, string serverId, CancellationToken ct)
  {
    var memberships = await db.LinkMemberships.AsNoTracking()
      .Where(m => m.MemberId == serverId && m.Active)
      .OrderBy(m => m.AuthorityId).ThenBy(m => m.MembershipId)
      .ToListAsync(ct);
    if (memberships.Count == 0)
      throw new InvalidOperationException($"Node '{serverId}' has no active link membership");
    if (memberships.Count > 1)
      throw new InvalidOperationException(
        $"Node '{serverId}' has more than one active link membership; the artifact scope is ambiguous");
    var membership = memberships[0];
    if (string.IsNullOrWhiteSpace(membership.RecipientPublicKey))
      throw new InvalidOperationException(
        $"Node '{serverId}' has no recipient public key in its active link membership");

    var node = await db.MediaServerNodes.AsNoTracking()
      .SingleOrDefaultAsync(n => n.ServerId == serverId, ct)
      ?? throw new InvalidOperationException($"Node '{serverId}' is not registered in the Site");
    if (!node.Active)
      throw new InvalidOperationException($"Node '{serverId}' is not active");
    return (membership, node);
  }

  private static async Task AcquireMapReferenceLockAsync(
    VmsCfgDbContext db, string serverId, CancellationToken ct)
  {
    var connection = (NpgsqlConnection)db.Database.GetDbConnection();
    var transaction = (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
    await using var command = new NpgsqlCommand(
      "SELECT pg_advisory_xact_lock(hashtext('node_map_slice_reference'), hashtext($1));",
      connection, transaction);
    command.Parameters.AddWithValue(serverId);
    await command.ExecuteNonQueryAsync(ct);
  }

  private static async Task SaveMapSliceReferenceAsync(
    VmsCfgDbContext db,
    string serverId,
    MapExecutableSliceInfo info,
    string canonicalInputVersions,
    CancellationToken ct)
  {
    var connection = (NpgsqlConnection)db.Database.GetDbConnection();
    var transaction = (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
    await using var command = new NpgsqlCommand("""
      INSERT INTO node_map_slice_reference (server_id, revision, input_versions)
      VALUES ($1, $2, $3::jsonb)
      ON CONFLICT (server_id) DO UPDATE SET
        revision = EXCLUDED.revision,
        input_versions = EXCLUDED.input_versions;
      """, connection, transaction);
    command.Parameters.AddWithValue(serverId);
    command.Parameters.AddWithValue((long)info.Revision);
    command.Parameters.AddWithValue(canonicalInputVersions);
    await command.ExecuteNonQueryAsync(ct);
  }

  private static IReadOnlyList<MapInputVersion> ParseInputVersions(string json)
  {
    if (string.IsNullOrWhiteSpace(json))
      return [];
    return JsonSerializer.Deserialize<List<MapInputVersion>>(json, MapInputJsonOptions) ?? [];
  }

  private async Task<NodeConfigArtifactInfo> EncryptAndSaveAsync(
    string serverId,
    NodeConfigArtifactContent content,
    DbLinkMembership membership,
    CancellationToken ct)
  {
    var plaintext = JsonSerializer.SerializeToUtf8Bytes(content, JsonOptions);
    var sha256 = Convert.ToHexString(SHA256.HashData(plaintext)).ToLowerInvariant();
    var associatedData = NodeConfigArtifactCipher.AssociatedData(
      membership.AuthorityId, membership.MembershipId, serverId, content.Generation,
      SchemaVersion, plaintext.LongLength, sha256);
    var envelope = NodeConfigArtifactCipher.Encrypt(
      plaintext, membership.RecipientPublicKey, associatedData);
    var descriptor = new NodeConfigArtifactInfo(
      membership.AuthorityId, membership.MembershipId, serverId, content.Generation,
      SchemaVersion, plaintext.LongLength, sha256,
      envelope.WrappedKey, envelope.Nonce, envelope.Ciphertext.LongLength);

    var saved = await SaveImmutableAsync(descriptor, envelope.Ciphertext, ct);
    logger.LogInformation(
      "Node config artifact prepared for '{ServerId}' generation {Generation} ({Length} bytes, sha256 {Sha256})",
      serverId, saved.Generation, saved.Length, saved.Sha256);
    return saved;
  }

  /// <summary>
  /// Reads the encrypted artifact and descriptors for an active membership. The ciphertext is
  /// returned unchanged; callers fetch it in bounded chunks and only the node can decrypt it.
  /// </summary>
  public async Task<NodeConfigArtifactDownload> OpenDownloadAsync(
    string authorityId, string membershipId, string serverId, long generation, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(authorityId) || string.IsNullOrWhiteSpace(membershipId) ||
        string.IsNullOrWhiteSpace(serverId) || generation < 0)
      throw new InvalidOperationException("artifact scope is incomplete");

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var active = await db.LinkMemberships.AsNoTracking().AnyAsync(
      m => m.AuthorityId == authorityId && m.MembershipId == membershipId &&
           m.MemberId == serverId && m.Active, ct);
    if (!active)
      throw new InvalidOperationException("link membership is not current and active");

    var row = await db.NodeConfigArtifacts.AsNoTracking().SingleOrDefaultAsync(
      a => a.AuthorityId == authorityId && a.MembershipId == membershipId &&
           a.ServerId == serverId && a.Generation == generation, ct)
      ?? throw new KeyNotFoundException(
        $"node config artifact for '{serverId}' generation {generation} does not exist");

    var descriptor = new NodeConfigArtifactInfo(
      row.AuthorityId, row.MembershipId, row.ServerId, row.Generation,
      row.SchemaVersion, row.Length, row.Sha256,
      row.WrappedKey, row.Nonce, row.Ciphertext.LongLength);
    return new NodeConfigArtifactDownload(descriptor, row.Ciphertext);
  }

  private async Task<NodeConfigArtifactInfo> SaveImmutableAsync(
    NodeConfigArtifactInfo descriptor, byte[] ciphertext, CancellationToken ct)
  {
    await using var connection = await dataSource.OpenConnectionAsync(ct);
    await using (var insert = new NpgsqlCommand("""
      INSERT INTO node_config_artifact (
        authority_id, membership_id, server_id, generation, schema_version,
        length, sha256, wrapped_key, nonce, ciphertext)
      VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
      ON CONFLICT (authority_id, membership_id, server_id, generation) DO NOTHING;
      """, connection))
    {
      insert.Parameters.AddWithValue(descriptor.AuthorityId);
      insert.Parameters.AddWithValue(descriptor.MembershipId);
      insert.Parameters.AddWithValue(descriptor.ServerId);
      insert.Parameters.AddWithValue(descriptor.Generation);
      insert.Parameters.AddWithValue(descriptor.SchemaVersion);
      insert.Parameters.AddWithValue(descriptor.Length);
      insert.Parameters.AddWithValue(descriptor.Sha256);
      insert.Parameters.AddWithValue(descriptor.WrappedKey);
      insert.Parameters.AddWithValue(descriptor.Nonce);
      insert.Parameters.AddWithValue(ciphertext);
      await insert.ExecuteNonQueryAsync(ct);
    }

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var existing = await db.NodeConfigArtifacts.AsNoTracking().SingleAsync(
      a => a.AuthorityId == descriptor.AuthorityId &&
           a.MembershipId == descriptor.MembershipId &&
           a.ServerId == descriptor.ServerId &&
           a.Generation == descriptor.Generation, ct);
    if (!string.Equals(existing.Sha256, descriptor.Sha256, StringComparison.Ordinal) ||
        existing.Length != descriptor.Length ||
        existing.SchemaVersion != descriptor.SchemaVersion)
    {
      throw new InvalidOperationException(
        $"node config artifact for '{descriptor.ServerId}' generation {descriptor.Generation} " +
        "already exists with different content");
    }
    return new NodeConfigArtifactInfo(
      existing.AuthorityId, existing.MembershipId, existing.ServerId, existing.Generation,
      existing.SchemaVersion, existing.Length, existing.Sha256,
      existing.WrappedKey, existing.Nonce, existing.Ciphertext.LongLength);
  }

  private async Task<NodeConfigArtifactContent> BuildContentAsync(
    VmsCfgDbContext db,
    string serverId,
    DbLinkMembership membership,
    DbMediaServerNode node,
    long generation,
    byte[]? mapPayload,
    CancellationToken ct)
  {
    MapSliceDocument? mapSliceDocument = null;
    if (mapPayload is not null)
    {
      try
      {
        mapSliceDocument = MapSliceCodec.Deserialize(mapPayload);
        MapSliceCodec.Validate(mapSliceDocument);
      }
      catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
      {
        // The Node rejects an invalid map slice when it applies the artifact; assembling the
        // local rules from a slice that does not decode would only add another failure here.
        mapSliceDocument = null;
      }
    }
    var cameraRows = await (
      from c in db.CameraSetups.AsNoTracking()
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      orderby c.CameraId
      select new { Setup = c, Device = d }).ToListAsync(ct);

    var localReactions = mapSliceDocument is null
      ? []
      : await LocalReactionCompiler.CompileAsync(
          db, cameraRows.Select(c => c.Setup.CameraId).ToList(), mapSliceDocument, ct);
    var placedInstances = await (
      from i in db.IntegrationInstances.AsNoTracking()
      join p in db.IntegrationInstancePlacements.AsNoTracking() on i.AppId equals p.AppId
      where p.DeploymentNode == serverId
      orderby i.IntegrationId, i.AppId
      select i).ToListAsync(ct);
    var placedAppIds = placedInstances.Select(i => i.AppId).Distinct(StringComparer.Ordinal).ToList();

    var placedDevices = placedAppIds.Count == 0
      ? []
      : await db.Devices.AsNoTracking()
          .Where(d => d.Status == ActiveStatus && d.Kind != CameraKind &&
                      d.InstanceAppId != null && placedAppIds.Contains(d.InstanceAppId))
          .OrderBy(d => d.Id).ToListAsync(ct);
    var devices = cameraRows.Select(x => x.Device)
      .Concat(placedDevices)
      .GroupBy(d => d.Id, StringComparer.Ordinal)
      .Select(g => g.First())
      .OrderBy(d => d.Id, StringComparer.Ordinal)
      .ToList();

    var configurableDeviceIds = devices.Where(d => d.Kind != CameraKind).Select(d => d.Id).ToList();
    var deviceConfigs = configurableDeviceIds.Count == 0
      ? []
      : await db.DeviceConfigs.AsNoTracking()
          .Where(c => configurableDeviceIds.Contains(c.DeviceId))
          .OrderBy(c => c.DeviceId).ToListAsync(ct);

    var streams = await (
      from s in db.CameraStreams.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on s.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      orderby s.CameraId, s.StreamName
      select s).ToListAsync(ct);

    var onvifFilters = await (
      from f in db.OnvifAlarmFilters.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on f.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      orderby f.CameraId, f.Id
      select f).ToListAsync(ct);

    var onvifSubscriptions = await (
      from s in db.OnvifEventSubscriptions.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on s.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      select s).ToListAsync(ct);

    var cameraStates = await (
      from s in db.CameraStates.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on s.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      select s).ToListAsync(ct);

    var parts = await (
      from p in db.DeviceSettings.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on p.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      orderby p.CameraId, p.Kind, p.Token
      select p).ToListAsync(ct);

    var watches = await (
      from w in db.AnalyticsWatches.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on w.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      select w).ToListAsync(ct);

    var calibrations = await (
      from p in db.PtzCalibrations.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on p.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      select p).ToListAsync(ct);

    var trackingPolicies = await (
      from p in db.PtzTrackingPolicies.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on p.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      select p).ToListAsync(ct);

    var bindings = await (
      from b in db.PtzSlaveBindings.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on b.SlaveCameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      select b).ToListAsync(ct);
    var slaveIds = bindings.Select(b => b.SlaveCameraId).ToList();
    var bindingPoints = slaveIds.Count == 0
      ? []
      : await db.PtzSlaveBindingPoints.AsNoTracking()
          .Where(p => slaveIds.Contains(p.SlaveCameraId))
          .OrderBy(p => p.SlaveCameraId).ThenBy(p => p.Ordinal)
          .ToListAsync(ct);

    var cameraSchedules = await (
      from a in db.CameraSchedules.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on a.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus
      orderby a.CameraId, a.ScheduleId
      select a).ToListAsync(ct);
    var scheduleIds = cameraSchedules.Select(a => a.ScheduleId).Distinct().ToList();
    var schedules = scheduleIds.Count == 0
      ? []
      : await db.RecordingSchedules.AsNoTracking()
          .Where(s => scheduleIds.Contains(s.Id))
          .Include(s => s.Windows)
          .OrderBy(s => s.Id)
          .ToListAsync(ct);

    var profileIds = streams
      .Select(s => s.RecordingProfileId)
      .Concat(streams.Select(s => s.OverrideProfileId))
      .Where(id => id.HasValue)
      .Select(id => id!.Value)
      .Distinct()
      .ToList();
    var profiles = await db.RecordingProfiles.AsNoTracking()
      .Where(p => p.IsBuiltin || profileIds.Contains(p.Id))
      .OrderBy(p => p.Id)
      .ToListAsync(ct);

    var storages = await db.Storages.AsNoTracking()
      .Where(s => s.OwnerServerId == serverId)
      .OrderBy(s => s.StorageId)
      .ToListAsync(ct);
    var cameraStorage = await (
      from a in db.CameraStorages.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on a.CameraId equals c.CameraId
      join d in db.Devices.AsNoTracking() on c.CameraId equals d.Id
      join s in db.Storages.AsNoTracking() on a.StorageId equals s.StorageId
      where c.ServerId == serverId && d.Kind == CameraKind && d.Status == ActiveStatus &&
            s.OwnerServerId == serverId
      orderby a.CameraId, a.Priority, a.StorageId
      select a).ToListAsync(ct);

    // MediaMTX catalog rows are included only for destinations this node actually needs: its
    // default and explicit camera overrides. Every selection must be allowed for this node.
    var neededMediaMtxIds = new HashSet<string>(StringComparer.Ordinal);
    var nodeDefaultMediaMtx = MediaMtxDestination.NonEmpty(node.MediaMtxServerId);
    if (nodeDefaultMediaMtx is not null)
      neededMediaMtxIds.Add(nodeDefaultMediaMtx);
    foreach (var camera in cameraRows)
    {
      var explicitId = MediaMtxDestination.NonEmpty(camera.Setup.MediaMtxServerId);
      if (explicitId is not null)
        neededMediaMtxIds.Add(explicitId);
    }
    var neededMediaMtx = neededMediaMtxIds.OrderBy(id => id, StringComparer.Ordinal).ToList();
    var mediaMtxRows = neededMediaMtx.Count == 0
      ? []
      : await db.MediaMtxServers.AsNoTracking()
          .Where(s => neededMediaMtx.Contains(s.Id))
          .OrderBy(s => s.Id).ToListAsync(ct);
    var mediaMtxById = mediaMtxRows.ToDictionary(s => s.Id, StringComparer.Ordinal);
    if (nodeDefaultMediaMtx is not null)
    {
      if (!mediaMtxById.TryGetValue(nodeDefaultMediaMtx, out var selected))
        throw new InvalidOperationException(
          $"Node '{serverId}' default MediaMTX server '{nodeDefaultMediaMtx}' does not exist");
      if (!MediaMtxDestination.IsAllowedForNode(selected.ServerId, serverId))
        throw new InvalidOperationException(
          $"Node '{serverId}' default MediaMTX server '{nodeDefaultMediaMtx}' belongs to node '{selected.ServerId}'");
    }
    foreach (var camera in cameraRows)
    {
      var explicitId = MediaMtxDestination.NonEmpty(camera.Setup.MediaMtxServerId);
      if (explicitId is null)
        continue;
      if (!mediaMtxById.TryGetValue(explicitId, out var selected))
        throw new InvalidOperationException(
          $"Camera '{camera.Setup.CameraId}' MediaMTX server '{explicitId}' does not exist");
      if (!MediaMtxDestination.IsAllowedForNode(selected.ServerId, serverId))
        throw new InvalidOperationException(
          $"Camera '{camera.Setup.CameraId}' MediaMTX server '{explicitId}' belongs to node '{selected.ServerId}'");
    }

    var integrationIds = placedInstances.Select(i => i.IntegrationId)
      .Concat(devices.Select(d => d.Integration))
      .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();
    var manifests = integrationIds.Count == 0
      ? []
      : await db.IntegrationManifests.AsNoTracking()
          .Where(m => integrationIds.Contains(m.IntegrationId))
          .OrderBy(m => m.IntegrationId).ToListAsync(ct);

    var streamsByCamera = streams.GroupBy(s => s.CameraId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
    var filtersByCamera = onvifFilters.GroupBy(f => f.CameraId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
    var subscriptionsByCamera = onvifSubscriptions.ToDictionary(s => s.CameraId, StringComparer.Ordinal);
    var statesByCamera = cameraStates.ToDictionary(s => s.CameraId, StringComparer.Ordinal);
    var watchByCamera = watches.ToDictionary(w => w.CameraId, StringComparer.Ordinal);
    var calibrationByCamera = calibrations.ToDictionary(c => c.CameraId, StringComparer.Ordinal);
    var policyByCamera = trackingPolicies.ToDictionary(p => p.CameraId, StringComparer.Ordinal);
    var bindingByCamera = bindings.ToDictionary(b => b.SlaveCameraId, StringComparer.Ordinal);
    var pointsByCamera = bindingPoints.GroupBy(p => p.SlaveCameraId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
    var schedulesByCamera = cameraSchedules.GroupBy(a => a.CameraId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.Select(a => a.ScheduleId.ToString()).OrderBy(id => id, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
    var storageByCamera = cameraStorage.GroupBy(a => a.CameraId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

    var cameras = cameraRows.Select(camera =>
    {
      var setup = camera.Setup;
      var explicitId = MediaMtxDestination.NonEmpty(setup.MediaMtxServerId);
      var effectiveId = MediaMtxDestination.ResolveEffectiveServerId(
        explicitId, nodeDefaultMediaMtx, id => mediaMtxById.ContainsKey(id));
      subscriptionsByCamera.TryGetValue(setup.CameraId, out var subscription);
      watchByCamera.TryGetValue(setup.CameraId, out var watch);
      calibrationByCamera.TryGetValue(setup.CameraId, out var calibration);
      policyByCamera.TryGetValue(setup.CameraId, out var policy);
      bindingByCamera.TryGetValue(setup.CameraId, out var binding);
      return new NodeConfigCamera
      {
        CameraId = setup.CameraId,
        ServerId = setup.ServerId,
        AssignmentRevision = (ulong)Math.Max(1, setup.AssignmentRevision),
        Name = setup.Name,
        CredUser = setup.CredUser,
        CredPass = setup.CredPass,
        OnvifIp = setup.OnvifIp,
        OnvifPort = setup.OnvifPort,
        OnvifXaddr = setup.OnvifXaddr,
        MediaMtxServerId = explicitId,
        EffectiveMediaMtxServerId = effectiveId,
        EdgeBackfillStream = setup.EdgeBackfillStream,
        RoiTranscode = setup.RoiTranscode,
        RoiDelayHours = setup.RoiDelayHours,
        RoiMinCoverage = setup.RoiMinCoverage,
        RoiMaxCoverage = setup.RoiMaxCoverage,
        OnvifMetadataDisabled = setup.OnvifMetadataDisabled,
        HasTelemetry = setup.HasTelemetry,
        GeoFromDevice = setup.GeoFromDevice,
        StoreTracks = setup.StoreTracks,
        Armed = statesByCamera.TryGetValue(setup.CameraId, out var state) && state.Armed,
        Streams = streamsByCamera.TryGetValue(setup.CameraId, out var cameraStreams)
          ? cameraStreams.Select(s => new NodeConfigCameraStream
          {
            StreamName = s.StreamName,
            ProfileToken = s.ProfileToken,
            Path = s.Path,
            WebRtc = s.WebRtc,
            RecordingProfileId = s.RecordingProfileId?.ToString(),
            OverrideProfileId = s.OverrideProfileId?.ToString(),
            OverrideRevision = (ulong)Math.Max(0, s.OverrideRevision),
            Disabled = s.Disabled,
            Recordable = s.Recordable,
            DeclaredWidth = s.DeclaredWidth,
            DeclaredHeight = s.DeclaredHeight,
          }).ToList()
          : [],
        OnvifFilters = filtersByCamera.TryGetValue(setup.CameraId, out var filters)
          ? filters.Select(f => new NodeConfigOnvifFilter
          {
            Id = f.Id.ToString(),
            FilterText = f.FilterText,
            TimeoutSeconds = f.TimeoutSeconds,
            TextFilter = f.TextFilter,
          }).ToList()
          : [],
        OnvifSubscription = subscription is null ? null : new NodeConfigOnvifSubscription
        {
          Subscribed = subscription.Subscribed,
          PollTimeoutSeconds = subscription.PollTimeoutSeconds,
          MessageLimit = subscription.MessageLimit,
        },
        ScheduleIds = schedulesByCamera.TryGetValue(setup.CameraId, out var assignedSchedules)
          ? assignedSchedules : [],
        StorageAssignments = storageByCamera.TryGetValue(setup.CameraId, out var assignedStorages)
          ? assignedStorages.Select(a => new NodeConfigCameraStorage
          {
            StorageId = a.StorageId,
            Priority = a.Priority,
          }).ToList()
          : [],
        Watch = watch is null ? null : new NodeConfigAnalyticsWatch
        {
          CameraId = watch.CameraId,
          StreamName = watch.StreamName,
          Enabled = watch.Enabled,
          Classes = watch.Classes,
          MinConfidence = watch.MinConfidence,
          SampleFps = watch.SampleFps,
          AttachDebugCrops = watch.AttachDebugCrops,
          TimeoutSeconds = watch.TimeoutSeconds,
          StoreEmbeddings = watch.StoreEmbeddings,
        },
        PtzCalibration = calibration is null ? null : new NodeConfigPtzCalibration
        {
          CameraId = calibration.CameraId,
          PanDx = calibration.PanDx,
          PanDy = calibration.PanDy,
          TiltDx = calibration.TiltDx,
          TiltDy = calibration.TiltDy,
          Confidence = calibration.Confidence,
          CalibratedAt = calibration.CalibratedAt,
          Method = calibration.Method,
        },
        PtzTrackingPolicy = policy is null ? null : new NodeConfigPtzTrackingPolicy
        {
          CameraId = policy.CameraId,
          Enabled = policy.Enabled,
          Kinds = policy.Kinds,
          Sources = policy.Sources,
          MasterCameraId = policy.MasterCameraId,
        },
        PtzSlaveBinding = binding is null ? null : new NodeConfigPtzSlaveBinding
        {
          SlaveCameraId = binding.SlaveCameraId,
          MasterCameraId = binding.MasterCameraId,
          Method = binding.Method,
          CalibratedAt = binding.CalibratedAt,
          Points = pointsByCamera.TryGetValue(binding.SlaveCameraId, out var points)
            ? points.Select(p => new NodeConfigPtzSlaveBindingPoint
            {
              Ordinal = p.Ordinal,
              MasterX = p.MasterX,
              MasterY = p.MasterY,
              Pan = p.Pan,
              Tilt = p.Tilt,
              PresetToken = p.PresetToken,
              PresetName = p.PresetName,
            }).ToList()
            : [],
        },
      };
    }).ToList();

    var activeStops = await db.CameraMoveOperations.AsNoTracking()
      .Where(m => m.Phase == CameraMovePhases.StoppingOld && m.FromServerId == serverId)
      .OrderBy(m => m.CameraId)
      .ToListAsync(ct);
    // Only cameras that still exist in the registry need a closed ownership fence; a purged
    // camera is covered by the device purge tombstone, and its id must not return to the slice.
    var closedIntervals = await (
      from i in db.CameraAssignmentIntervals.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on i.CameraId equals c.CameraId
      where i.ServerId == serverId && i.ToRevision != null
      select new { i.CameraId, i.ToRevision }).ToListAsync(ct);
    var closedFences = closedIntervals
      .GroupBy(i => i.CameraId, StringComparer.Ordinal)
      .Select(g => new NodeConfigAssignmentFence
      {
        CameraId = g.Key,
        AssignmentRevision = (ulong)g.Max(i => i.ToRevision ?? 0),
      })
      .OrderBy(f => f.CameraId, StringComparer.Ordinal)
      .ToList();

    // Purge barriers this Node is an owner of: a deleting device keeps its history barrier until
    // every node that owned its intervals or queues confirmed the stop. The Node writes a durable
    // tombstone before removing the device and reports its executors' confirmations back.
    var deletingDevices = await db.Devices.AsNoTracking()
      .Where(d => d.Status == "deleting")
      .Select(d => new { d.Id, d.Kind, d.Generation })
      .ToListAsync(ct);
    var deletingById = deletingDevices
      .Where(d => Guid.TryParse(d.Id, out _))
      .ToDictionary(d => Guid.Parse(d.Id));
    var purgeDeviceIds = deletingById.Keys.ToList();
    var purgeBarriers = purgeDeviceIds.Count == 0
      ? []
      : await db.DevicePurgeBarriers.AsNoTracking()
          .Where(b => purgeDeviceIds.Contains(b.DeviceId))
          .ToListAsync(ct);
    var purgeOwners = purgeBarriers.Count == 0
      ? []
      : await db.DevicePurgeOwners.AsNoTracking()
          .Where(o => purgeDeviceIds.Contains(o.DeviceId) && o.ServerId == serverId)
          .OrderBy(o => o.DeviceId).ThenBy(o => o.ExecutorId)
          .ToListAsync(ct);
    var purgeOwnersByDevice = purgeOwners
      .GroupBy(o => o.DeviceId)
      .ToDictionary(g => g.Key, g => g.ToList());
    var devicePurges = purgeBarriers
      .Where(b => purgeOwnersByDevice.ContainsKey(b.DeviceId))
      .OrderBy(b => b.DeviceId)
      .Select(b =>
      {
        var owners = purgeOwnersByDevice[b.DeviceId];
        return new NodeConfigDevicePurge
        {
          DeviceId = b.DeviceId.ToString("D"),
          Kind = b.Kind,
          ServerId = serverId,
          DeviceGeneration = b.DeviceGeneration.ToString("D"),
          AssignmentRevision = (ulong)Math.Max(0, owners.Max(o => o.AssignmentRevision)),
          RequiredExecutors = owners.Select(o => o.ExecutorId)
            .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList(),
        };
      })
      .ToList();

    var backupSettings = await db.NodeBackupSettings.AsNoTracking()
      .SingleOrDefaultAsync(s => s.ServerId == serverId, ct);

    return new NodeConfigArtifactContent
    {
      SchemaVersion = SchemaVersion,
      BackupSettings = new NodeConfigBackupSettings
      {
        Enabled = backupSettings?.Enabled ?? false,
        PeriodDays = backupSettings?.PeriodDays ?? 7,
        TargetPath = backupSettings?.TargetPath ?? string.Empty,
      },
      AuthorityId = membership.AuthorityId,
      MembershipId = membership.MembershipId,
      ServerId = serverId,
      Generation = generation,
      LocalReactions = localReactions,
      Node = new NodeConfigNode
      {
        ServerId = node.ServerId,
        FsId = node.FsId,
        OnvifId = node.OnvifId,
        LoggerId = node.LoggerId,
        RoiId = node.RoiId,
        AnalyticsId = node.AnalyticsId,
        Name = node.Name,
        Address = node.Address,
        MediaMtx = node.MediaMtx,
        MediaMtxServerId = nodeDefaultMediaMtx,
      },
      Devices = devices.Select(d => new NodeConfigDevice
      {
        Id = d.Id,
        Kind = d.Kind,
        Integration = d.Integration,
        Name = d.Name,
        Enabled = d.Enabled,
        Generation = d.Generation,
        ConfigRevision = d.ConfigRevision,
        InstanceAppId = d.InstanceAppId,
      }).ToList(),
      DeviceConfigs = deviceConfigs.Select(c => new NodeConfigDeviceConfig
      {
        DeviceId = c.DeviceId,
        SchemaVersion = c.SchemaVersion,
        Config = ParseJson(c.Config),
      }).ToList(),
      Cameras = cameras,
      Parts = parts.Select(p => new NodeConfigPart
      {
        CameraId = p.CameraId,
        Kind = p.Kind,
        Token = p.Token,
        Name = p.Name,
      }).ToList(),
      RecordingProfiles = profiles.Select(p => new NodeConfigRecordingProfile
      {
        Id = p.Id.ToString(),
        Name = p.Name,
        Mode = p.Mode,
        PreRecordSeconds = p.PreRecordSeconds,
        PostRecordSeconds = p.PostRecordSeconds,
        SegmentSeconds = p.SegmentSeconds,
        IsOverridePreset = p.IsOverridePreset,
        IsBuiltin = p.IsBuiltin,
      }).ToList(),
      RecordingSchedules = schedules.Select(s => new NodeConfigRecordingSchedule
      {
        Id = s.Id.ToString(),
        Name = s.Name,
        Timezone = s.Timezone,
        LeadInSeconds = s.LeadInSeconds,
        Windows = s.Windows.OrderBy(w => w.Id).Select(w => new NodeConfigRecordingScheduleWindow
        {
          Id = w.Id.ToString(),
          Kind = w.Kind,
          DayOfWeek = w.DayOfWeek,
          Date = w.DateValue?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
          StartSecond = w.StartSecond,
          EndSecond = w.EndSecond,
        }).ToList(),
      }).ToList(),
      Storages = storages.Select(s => new NodeConfigStorage
      {
        StorageId = s.StorageId,
        LocalStorageId = s.LocalStorageId,
        OwnerServerId = s.OwnerServerId,
        RootPath = s.RootPath,
        ReservedBytes = s.ReservedBytes,
        Disabled = s.Disabled,
      }).ToList(),
      MediaMtxServers = mediaMtxRows.Select(s => new NodeConfigMediaMtxServer
      {
        Id = s.Id,
        Name = s.Name,
        Host = s.Host,
        WebrtcHost = s.WebrtcHost,
        RtspPort = s.RtspPort,
        WebrtcPort = s.WebrtcPort,
        ApiPort = s.ApiPort,
        StunUrl = s.StunUrl,
        ServerId = s.ServerId,
        PublishUser = s.PublishUser,
        PublishPass = s.PublishPass,
        ReadUser = s.ReadUser,
        ReadPass = s.ReadPass,
        TranscodeHevc = s.TranscodeHevc,
        External = s.External,
        SharedAcrossSites = s.SharedAcrossSites,
        SitePrefix = s.SitePrefix,
      }).ToList(),
      IntegrationManifests = manifests.Select(m => new NodeConfigIntegrationManifest
      {
        IntegrationId = m.IntegrationId,
        ApiVersion = m.ApiVersion,
        Manifest = ParseJson(m.Manifest),
      }).ToList(),
      IntegrationInstances = placedInstances.Select(i => new NodeConfigIntegrationInstance
      {
        IntegrationId = i.IntegrationId,
        AppId = i.AppId,
        DisplayName = i.DisplayName,
        Config = string.IsNullOrWhiteSpace(i.Config) ? null : ParseJson(i.Config),
        DesiredState = i.DesiredState,
        ManagedBy = i.ManagedBy,
      }).ToList(),
      AssignmentStops = activeStops.Select(m => new NodeConfigAssignmentStop
      {
        MoveId = m.MoveId.ToString("D"),
        CameraId = m.CameraId,
        AssignmentRevision = (ulong)Math.Max(0, m.AssignmentRevision),
        RequiredExecutors = m.RequiredExecutors.ToList(),
      }).ToList(),
      AssignmentFences = closedFences,
      DevicePurges = devicePurges,
    };
  }

  private static JsonElement ParseJson(string json)
  {
    using var document = JsonDocument.Parse(json);
    return document.RootElement.Clone();
  }
}
