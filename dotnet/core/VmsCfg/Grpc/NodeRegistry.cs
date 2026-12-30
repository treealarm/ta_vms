using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Vms.Cfg;

namespace VmsCfg;

/// <summary>
/// The deployment's nodes (media_server_node) and whether a machine may join without an
/// administrator's password (deployment).
/// </summary>
/// <remarks>
/// Read from the database on every call, never cached: VmsCfg may run in several replicas, and a
/// copy in one of them would miss a node another enrolled. The table holds a handful of rows.
/// </remarks>
public sealed class NodeRegistry(
  IDbContextFactory<VmsCfgDbContext> dbFactory,
  CameraStorage storage,
  ILogger<NodeRegistry> logger,
  DeploymentProfile? profile = null)
{
  private DeploymentProfile Profile => profile ?? DeploymentProfile.FromEnvironment();

  // Set on the core of a deployment over several machines, where ../ta_install keeps its keys
  // (TaVmsHost core, scripts/distributed.sh core). Optional: on a single machine it is absent, and
  // there is nothing to enroll into.
  private static readonly string? DistributedDir =
    Environment.GetEnvironmentVariable("TAVMS_DISTRIBUTED_DIR") is { Length: > 0 } dir ? dir : null;

  private static readonly string? CoreAddress =
    Environment.GetEnvironmentVariable("CORE_ADDRESS") is { Length: > 0 } a ? a : null;

  // The same rule VmsCfg's registry enforces when it stores an instance definition: an app id that
  // can hold a Sentry token is one this deployment may run.
  private static readonly Regex AppIdPattern =
    new(@"\A[a-z][a-z0-9._-]*\z", RegexOptions.CultureInvariant);

  /// <summary>
  /// The nodes this machine's MEDIA_SERVER_PAIRS names: the media server, the VmsFs that owns its
  /// archive volume, the VmsOnvif that shares its camera subnet, the VmsLogger that can read its
  /// log files, and optionally the roitrc that can reach the same disk.
  /// </summary>
  /// <remarks>
  /// All of them are pinned to the same machine, so the entry is the node — there is no arrangement
  /// in which they can be picked independently. Parsed at startup so that a malformed value stops
  /// the process while someone is still watching it.
  /// </remarks>
  public static IReadOnlyList<(string ServerId, string FsId, string OnvifId, string LoggerId, string RoiId, string AnalyticsId)> ConfiguredPairs(DeploymentProfile? profile = null)
  {
    var raw = Environment.GetEnvironmentVariable("MEDIA_SERVER_PAIRS")
      ?? throw new InvalidOperationException("Required environment variable 'MEDIA_SERVER_PAIRS' is not set");
    var current = profile ?? DeploymentProfile.FromEnvironment();
    // Both manifest profiles start empty: a Site imports its pairs once (possibly none), a Node
    // takes its pair from the applied slice rather than from the local environment.
    return ParseConfiguredPairs(raw, allowEmpty: current.NewSiteProfile || current.NodeProfile);
  }

  internal static IReadOnlyList<(string ServerId, string FsId, string OnvifId, string LoggerId, string RoiId, string AnalyticsId)> ParseConfiguredPairs(string raw, bool allowEmpty = false)
  {
    var pairs = new List<(string, string, string, string, string, string)>();
    foreach (var entry in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
      // The fifth part is the ROI transcoder and the sixth the analytics instance; both are
      // optional — a node that does not re-compress or run analytics leaves them off (an empty
      // roi_id with an analytics_id is written as "...::vmsanalytics"). The first four are not:
      // an entry missing one of those leaves web_srv.Server with no instance to send PTZ to, or
      // none that can read that node's logs, and there is nothing sensible to guess.
      var parts = entry.Split(':', StringSplitOptions.TrimEntries);
      if (parts.Length is < 4 or > 6 || parts.Take(4).Any(string.IsNullOrEmpty))
        throw new InvalidOperationException(
          $"Invalid MEDIA_SERVER_PAIRS entry '{entry}': expected "
          + "'server_id:fs_id:onvif_id:logger_id' with optional ':roi_id' and ':analytics_id'");
      pairs.Add((
        parts[0], parts[1], parts[2], parts[3],
        parts.Length >= 5 ? parts[4] : string.Empty,
        parts.Length == 6 ? parts[5] : string.Empty));
    }

    if (pairs.Count == 0 && !allowEmpty)
      throw new InvalidOperationException(
        "MEDIA_SERVER_PAIRS must contain at least one 'server_id:fs_id:onvif_id:logger_id' entry");

    return pairs;
  }

  /// <summary>
  /// Legacy layout: writes MEDIA_SERVER_PAIRS into the table, at every start: its rows are marked
  /// configured, and a row the variable no longer names stops being configured, so that it can be
  /// removed.
  /// </summary>
  /// <remarks>Raw SQL for the upsert, which EF cannot express.</remarks>
  public static async Task SeedConfiguredAsync(NpgsqlConnection connection, CancellationToken ct)
  {
    var pairs = ConfiguredPairs();
    foreach (var (serverId, fsId, onvifId, loggerId, roiId, analyticsId) in pairs)
    {
      // A configured row is named by its server id, and a node enrolled over the network may have
      // that name already; the upsert below would fail on it with nothing but a constraint's name.
      await using (var taken = new NpgsqlCommand(
        "SELECT server_id FROM media_server_node WHERE name = $1 AND server_id <> $1;", connection))
      {
        taken.Parameters.AddWithValue(serverId);
        if (await taken.ExecuteScalarAsync(ct) is string other)
          throw new InvalidOperationException(
            $"MEDIA_SERVER_PAIRS names a server '{serverId}', and a node enrolled over the network ({other}) has "
            + "that name: take the entry out, start, and remove that node in Administration → Deployment first");
      }

      var existed = false;
      await using (var known = new NpgsqlCommand(
        "SELECT 1 FROM media_server_node WHERE server_id = $1;", connection))
      {
        known.Parameters.AddWithValue(serverId);
        existed = await known.ExecuteScalarAsync(ct) is not null;
      }

      await using var upsert = new NpgsqlCommand("""
        INSERT INTO media_server_node (server_id, fs_id, onvif_id, logger_id, roi_id, analytics_id, name, configured)
        VALUES ($1, $2, $3, $4, $5, $6, $1, true)
        ON CONFLICT (server_id) DO UPDATE SET
          fs_id = EXCLUDED.fs_id, onvif_id = EXCLUDED.onvif_id, logger_id = EXCLUDED.logger_id,
          roi_id = EXCLUDED.roi_id, analytics_id = EXCLUDED.analytics_id, configured = true;
        """, connection);
      upsert.Parameters.AddWithValue(serverId);
      upsert.Parameters.AddWithValue(fsId);
      upsert.Parameters.AddWithValue(onvifId);
      upsert.Parameters.AddWithValue(loggerId);
      upsert.Parameters.AddWithValue(roiId);
      upsert.Parameters.AddWithValue(analyticsId);
      await upsert.ExecuteNonQueryAsync(ct);

      // The first local join of a standalone/legacy installation proposes the seeded shared
      // MediaMTX as the node's default destination. It is a node choice stored explicitly, never
      // derived from media_mtx_server.server_id, and it runs once: a later administrator clearing
      // the default must not have it reappear at the next start.
      if (!existed)
      {
        await using var propose = new NpgsqlCommand("""
          UPDATE media_server_node
          SET media_mtx_server_id = (
            SELECT id FROM media_mtx_server
            WHERE server_id IS NULL
            ORDER BY (name = 'Default') DESC, name, id
            LIMIT 1)
          WHERE server_id = $1 AND media_mtx_server_id IS NULL;
          """, connection);
        propose.Parameters.AddWithValue(serverId);
        await propose.ExecuteNonQueryAsync(ct);
      }
    }

    await using var release = new NpgsqlCommand(
      "UPDATE media_server_node SET configured = false WHERE configured AND server_id <> ALL($1);", connection);
    release.Parameters.AddWithValue(pairs.Select(p => p.ServerId).ToArray());
    await release.ExecuteNonQueryAsync(ct);
  }

  /// <summary>Every row for the administration list, including inactive registrations.</summary>
  public async Task<List<DbMediaServerNode>> ListAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    return await db.MediaServerNodes.AsNoTracking()
      .OrderByDescending(n => n.Active).ThenByDescending(n => n.Configured).ThenBy(n => n.Name)
      .ToListAsync(ct);
  }

  /// <summary>The active rows: routing, fan-out and assignment checks use this selection only.</summary>
  public async Task<List<DbMediaServerNode>> ListActiveAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    return await db.MediaServerNodes.AsNoTracking()
      .Where(n => n.Active)
      .OrderByDescending(n => n.Configured).ThenBy(n => n.Name)
      .ToListAsync(ct);
  }

  public async Task<bool> IsKnownServerAsync(string serverId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    return await db.MediaServerNodes.AnyAsync(n => n.ServerId == serverId && n.Active, ct);
  }

  public async Task<Deployment> GetDeploymentAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var row = await db.Deployments.Where(d => d.Id == 1)
      .Select(d => new { d.EnrollmentOpen, d.SiteId })
      .SingleAsync(ct);
    var current = Profile;
    var deployment = new Deployment
    {
      Distributed = DistributedDir is not null,
      CoreAddress = CoreAddress ?? string.Empty,
      EnrollmentOpen = current.LegacyJoinAvailable && row.EnrollmentOpen,
      // A Node's local ta_cfg receives a random site_id from migration 0013; that UUID is local
      // only and does not certify a parent. The parent identity comes from membership, never
      // from this row.
      SiteId = current.NodeProfile ? string.Empty : row.SiteId.ToString(),
      LegacyJoin = current.LegacyJoinAvailable,
    };
    deployment.Roles.AddRange(current.Roles);
    return deployment;
  }

  /// <summary>
  /// A new Site has no legacy enrollment: close the database flag once so the stored state matches
  /// what <see cref="GetDeploymentAsync"/> reports, and never open it again.
  /// </summary>
  public async Task CloseLegacyEnrollmentForNewSiteAsync(CancellationToken ct)
  {
    if (!Profile.NewSiteProfile && !Profile.NodeProfile)
      return;
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var changed = await db.Deployments.Where(d => d.Id == 1 && d.EnrollmentOpen)
      .ExecuteUpdateAsync(s => s.SetProperty(d => d.EnrollmentOpen, false), ct);
    if (changed > 0)
      logger.LogInformation("Node enrollment is closed by default for a new Site profile");
  }

  /// <summary>
  /// New Site profile: imports MEDIA_SERVER_PAIRS into the registry once and never rewrites the
  /// rows afterwards. The imported rows are registered without admission (inactive): a configuration
  /// import is not membership, and plan 47h implements admission.
  /// </summary>
  /// <remarks>
  /// The marker and the rows are committed together, in the transaction of the migration run that
  /// called this (the migrator's session advisory lock is still held on <paramref name="connection"/>).
  /// The marker is written even when the environment names no pairs: the one-time import has then
  /// happened and its result is "nothing", so an ordinary restart, a restore of a backed-up Site, or
  /// a later change of MEDIA_SERVER_PAIRS cannot turn into an import.
  /// </remarks>
  public static async Task<int> ImportConfiguredOnceAsync(
    NpgsqlConnection connection, DeploymentProfile profile, CancellationToken ct)
  {
    var pairs = ConfiguredPairs(profile);

    // Built on the migrator's open connection, not through the pooled factory: the migrator's
    // session advisory lock lives on that connection, and a pooled context would reset the
    // connection on dispose when its lease ends.
    var options = new DbContextOptionsBuilder<VmsCfgDbContext>()
      .UseNpgsql(connection)
      .Options;
    await using var db = new VmsCfgDbContext(options);
    await using var tx = await db.Database.BeginTransactionAsync(ct);

    var deployment = await db.Deployments.SingleAsync(d => d.Id == 1, ct);
    if (deployment.PairsImported)
      return 0;

    var inserted = 0;
    foreach (var (serverId, fsId, onvifId, loggerId, roiId, analyticsId) in pairs)
    {
      // ON CONFLICT is the bulk upsert EF cannot express; it keeps the import idempotent if a row
      // with that server id was already stored for another reason.
      inserted += await db.Database.ExecuteSqlInterpolatedAsync($"""
        INSERT INTO media_server_node
          (server_id, fs_id, onvif_id, logger_id, roi_id, analytics_id, name, configured, active)
        VALUES ({serverId}, {fsId}, {onvifId}, {loggerId}, {roiId}, {analyticsId}, {serverId}, false, false)
        ON CONFLICT (server_id) DO NOTHING;
        """, ct);
    }

    deployment.PairsImported = true;
    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);
    return inserted;
  }

  /// <summary>
  /// Said at every start of a core while enrollment is open: meant for while the deployment is being
  /// set up, it hands the core's passwords to any machine that reaches its web, and is easy to forget.
  /// </summary>
  public async Task WarnIfEnrollmentOpenAsync(CancellationToken ct)
  {
    if (DistributedDir is not null && (await GetDeploymentAsync(ct)).EnrollmentOpen)
      logger.LogWarning("Node enrollment is open: any machine that reaches this core's web can join, and gets "
        + "its passwords. Close it in Administration → Deployment once every machine is in");
  }

  public async Task SetEnrollmentOpenAsync(bool open, CancellationToken ct)
  {
    if (!Profile.LegacyJoinAvailable)
      throw new RpcException(new Status(StatusCode.FailedPrecondition,
        "this installation profile has no legacy node enrollment: plan 47h provides the join protocol"));
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await db.Deployments.Where(d => d.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(d => d.EnrollmentOpen, open), ct);
    logger.LogInformation("Node enrollment {State}", open ? "opened: machines join without a password" : "closed: joining takes an administrator's password");
  }

  // The core's TLS certificate authority, which issues the node's certificate. A core made before
  // it had one gets it at its next `distributed.sh up`, or install of the core on Windows.
  private async Task<NodePackage.TlsAuthority> ReadTlsAuthorityAsync(CancellationToken ct)
  {
    var cert = Path.Combine(DistributedDir!, "tls", "ca.crt");
    var key = Path.Combine(DistributedDir!, "core", "tls-ca.key");
    if (!File.Exists(cert) || !File.Exists(key))
      throw new RpcException(new Status(StatusCode.FailedPrecondition,
        "this core has no TLS certificate authority yet: run 'distributed.sh up' on it, or install it again (Role=core)"));
    return new NodePackage.TlsAuthority(await File.ReadAllTextAsync(cert, ct), await File.ReadAllTextAsync(key, ct));
  }

  /// <summary>
  /// A Sentry token for one app id, signed with the key the core signs node packages with: what a
  /// sidecar of an administrator-defined instance needs, since no node package was ever made for it.
  /// </summary>
  /// <remarks>
  /// Tokens do not expire; the key in Sentry's JWKS is what revokes them. Only the core holds the
  /// key, so a node or a machine on its own refuses — the deployment tool asks its local web, which
  /// reaches this core through Dapr.
  /// </remarks>
  public async Task<string> IssueAppTokenAsync(string appId, CancellationToken ct)
  {
    if (!Profile.LegacyJoinAvailable)
      throw new RpcException(new Status(StatusCode.FailedPrecondition,
        "this installation profile does not issue legacy Sentry app tokens; plan 47h provides the join protocol"));
    if (DistributedDir is null)
      throw new RpcException(new Status(StatusCode.FailedPrecondition,
        "this is not the core of a deployment over several machines: there is no sidecar certificate authority"));
    if (!AppIdPattern.IsMatch(appId))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "app_id must match [a-z][a-z0-9._-]*"));

    using var key = ECDsa.Create();
    key.ImportFromPem(await File.ReadAllTextAsync(Path.Combine(DistributedDir, "core", "jwt.key"), ct));
    return NodePackage.Token(key, $"spiffe://public/ns/default/{appId}", DateTimeOffset.UtcNow);
  }

  /// <summary>
  /// Registers a node and makes its package. Asked again for a node already there — a machine
  /// installed over, or one that has a new address — it hands out a new package for it, moved to the
  /// address given, but only to an administrator.
  /// </summary>
  /// <param name="administrator">
  /// Whether an administrator asks: logged in to the web, or the web checked their password. Open
  /// enrollment lets anyone add a node, which shows in the list of nodes; a package for one already
  /// there would let anyone become it, unseen.
  /// </param>
  public async Task<(DbMediaServerNode Node, byte[] Package)> EnrollAsync(
    string name, string address, bool mediaMtx, bool administrator, CancellationToken ct)
  {
    if (!Profile.LegacyJoinAvailable)
      throw new RpcException(new Status(StatusCode.FailedPrecondition,
        "this installation profile has no legacy node package issuance; plan 47h provides the join protocol"));
    if (DistributedDir is null)
      throw new RpcException(new Status(StatusCode.FailedPrecondition,
        "this is not the core of a deployment over several machines (install it with Role=core)"));
    if (NodePackage.NameProblem(name) is { } nameProblem)
      throw new RpcException(new Status(StatusCode.InvalidArgument, nameProblem));
    if (NodePackage.AddressProblem(address) is { } addressProblem)
      throw new RpcException(new Status(StatusCode.InvalidArgument, addressProblem));

    var (serverId, fsId, onvifId, loggerId, analyticsId) = NodePackage.Pair(name);
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var existing = await db.MediaServerNodes.SingleOrDefaultAsync(n => n.ServerId == serverId || n.Name == name, ct);
    if (existing is { Configured: true })
      throw new RpcException(new Status(StatusCode.AlreadyExists,
        $"node '{name}' is listed in this core's configuration; it joined with a package before"));
    if (existing is not null && !administrator)
      throw new RpcException(new Status(StatusCode.PermissionDenied,
        $"there is a node '{name}' at {existing.Address} already: a new package for it takes an administrator's "
        + "user name and password, or choose another name"));

    // Made before anything is written: a core that cannot sign must not leave a node behind that
    // has no package.
    var package = NodePackage.Build(name, address,
      await File.ReadAllTextAsync(Path.Combine(DistributedDir, "core", "jwt.key"), ct),
      await ReadTlsAuthorityAsync(ct),
      await File.ReadAllTextAsync(Path.Combine(DistributedDir, "shared.env"), ct),
      Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
        .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? string.Empty, StringComparer.Ordinal),
      DateTimeOffset.UtcNow);

    var node = existing ?? db.MediaServerNodes.Add(new DbMediaServerNode
    {
      ServerId = serverId, FsId = fsId, OnvifId = onvifId, LoggerId = loggerId, AnalyticsId = analyticsId,
      Name = name, Address = address, EnrolledAt = DateTime.UtcNow,
    }).Entity;
    var from = node.Address;
    node.Address = address;
    node.AnalyticsId = analyticsId;
    node.MediaMtx = mediaMtx;
    await db.SaveChangesAsync(ct);

    if (mediaMtx)
    {
      var ownServerId = await EnsureMediaMtxAsync(node, from, ct);
      if (node.MediaMtxServerId is null && ownServerId is not null)
      {
        node.MediaMtxServerId = ownServerId;
        await db.SaveChangesAsync(ct);
      }
    }
    logger.LogInformation("Node '{Name}' ({ServerId}) at {Address} {How}", name, serverId, address,
      existing is null ? "enrolled"
        : from == address ? "enrolled again: a new package for it"
        : $"enrolled again, moved from {from}: a new package for it");
    return (node, package);
  }

  /// <summary>
  /// The node's own MediaMTX, so that its cameras' live video stays on it: the accounts of the
  /// shared one, every MediaMTX of a deployment using the core's, at the node's address. One the node
  /// has already moves with it from <paramref name="from"/>, its address before.
  /// </summary>
  private async Task<string?> EnsureMediaMtxAsync(DbMediaServerNode node, string from, CancellationToken ct)
  {
    var servers = await storage.ListMediaMtxServersAsync(ct);
    var own = servers.Where(s => s.ServerId == node.ServerId).ToList();
    foreach (var moved in own.Where(s => s.Host == from && from != node.Address))
    {
      moved.Host = node.Address;
      await storage.UpsertMediaMtxServerAsync(moved, ct);
    }
    if (own.Count > 0)
      return own[0].Id;
    var shared = servers.FirstOrDefault(s => string.IsNullOrEmpty(s.ServerId));
    if (shared is null)
    {
      logger.LogWarning("No shared MediaMTX to take accounts from: add node '{Name}''s in the web interface", node.Name);
      return null;
    }
    var created = new MediaMtxServer
    {
      Name = node.Name, Host = node.Address, ServerId = node.ServerId,
      RtspPort = shared.RtspPort, WebrtcPort = shared.WebrtcPort, ApiPort = shared.ApiPort, StunUrl = shared.StunUrl,
      PublishUser = shared.PublishUser, PublishPass = shared.PublishPass,
      ReadUser = shared.ReadUser, ReadPass = shared.ReadPass,
    };
    await storage.UpsertMediaMtxServerAsync(created, ct);
    return created.Id;
  }

  /// <summary>
  /// Sets or clears the node's default MediaMTX destination. The selected server must exist and
  /// be allowed on this node (shared in the Site or restricted to it); a missing or unavailable
  /// destination is never replaced automatically. Cameras on the node that inherit the default
  /// get their config revision moved in the same transaction; the returned ids are the addressed
  /// cameras the caller announces after commit.
  /// </summary>
  public async Task<IReadOnlyList<string>> SetMediaMtxServerAsync(
    string serverId, string? mediaMtxServerId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);

    var row = await db.MediaServerNodes.SingleOrDefaultAsync(n => n.ServerId == serverId, ct)
      ?? throw new RpcException(new Status(StatusCode.NotFound, $"there is no node '{serverId}'"));
    var requested = MediaMtxDestination.NonEmpty(mediaMtxServerId);
    string? nextId = null;
    if (requested is not null)
    {
      if (!Guid.TryParse(requested, out var parsed))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "media_mtx_server_id must be a UUID"));
      var server = await db.MediaMtxServers.AsNoTracking()
        .SingleOrDefaultAsync(s => s.Id == parsed.ToString(), ct)
        ?? throw new RpcException(new Status(
          StatusCode.FailedPrecondition, $"MediaMTX server '{requested}' does not exist"));
      if (!MediaMtxDestination.IsAllowedForNode(server.ServerId, serverId))
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition,
          $"MediaMTX server '{requested}' belongs to node '{server.ServerId}' and cannot be the default of node '{serverId}'"));
      nextId = server.Id;
    }

    if (string.Equals(MediaMtxDestination.NonEmpty(row.MediaMtxServerId), nextId, StringComparison.Ordinal))
    {
      await tx.CommitAsync(ct);
      return [];
    }

    row.MediaMtxServerId = nextId;
    await db.SaveChangesAsync(ct);

    // Bulk move the revisions of every camera inheriting the old default in the same transaction;
    // EF cannot express the joined update, hence the small raw statement.
    var affected = new List<string>();
    var connection = (NpgsqlConnection)db.Database.GetDbConnection();
    var transaction = (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
    await using (var bump = new NpgsqlCommand("""
      UPDATE device d
      SET config_revision = config_revision + 1
      FROM camera_setup cs
      WHERE d.id = cs.camera_id
        AND d.kind = 'camera'
        AND cs.server_id = $1
        AND cs.media_mtx_server_id IS NULL
      RETURNING d.id::text;
      """, connection, transaction))
    {
      bump.Parameters.AddWithValue(serverId);
      await using var reader = await bump.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
        affected.Add(reader.GetString(0));
    }
    await tx.CommitAsync(ct);

    affected.Sort(StringComparer.Ordinal);
    logger.LogInformation(
      "Node '{ServerId}' default MediaMTX set to '{MediaMtxServerId}' ({Cameras} inheriting cameras affected)",
      serverId, nextId ?? "(none)", affected.Count);
    return affected;
  }

  /// <summary>
  /// Takes a node out of the deployment, with its MediaMTX. Refused while cameras are on it: they
  /// would be left recording nowhere. Its credentials stay valid; revoking them needs a signing key
  /// per node.
  /// </summary>
  public async Task RemoveAsync(string serverId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var node = await db.MediaServerNodes.SingleOrDefaultAsync(n => n.ServerId == serverId, ct)
      ?? throw new RpcException(new Status(StatusCode.NotFound, $"there is no node '{serverId}'"));
    if (node.Configured)
      throw new RpcException(new Status(StatusCode.FailedPrecondition,
        $"'{serverId}' is listed in this core's configuration (MEDIA_SERVER_PAIRS) and cannot be removed here"));
    var cameras = await db.CameraSetups.CountAsync(c => c.ServerId == serverId, ct);
    if (cameras > 0)
      throw new RpcException(new Status(StatusCode.FailedPrecondition,
        $"{cameras} camera(s) are on '{serverId}': move them to another node or delete them first"));

    // Delete the node row first: its default MediaMTX points at a server row that is about to
    // go, and the RESTRICT foreign key must not block removing a node that has no cameras.
    db.MediaServerNodes.Remove(node);
    await db.SaveChangesAsync(ct);
    foreach (var mtx in (await storage.ListMediaMtxServersAsync(ct)).Where(s => s.ServerId == serverId))
      await storage.RemoveMediaMtxServerAsync(mtx.Id, ct);
    logger.LogInformation("Node '{Name}' ({ServerId}) removed", node.Name, serverId);
  }
}
