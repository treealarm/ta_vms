using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using web_srv.Types;

namespace VmsCfg;

public enum NodeConfigApplyOutcome
{
  Applied,
  AlreadyApplied,
  Stale,
}

public sealed record NodeConfigApplyReport(
  NodeConfigApplyOutcome Outcome,
  string ServerId,
  long Generation,
  string Sha256);

public sealed record NodeConfigApplyState(
  string Status,
  string Detail,
  string? ActiveServerId,
  long? ActiveGeneration,
  string? ActiveSha256,
  DateTime? AppliedAt);

/// <summary>
/// Applies verified, addressee-encrypted Site configuration artifacts on a Node's local ta_cfg.
/// Verification (addressee, schema, length/hash, local pair, complete references, timezone,
/// storage rights, secrets, map slice) happens before any write; application is serialized by an
/// advisory lock, rechecks the active link membership and generation under lock, stores the
/// immutable encrypted copy, materializes only declarative columns in one transaction and moves
/// the active pointer only when that transaction commits. A rejected artifact never replaces the
/// active copy.
/// </summary>
public sealed class NodeConfigApplyService(
  IDbContextFactory<VmsCfgDbContext> dbFactory,
  NpgsqlDataSource dataSource,
  ILogger<NodeConfigApplyService> logger,
  DeploymentProfile? profile = null,
  NodeConfigLocalIdentity? localIdentity = null,
  Func<string?>? privateKeyProvider = null,
  INodeStorageAccessProbe? storageProbe = null,
  ScheduleCache? scheduleCache = null,
  NodeConfigInvalidationDispatcher? invalidationDispatcher = null,
  NodeConfigProcessExporter? processExporter = null,
  TimeProvider? clock = null)
{
  public const int SchemaVersion = 1;
  public const string PrivateKeyFileEnv = "VMS_NODE_CONFIG_PRIVATE_KEY_FILE";
  // Local apply receives only artifacts the Node already bounded before staging; this cap keeps
  // a compromised caller from forcing an unbounded allocation in the local VmsCfg.
  public const long MaxArtifactCiphertextBytes = 64L * 1024 * 1024;
  private const int MaxDetailLength = 2000;

  private static readonly JsonSerializerOptions ArtifactJsonOptions = new()
  {
    PropertyNameCaseInsensitive = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
  };

  private readonly IDbContextFactory<VmsCfgDbContext> _dbFactory = dbFactory;
  private readonly NpgsqlDataSource _dataSource = dataSource;
  private readonly ILogger<NodeConfigApplyService> _logger = logger;
  private readonly DeploymentProfile? _profile = profile;
  private readonly NodeConfigLocalIdentity? _localIdentity = localIdentity;
  private readonly Func<string?>? _privateKeyProvider = privateKeyProvider;
  private readonly INodeStorageAccessProbe _storageProbe = storageProbe ?? new LocalNodeStorageAccessProbe();
  private readonly ScheduleCache? _scheduleCache = scheduleCache;
  private readonly NodeConfigInvalidationDispatcher? _invalidationDispatcher = invalidationDispatcher;
  private readonly NodeConfigProcessExporter? _processExporter = processExporter;
  private readonly TimeProvider _clock = clock ?? TimeProvider.System;
  private readonly Lock _verifiedCopyGate = new();
  private (long Generation, string Sha256)? _verifiedCopy;

  public Task<NodeConfigApplyReport> ApplyAsync(
    NodeConfigArtifactDownload artifact, CancellationToken ct) =>
    ApplyCoreAsync(artifact, sessionNumber: null, ct);

  /// <summary>
  /// Applies an artifact delivered by the local link session named by <paramref name="sessionNumber"/>.
  /// Under the apply lock the membership must still be active and the session must still be the
  /// accepted one, so a replaced or revoked session cannot commit. Zero is refused; the
  /// cancellation-token overload is for direct callers that carry no link session (tests).
  /// </summary>
  public Task<NodeConfigApplyReport> ApplyAsync(
    NodeConfigArtifactDownload artifact, ulong sessionNumber, CancellationToken ct) =>
    ApplyCoreAsync(
      artifact,
      sessionNumber == 0
        ? throw new NodeConfigApplyRejectedException("link session number is missing")
        : sessionNumber,
      ct);

  private async Task<NodeConfigApplyReport> ApplyCoreAsync(
    NodeConfigArtifactDownload artifact, ulong? sessionNumber, CancellationToken ct)
  {
    if (_profile is { NodeProfile: false })
      throw new InvalidOperationException(
        "node configuration can be applied only by a Node's local VmsCfg");
    if (artifact is null || artifact.Descriptor is null)
      throw new NodeConfigApplyRejectedException("artifact descriptor is missing");

    var descriptor = artifact.Descriptor;
    try
    {
      if (await IsWriteAdmissionReadOnlyAsync(ct))
        throw new NodeConfigApplyRejectedException(
          "node write admission is read-only after a restore; the operator must confirm " +
          "physical isolation of the previous executor and current assignments " +
          "(ta-install restore-admit --confirm-isolation --confirm-assignments)");
      var plaintext = DecryptVerified(descriptor, artifact.Ciphertext, out var identity);

      NodeConfigArtifactContent content;
      try
      {
        content = JsonSerializer.Deserialize<NodeConfigArtifactContent>(
            plaintext, ArtifactJsonOptions)
          ?? throw new NodeConfigApplyRejectedException("artifact payload is empty");
      }
      catch (JsonException ex)
      {
        throw new NodeConfigApplyRejectedException(
          $"artifact payload is not valid configuration JSON: {ex.Message}", ex);
      }

      await NodeConfigValidator.ValidateContentAsync(
        content, descriptor, identity, _storageProbe, ct);
      return await ApplyVerifiedAsync(artifact, content, sessionNumber, ct);
    }
    catch (NodeConfigApplyRejectedException ex)
    {
      await TryRecordFailureAsync(descriptor, ex.Message);
      throw;
    }
  }

  /// <summary>
  /// Shared artifact verification used by apply and startup inspection: descriptor validation,
  /// decryption with this Node's private key and the plaintext length/SHA-256 check. No local
  /// configuration tables are written, so a stored copy can be verified without materializing it.
  /// </summary>
  private byte[] DecryptVerified(
    NodeConfigArtifactInfo descriptor, byte[] ciphertext, out NodeConfigLocalIdentity identity)
  {
    identity = ResolveLocalIdentity();
    NodeConfigValidator.ValidateDescriptor(descriptor, identity, ciphertext);
    var privateKey = ResolvePrivateKey();
    var associatedData = NodeConfigArtifactCipher.AssociatedData(
      descriptor.AuthorityId, descriptor.MembershipId, descriptor.ServerId,
      descriptor.Generation, descriptor.SchemaVersion, descriptor.Length, descriptor.Sha256);
    byte[] plaintext;
    try
    {
      plaintext = NodeConfigArtifactCipher.Decrypt(
        descriptor.WrappedKey, descriptor.Nonce, ciphertext, associatedData, privateKey);
    }
    catch (Exception ex) when (ex is CryptographicException or InvalidOperationException or ArgumentException)
    {
      throw new NodeConfigApplyRejectedException(
        $"artifact cannot be decrypted for this node: {ex.Message}", ex);
    }
    if (plaintext.LongLength != descriptor.Length)
      throw new NodeConfigApplyRejectedException(
        $"decrypted artifact length {plaintext.LongLength} does not match descriptor {descriptor.Length}");
    var actualHash = Convert.ToHexString(SHA256.HashData(plaintext)).ToLowerInvariant();
    if (!string.Equals(actualHash, descriptor.Sha256, StringComparison.Ordinal))
      throw new NodeConfigApplyRejectedException(
        "decrypted artifact hash does not match its descriptor");
    return plaintext;
  }

  /// <summary>
  /// The Node's write admission is mandatory. A missing row (or an old schema without the table)
  /// is not a permission to write; only an explicit "admitted" row allows artifact apply.
  /// </summary>
  private async Task<bool> IsWriteAdmissionReadOnlyAsync(CancellationToken ct)
  {
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    if (!await db.Database.CanConnectAsync(ct)) return true;
    try
    {
      var state = await db.NodeWriteAdmissions.AsNoTracking()
        .Where(a => a.Id == 1).Select(a => a.State).SingleOrDefaultAsync(ct);
      return !string.Equals(state, "admitted", StringComparison.Ordinal);
    }
    catch (Exception ex) when (ex is InvalidOperationException or Npgsql.PostgresException)
    {
      return true;
    }
  }

  public async Task<NodeConfigApplyState> InspectAsync(CancellationToken ct)
  {
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    var state = await db.NodeConfigStates.SingleOrDefaultAsync(s => s.Id == 1, ct);
    if (state is null)
    {
      var unprovisioned = new NodeConfigApplyState(
        NodeConfigApplyStatuses.Unprovisioned, "no configuration copy has been applied", null, null, null, null);
      await SyncProcessExportAsync(ct);
      return unprovisioned;
    }

    if (state.ActiveGeneration is { } generation)
    {
      string? problem = null;
      if (string.IsNullOrWhiteSpace(state.ActiveServerId))
      {
        problem = "active server id is missing";
      }
      else
      {
        var copy = await db.NodeConfigCopies.AsNoTracking().SingleOrDefaultAsync(
          c => c.ServerId == state.ActiveServerId && c.Generation == generation, ct);
        if (copy is null)
          problem = $"active configuration copy generation {generation} is missing";
        else if (!string.Equals(copy.Sha256, state.ActiveSha256, StringComparison.Ordinal))
          problem = $"active configuration copy generation {generation} does not match its recorded hash";
        else
        {
          // The recorded SHA columns alone prove nothing about the stored bytes: verify the
          // saved descriptor and decrypt the saved ciphertext exactly as apply did, without
          // writing any materialized tables from a copy of unknown integrity. The verified
          // generation is remembered for this process so periodic state/gate reads do not
          // decrypt a large copy repeatedly; a restart verifies the bytes again.
          bool verified;
          lock (_verifiedCopyGate)
          {
            verified = _verifiedCopy is { } cached &&
              cached.Generation == generation &&
              string.Equals(cached.Sha256, copy.Sha256, StringComparison.Ordinal);
          }
          if (!verified)
          {
            try
            {
              var descriptor = new NodeConfigArtifactInfo(
                copy.AuthorityId, copy.MembershipId, copy.ServerId, copy.Generation,
                copy.SchemaVersion, copy.Length, copy.Sha256,
                copy.WrappedKey, copy.Nonce, copy.Ciphertext.LongLength);
              DecryptVerified(descriptor, copy.Ciphertext, out _);
              lock (_verifiedCopyGate)
                _verifiedCopy = (generation, copy.Sha256);
            }
            catch (NodeConfigApplyRejectedException ex)
            {
              problem = $"active configuration copy generation {generation} is corrupt: {ex.Message}";
              lock (_verifiedCopyGate)
                _verifiedCopy = null;
            }
          }
        }
      }
      if (problem is not null)
      {
        state.Status = NodeConfigApplyStatuses.Corrupt;
        state.Detail = Truncate(problem);
        await db.SaveChangesAsync(ct);
        lock (_verifiedCopyGate)
          _verifiedCopy = null;
      }
    }
    else if (state.Status == NodeConfigApplyStatuses.Applied)
    {
      state.Status = NodeConfigApplyStatuses.Corrupt;
      state.Detail = Truncate("active generation is missing");
      await db.SaveChangesAsync(ct);
    }

    var inspected = ToState(state);
    await SyncProcessExportAsync(ct);
    return inspected;
  }

  public async Task<NodeConfigApplyState> GetStateAsync(CancellationToken ct)
  {
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    var state = await db.NodeConfigStates.AsNoTracking().SingleOrDefaultAsync(s => s.Id == 1, ct);
    return state is null
      ? new NodeConfigApplyState(
        NodeConfigApplyStatuses.Unprovisioned, "no configuration copy has been applied", null, null, null, null)
      : ToState(state);
  }

  private async Task<NodeConfigApplyReport> ApplyVerifiedAsync(
    NodeConfigArtifactDownload artifact, NodeConfigArtifactContent content,
    ulong? sessionNumber, CancellationToken ct)
  {
    var descriptor = artifact.Descriptor;
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
    await AcquireApplyLockAsync(db, descriptor.ServerId, ct);
    await RequireActiveMembershipLockedAsync(db, descriptor, sessionNumber, ct);
    await LockStateRowAsync(db, ct);

    var state = await db.NodeConfigStates.SingleAsync(s => s.Id == 1, ct);
    var activeGeneration = state.ActiveGeneration;
    if (activeGeneration is not null &&
        !string.Equals(state.ActiveServerId, descriptor.ServerId, StringComparison.Ordinal))
    {
      throw new NodeConfigApplyRejectedException(
        $"node has an active configuration for server '{state.ActiveServerId}', " +
        $"not '{descriptor.ServerId}'");
    }
    if (activeGeneration is not null && descriptor.Generation < activeGeneration)
    {
      await tx.RollbackAsync(ct);
      return new NodeConfigApplyReport(
        NodeConfigApplyOutcome.Stale, descriptor.ServerId, descriptor.Generation, descriptor.Sha256);
    }
    if (activeGeneration == descriptor.Generation && activeGeneration is not null)
    {
      var activeCopy = await db.NodeConfigCopies.AsNoTracking().SingleOrDefaultAsync(
        c => c.ServerId == descriptor.ServerId && c.Generation == descriptor.Generation, ct);
      if (activeCopy is null || !CopyMatches(activeCopy, descriptor, artifact.Ciphertext))
        throw new NodeConfigApplyRejectedException(
          $"generation {descriptor.Generation} is already applied with different content");
      if (state.Detail.Length > 0 || state.Status != NodeConfigApplyStatuses.Applied)
      {
        state.Status = NodeConfigApplyStatuses.Applied;
        state.Detail = string.Empty;
        await db.SaveChangesAsync(ct);
      }
      await tx.CommitAsync(ct);
      RememberVerifiedCopy(descriptor);
      await AfterCommitAsync();
      return new NodeConfigApplyReport(
        NodeConfigApplyOutcome.AlreadyApplied, descriptor.ServerId, descriptor.Generation,
        descriptor.Sha256);
    }

    var existingCopy = await db.NodeConfigCopies.AsNoTracking().SingleOrDefaultAsync(
      c => c.ServerId == descriptor.ServerId && c.Generation == descriptor.Generation, ct);
    if (existingCopy is not null)
    {
      if (!CopyMatches(existingCopy, descriptor, artifact.Ciphertext))
        throw new NodeConfigApplyRejectedException(
          $"configuration copy for generation {descriptor.Generation} already exists with different content");
    }
    else
    {
      db.NodeConfigCopies.Add(new DbNodeConfigCopy
      {
        ServerId = descriptor.ServerId,
        Generation = descriptor.Generation,
        AuthorityId = descriptor.AuthorityId,
        MembershipId = descriptor.MembershipId,
        SchemaVersion = descriptor.SchemaVersion,
        Length = descriptor.Length,
        Sha256 = descriptor.Sha256,
        WrappedKey = descriptor.WrappedKey,
        Nonce = descriptor.Nonce,
        Ciphertext = artifact.Ciphertext,
      });
      await db.SaveChangesAsync(ct);
    }

    NodeConfigInvalidationPlan invalidation;
    try
    {
      invalidation = await NodeConfigMaterializer.MaterializeAsync(
        db, content, descriptor.ServerId, _clock.GetUtcNow().UtcDateTime, ct);
    }
    catch (DbUpdateException ex)
    {
      throw new NodeConfigApplyRejectedException(
        $"local configuration materialization failed: {ex.InnerException?.Message ?? ex.Message}", ex);
    }
    catch (NpgsqlException ex)
    {
      throw new NodeConfigApplyRejectedException(
        $"local configuration materialization failed: {ex.Message}", ex);
    }

    foreach (var signal in invalidation.Signals)
    {
      db.NodeConfigInvalidationJobs.Add(new DbNodeConfigInvalidationJob
      {
        Generation = descriptor.Generation,
        Kind = signal.Kind,
        Target = signal.Target,
        Payload = signal.PayloadJson,
        CreatedAt = DateTime.UtcNow,
      });
    }
    await db.SaveChangesAsync(ct);
    db.ChangeTracker.Clear();

    await VerifyStoragesBeforeCommitAsync(content, ct);

    await db.NodeConfigStates.Where(s => s.Id == 1).ExecuteUpdateAsync(setters => setters
      .SetProperty(s => s.Status, NodeConfigApplyStatuses.Applied)
      .SetProperty(s => s.Detail, string.Empty)
      .SetProperty(s => s.ActiveServerId, descriptor.ServerId)
      .SetProperty(s => s.ActiveGeneration, descriptor.Generation)
      .SetProperty(s => s.ActiveSha256, descriptor.Sha256)
      .SetProperty(s => s.AppliedAt, _clock.GetUtcNow().UtcDateTime), ct);
    await tx.CommitAsync(ct);
    RememberVerifiedCopy(descriptor);
    _logger.LogInformation(
      "Applied node configuration generation {Generation} for '{ServerId}' (sha256 {Sha256})",
      descriptor.Generation, descriptor.ServerId, descriptor.Sha256);
    await AfterCommitAsync();
    return new NodeConfigApplyReport(
      NodeConfigApplyOutcome.Applied, descriptor.ServerId, descriptor.Generation, descriptor.Sha256);
  }

  /// <summary>
  /// Rechecks storage paths under the apply lock immediately before committing: the configured
  /// base may have changed, a directory may have been replaced by a link or another volume, and
  /// an enabled volume may have gone away after validation. Any refusal rolls the pending
  /// transaction back and leaves the active slice untouched.
  /// </summary>
  private async Task VerifyStoragesBeforeCommitAsync(
    NodeConfigArtifactContent content, CancellationToken ct)
  {
    var storages = content.Storages ?? [];
    if (storages.Count == 0)
      return;
    var baseResolution = StorageRootPath.ResolveBase(StorageRootPath.ConfiguredBase());
    if (!baseResolution.Succeeded)
      throw new NodeConfigApplyRejectedException(
        $"storage roots cannot be verified before commit: {baseResolution.Error}");
    var canonicalRoots = new List<(string Id, string Root, string Canonical)>();
    foreach (var storage in storages)
    {
      var resolved = StorageRootPath.ResolveRoot(baseResolution.Path, storage.RootPath);
      if (!resolved.Succeeded)
        throw new NodeConfigApplyRejectedException(
          $"storage '{storage.StorageId}' root cannot be verified before commit: {resolved.Error}");
      foreach (var other in canonicalRoots)
      {
        if (StorageRootPath.PhysicalPathsOverlap(other.Canonical, resolved.Path))
          throw new NodeConfigApplyRejectedException(
            $"storage roots '{other.Root}' ('{other.Id}') and '{storage.RootPath}' " +
            $"('{storage.StorageId}') overlap before commit");
      }
      canonicalRoots.Add((storage.StorageId, storage.RootPath, resolved.Path));
    }
    foreach (var storage in storages)
      await _storageProbe.ValidateAsync(storage.RootPath, storage.Disabled, ct);
  }

  private async Task AfterCommitAsync()
  {
    // The configuration is durable; local cache refresh and signal delivery are best effort here
    // and the durable jobs stay pending for the background worker if anything below fails.
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    if (_scheduleCache is not null)
    {
      try
      {
        await _scheduleCache.ReloadAsync(timeout.Token);
      }
      catch (Exception ex)
      {
        _logger.LogWarning(
          ex, "Reloading the local schedule cache after node configuration apply failed");
      }
    }
    if (_invalidationDispatcher is not null)
    {
      try
      {
        await _invalidationDispatcher.DispatchPendingAsync(timeout.Token);
      }
      catch (Exception ex)
      {
        _logger.LogWarning(
          ex, "Delivering node configuration invalidation jobs failed; they stay pending for retry");
      }
    }
    await SyncProcessExportAsync(timeout.Token);
  }

  private async Task SyncProcessExportAsync(CancellationToken ct)
  {
    if (_processExporter is null) return;
    try
    {
      await _processExporter.SyncAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
    }
    catch (Exception ex)
    {
      _logger.LogWarning(ex, "Refreshing the local node process assignment export failed");
    }
  }

  private NodeConfigLocalIdentity ResolveLocalIdentity()
  {
    if (_localIdentity is not null)
      return _localIdentity;
    var raw = Environment.GetEnvironmentVariable("MEDIA_SERVER_PAIRS") ?? string.Empty;
    IReadOnlyList<(string ServerId, string FsId, string OnvifId, string LoggerId, string RoiId, string AnalyticsId)> pairs;
    try
    {
      pairs = NodeRegistry.ParseConfiguredPairs(raw, allowEmpty: true);
    }
    catch (InvalidOperationException ex)
    {
      throw new NodeConfigApplyRejectedException($"local node pair is invalid: {ex.Message}", ex);
    }
    if (pairs.Count != 1)
      throw new NodeConfigApplyRejectedException(
        "local MEDIA_SERVER_PAIRS must name exactly one node pair to apply a configuration slice");
    var pair = pairs[0];
    return new NodeConfigLocalIdentity(
      pair.ServerId, pair.FsId, pair.OnvifId, pair.LoggerId, pair.RoiId, pair.AnalyticsId);
  }

  private string ResolvePrivateKey()
  {
    if (_privateKeyProvider is not null)
    {
      var provided = _privateKeyProvider();
      if (string.IsNullOrWhiteSpace(provided))
        throw new NodeConfigApplyRejectedException("node configuration private key is not configured");
      return provided;
    }
    var path = Environment.GetEnvironmentVariable(PrivateKeyFileEnv);
    if (string.IsNullOrWhiteSpace(path))
      throw new NodeConfigApplyRejectedException(
        $"node configuration private key is not configured ({PrivateKeyFileEnv} is not set)");
    try
    {
      return File.ReadAllText(path);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      throw new NodeConfigApplyRejectedException(
        $"node configuration private key file '{path}' cannot be read: {ex.Message}", ex);
    }
  }

  private async Task TryRecordFailureAsync(NodeConfigArtifactInfo descriptor, string message)
  {
    try
    {
      await using var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None);
      var state = await db.NodeConfigStates.SingleOrDefaultAsync(s => s.Id == 1, CancellationToken.None);
      if (state is null)
      {
        state = new DbNodeConfigState();
        db.NodeConfigStates.Add(state);
      }
      var hasActive = state.ActiveServerId is not null &&
                      state.ActiveGeneration is not null &&
                      state.ActiveSha256 is not null;
      state.Status = hasActive && state.Status == NodeConfigApplyStatuses.Applied
        ? NodeConfigApplyStatuses.Applied
        : NodeConfigApplyStatuses.Corrupt;
      state.Detail = Truncate(message);
      await db.SaveChangesAsync(CancellationToken.None);
      _logger.LogWarning(
        "Rejected node configuration artifact for '{ServerId}' generation {Generation}: {Reason}",
        descriptor.ServerId, descriptor.Generation, message);
    }
    catch (Exception ex)
    {
      _logger.LogError(
        ex, "Could not record rejected node configuration artifact for '{ServerId}' generation {Generation}",
        descriptor.ServerId, descriptor.Generation);
    }
    await SyncProcessExportAsync(CancellationToken.None);
  }

  private void RememberVerifiedCopy(NodeConfigArtifactInfo descriptor)
  {
    lock (_verifiedCopyGate)
      _verifiedCopy = (descriptor.Generation, descriptor.Sha256);
  }

  private static bool CopyMatches(
    DbNodeConfigCopy copy, NodeConfigArtifactInfo descriptor, byte[] ciphertext) =>
    string.Equals(copy.AuthorityId, descriptor.AuthorityId, StringComparison.Ordinal) &&
    string.Equals(copy.MembershipId, descriptor.MembershipId, StringComparison.Ordinal) &&
    copy.SchemaVersion == descriptor.SchemaVersion &&
    copy.Length == descriptor.Length &&
    string.Equals(copy.Sha256, descriptor.Sha256, StringComparison.Ordinal) &&
    copy.WrappedKey.AsSpan().SequenceEqual(descriptor.WrappedKey) &&
    copy.Nonce.AsSpan().SequenceEqual(descriptor.Nonce) &&
    copy.Ciphertext.AsSpan().SequenceEqual(ciphertext);

  internal static async Task AcquireApplyLockAsync(
    VmsCfgDbContext db, string serverId, CancellationToken ct)
  {
    var connection = (NpgsqlConnection)db.Database.GetDbConnection();
    var transaction = (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
    await using var command = new NpgsqlCommand(
      "SELECT pg_advisory_xact_lock(hashtext('node_config_apply'), hashtext($1));",
      connection, transaction);
    command.Parameters.AddWithValue(serverId);
    await command.ExecuteNonQueryAsync(ct);
  }

  private static async Task RequireActiveMembershipLockedAsync(
    VmsCfgDbContext db, NodeConfigArtifactInfo descriptor, ulong? sessionNumber, CancellationToken ct)
  {
    if (sessionNumber is { } value && value > long.MaxValue)
      throw new NodeConfigApplyRejectedException("link session number is out of range");
    var connection = (NpgsqlConnection)db.Database.GetDbConnection();
    var transaction = (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
    await using var command = new NpgsqlCommand("""
      SELECT active, accepted_session_number FROM link_membership
      WHERE authority_id = $1 AND member_id = $2 AND membership_id = $3
      FOR SHARE;
      """, connection, transaction);
    command.Parameters.AddWithValue(descriptor.AuthorityId);
    command.Parameters.AddWithValue(descriptor.ServerId);
    command.Parameters.AddWithValue(descriptor.MembershipId);
    await using var reader = await command.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
      throw new NodeConfigApplyRejectedException(
        "link membership is not current for this artifact");
    var active = reader.GetBoolean(0);
    if (!active)
      throw new NodeConfigApplyRejectedException(
        "link membership is not active; the artifact cannot be applied");
    if (sessionNumber is { } expected)
    {
      var accepted = reader.GetInt64(1);
      if (accepted != (long)expected)
        throw new NodeConfigApplyRejectedException(
          "link session is no longer current for this membership; the artifact cannot be applied");
    }
  }

  private static async Task LockStateRowAsync(VmsCfgDbContext db, CancellationToken ct)
  {
    var connection = (NpgsqlConnection)db.Database.GetDbConnection();
    var transaction = (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
    await using var command = new NpgsqlCommand(
      "SELECT id FROM node_config_state WHERE id = 1 FOR UPDATE;", connection, transaction);
    if (await command.ExecuteScalarAsync(ct) is null)
      throw new NodeConfigApplyRejectedException("node configuration state row is missing");
  }

  private static NodeConfigApplyState ToState(DbNodeConfigState state) => new(
    state.Status, state.Detail, state.ActiveServerId, state.ActiveGeneration,
    state.ActiveSha256, state.AppliedAt);

  private static string Truncate(string message) =>
    message.Length <= MaxDetailLength ? message : message[..MaxDetailLength];
}
