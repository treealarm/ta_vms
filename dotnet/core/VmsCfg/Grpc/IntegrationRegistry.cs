using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Vms.Cfg;
using VmsIntegration.Manifest;

namespace VmsCfg;

// The only class that reads and writes the integration registry. CfgServiceImpl delegates here.
//
// The registry has two levels: a manifest belongs to the integration (one contract for every
// instance), an instance is one Dapr address serving its own devices. Replicas of one service
// share the app id and therefore one row; another app id is another instance, not a conflict.
public sealed class IntegrationRegistry(
  NpgsqlDataSource dataSource,
  IDbContextFactory<VmsCfgDbContext> dbContextFactory,
  ILogger<IntegrationRegistry> logger,
  DeploymentProfile? profile = null)
{
  // One transaction-level lock serialises every writer of the registry: registration, heartbeat
  // does not need it, and the built-in seed. Shares the key with EnsureBuiltinAsync so that a
  // seeding replica cannot overwrite a manifest an adapter is registering at the same moment.
  private const string RegistrationLockExpression =
    "hashtext('device_integration_registration')";

  private const string BuiltinIntegrationId = "onvif";
  private const string BuiltinManifestResource = "VmsCfg.Integrations.camera.manifest.json";

  // Three missed heartbeats at the SDK's 30-second interval.
  private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(90);

  // A label for the device tree, not a contract: bounded so that a broken client cannot write an
  // unbounded string into a row every list returns.
  private const int MaxDisplayNameLength = 128;

  private static readonly Regex IntegrationIdPattern =
    new(@"\A[a-z][a-z0-9_]*\z", RegexOptions.CultureInvariant);

  private static readonly Regex AppIdPattern =
    new(@"\A[a-z][a-z0-9._-]*\z", RegexOptions.CultureInvariant);

  public async Task<OperationStatus> RegisterAsync(
    RegisterIntegrationRequest request,
    string callerAppId,
    CancellationToken ct)
  {
    if (!string.Equals(request.AppId, callerAppId, StringComparison.Ordinal))
    {
      throw new RpcException(new Status(
        StatusCode.PermissionDenied,
        $"app_id '{request.AppId}' does not match the calling sidecar '{callerAppId}'"));
    }

    ValidateRegistrationFields(request);

    if (!ManifestParser.TryParse(request.ManifestJson, out var manifest, out var errors))
    {
      throw InvalidArgument($"manifest is invalid: {Describe(errors)}");
    }

    if (!string.Equals(manifest!.Integration.Id, request.IntegrationId, StringComparison.Ordinal))
    {
      throw InvalidArgument(
        $"manifest integration.id '{manifest.Integration.Id}' does not match " +
        $"'{request.IntegrationId}'");
    }

    if (manifest.Integration.ApiVersion != request.ApiVersion)
    {
      throw InvalidArgument(
        $"manifest api_version {manifest.Integration.ApiVersion} does not match " +
        $"{request.ApiVersion}");
    }

    var canonical = ManifestParser.ToCanonicalJson(manifest);

    if (profile is { NodeProfile: true })
      return await RegisterLocalObservationAsync(request, canonical, ct);

    await using var connection = await dataSource.OpenConnectionAsync(ct);
    await using var transaction = await connection.BeginTransactionAsync(ct);
    await AcquireRegistrationLockAsync(connection, transaction, ct);
    await IntegrationLocks.AcquireDeviceAssignmentAsync(
      connection, transaction, request.IntegrationId, ct);

    // app_id is unique across the registry, not just within the integration, and the upsert's
    // conflict target does not cover that index: without this check a row of another integration
    // would surface as a bare unique violation instead of the answer CreateInstance gives.
    await RejectForeignAppIdAsync(
      connection, transaction, request.IntegrationId, request.AppId, ct);

    var stored = await ReadManifestForUpdateAsync(
      connection, transaction, request.IntegrationId, ct);
    var hasInstances = await HasInstancesAsync(
      connection, transaction, request.IntegrationId, ct);

    if (stored is null)
    {
      await InsertManifestAsync(
        connection, transaction, request.IntegrationId, (int)request.ApiVersion, canonical, ct);
    }
    else if (!hasInstances)
    {
      // The built-in manifest is a placeholder until an adapter of that integration registers.
      if (stored.Value.ApiVersion != request.ApiVersion)
      {
        throw FailedPrecondition(
          $"integration '{request.IntegrationId}' is registered with api_version " +
          $"{stored.Value.ApiVersion}, not {request.ApiVersion}");
      }

      await ReplaceManifestAsync(
        connection, transaction, request.IntegrationId, (int)request.ApiVersion, canonical, ct);
    }
    else
    {
      if (stored.Value.ApiVersion != request.ApiVersion)
      {
        throw FailedPrecondition(
          $"integration '{request.IntegrationId}' is registered with api_version " +
          $"{stored.Value.ApiVersion}, not {request.ApiVersion}");
      }

      // jsonb does not preserve key order, so compare the canonical serialisation of both
      // documents rather than their text.
      var storedCanonical = CanonicalizeStored(stored.Value.Manifest, request.IntegrationId);
      if (!string.Equals(storedCanonical, canonical, StringComparison.Ordinal))
      {
        throw FailedPrecondition(
          $"integration '{request.IntegrationId}' is already registered with a different " +
          "manifest; one integration has one contract");
      }
    }

    await EnsureNoStateClassConflictAsync(
      connection, transaction, request.IntegrationId, manifest, ct);

    var previousVersion = await ReadInstanceVersionAsync(
      connection, transaction, request.IntegrationId, request.AppId, ct);
    await UpsertInstanceAsync(
      connection, transaction, request.IntegrationId, request.AppId, request.Version, ct);
    await AssignUnassignedDevicesAsync(
      connection, transaction, request.IntegrationId, request.AppId, ct);

    await transaction.CommitAsync(ct);

    if (previousVersion is null)
    {
      logger.LogInformation(
        "Integration instance {IntegrationId}/{AppId} registered, version {Version}",
        request.IntegrationId, request.AppId, request.Version);
    }
    else if (!string.Equals(previousVersion, request.Version, StringComparison.Ordinal))
    {
      logger.LogInformation(
        "Integration instance {IntegrationId}/{AppId} version changed {OldVersion} -> {NewVersion}",
        request.IntegrationId, request.AppId, previousVersion, request.Version);
    }

    return new OperationStatus
    {
      Success = true,
      Message = $"registered {request.IntegrationId}/{request.AppId}",
    };
  }

  // On a Node the registry is not the authority: the manifest and the assigned instance arrive
  // in the verified Site slice. Registration is therefore an observation of a configured adapter,
  // not a declaration: it records the build version and heartbeat only when the instance is
  // placed on this node and its manifest is still compatible. No manifest or instance is created
  // and no device is assigned here. A missing assignment answers NotFound so the adapter keeps
  // retrying while the Node is unprovisioned or the Site has not placed it yet; a manifest
  // conflict is a deployment error and stays FailedPrecondition.
  private async Task<OperationStatus> RegisterLocalObservationAsync(
    RegisterIntegrationRequest request, string canonical, CancellationToken ct)
  {
    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    var localServerId = await db.MediaServerNodes.AsNoTracking()
      .Where(n => n.Active)
      .OrderBy(n => n.ServerId)
      .Select(n => n.ServerId)
      .FirstOrDefaultAsync(ct);
    if (localServerId is null)
      throw new RpcException(new Status(
        StatusCode.NotFound, "this node has no applied configuration yet"));

    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    await NodeConfigApplyService.AcquireApplyLockAsync(db, localServerId, ct);

    var stored = await db.IntegrationManifests.AsNoTracking()
      .FirstOrDefaultAsync(m => m.IntegrationId == request.IntegrationId, ct);
    if (stored is null)
      throw new RpcException(new Status(
        StatusCode.NotFound,
        $"integration '{request.IntegrationId}' is not assigned to this node"));

    if (stored.ApiVersion != request.ApiVersion)
    {
      throw FailedPrecondition(
        $"integration '{request.IntegrationId}' is registered with api_version " +
        $"{stored.ApiVersion}, not {request.ApiVersion}");
    }

    // The applied slice carries the Site's built-in placeholder manifest until a real adapter
    // has registered there (47g); the placeholder differs from the adapter manifest only by its
    // core-owned builtin marker. Accept the adapter's own manifest against that placeholder, and
    // keep rejecting any other difference.
    var storedCanonical = CanonicalizeStored(
      stored.Manifest, request.IntegrationId, allowBuiltinPlaceholder: true);
    if (!string.Equals(storedCanonical, canonical, StringComparison.Ordinal))
    {
      throw FailedPrecondition(
        $"integration '{request.IntegrationId}' is already registered with a different " +
        "manifest; one integration has one contract");
    }

    var placed = await (
        from instance in db.IntegrationInstances.AsNoTracking()
        join placement in db.IntegrationInstancePlacements.AsNoTracking()
          on instance.AppId equals placement.AppId
        where instance.IntegrationId == request.IntegrationId
          && instance.AppId == request.AppId
          && placement.DeploymentNode == localServerId
        select instance.AppId).AnyAsync(ct);
    if (!placed)
      throw new RpcException(new Status(
        StatusCode.NotFound,
        $"integration instance '{request.IntegrationId}/{request.AppId}' is not assigned " +
        "to this node"));

    var now = DateTime.UtcNow;
    var updated = await db.IntegrationInstances
      .Where(i => i.IntegrationId == request.IntegrationId && i.AppId == request.AppId)
      .ExecuteUpdateAsync(s => s
        .SetProperty(i => i.Version, request.Version)
        .SetProperty(i => i.LastSeenAt, now), ct);
    if (updated == 0)
      throw new RpcException(new Status(
        StatusCode.NotFound,
        $"integration instance '{request.IntegrationId}/{request.AppId}' is not assigned " +
        "to this node"));

    var observation = await db.IntegrationObservations
      .FirstOrDefaultAsync(o => o.ServerId == localServerId && o.AppId == request.AppId, ct);
    if (observation is null)
    {
      db.IntegrationObservations.Add(new DbIntegrationObservation
      {
        ServerId = localServerId,
        IntegrationId = request.IntegrationId,
        AppId = request.AppId,
        ApiVersion = (int)request.ApiVersion,
        Version = request.Version,
        Manifest = canonical,
        RegisteredAt = now,
        LastSeenAt = now,
      });
    }
    else
    {
      observation.IntegrationId = request.IntegrationId;
      observation.ApiVersion = (int)request.ApiVersion;
      observation.Version = request.Version;
      observation.Manifest = canonical;
      observation.RegisteredAt = now;
      observation.LastSeenAt = now;
    }
    await db.SaveChangesAsync(ct);

    await transaction.CommitAsync(ct);

    logger.LogInformation(
      "Integration instance {IntegrationId}/{AppId} observed on this Node, version {Version}",
      request.IntegrationId, request.AppId, request.Version);

    return new OperationStatus
    {
      Success = true,
      Message = $"observed {request.IntegrationId}/{request.AppId}",
    };
  }

  /// <summary>
  /// Verified Node observation ingress: records registration/manifest/heartbeat facts for instances
  /// already defined and placed on the named Node. It never creates a manifest, instance or device
  /// assignment and never changes the declared configuration.
  /// </summary>
  public async Task<OperationStatus> ReportObservationAsync(
    string serverId, IEnumerable<IntegrationObservation> observations, CancellationToken ct)
  {
    var server = (serverId ?? string.Empty).Trim();
    if (server.Length == 0)
      throw InvalidArgument("server_id is required");

    var list = observations.ToList();
    if (list.Count == 0)
      return new OperationStatus { Success = true, Message = "no observations" };

    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    var nodeActive = await db.MediaServerNodes.AsNoTracking()
      .AnyAsync(n => n.ServerId == server && n.Active, ct);
    if (!nodeActive)
      throw FailedPrecondition($"node '{server}' is not an active deployment node");

    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    await AcquireRegistrationLockAsync(db, ct);

    foreach (var observation in list)
    {
      ValidateObservation(observation);
      var canonical = ManifestParser.ToCanonicalJson(
        ParseManifestOrThrow(observation.ManifestJson, observation.IntegrationId));
      var stored = await db.IntegrationManifests.AsNoTracking()
        .FirstOrDefaultAsync(m => m.IntegrationId == observation.IntegrationId, ct);
      if (stored is null)
        throw FailedPrecondition(
          $"integration '{observation.IntegrationId}' is not registered on the Site");
      if (stored.ApiVersion != (int)observation.ApiVersion)
        throw FailedPrecondition(
          $"integration '{observation.IntegrationId}' is registered with api_version " +
          $"{stored.ApiVersion}, not {observation.ApiVersion}");
      var storedCanonical = CanonicalizeStored(
        stored.Manifest, observation.IntegrationId, allowBuiltinPlaceholder: true);
      if (!string.Equals(storedCanonical, canonical, StringComparison.Ordinal))
        throw FailedPrecondition(
          $"integration '{observation.IntegrationId}' manifest observation does not match " +
          "the Site's declared manifest");

      // Only an instance already placed on this node may be observed; device assignment stays
      // entirely on the Site.
      var placed = await db.IntegrationInstances
        .FirstOrDefaultAsync(i =>
          i.IntegrationId == observation.IntegrationId && i.AppId == observation.AppId, ct);
      var isPlaced = placed is not null && await db.IntegrationInstancePlacements.AsNoTracking()
        .AnyAsync(p => p.AppId == observation.AppId && p.DeploymentNode == server, ct);
      if (!isPlaced)
        throw new RpcException(new Status(
          StatusCode.NotFound,
          $"integration instance '{observation.IntegrationId}/{observation.AppId}' is not " +
          $"assigned to node '{server}'"));

      var lastSeen = observation.LastSeenAt?.ToDateTime() ?? DateTime.UtcNow;
      var registered = observation.RegisteredAt?.ToDateTime() ?? lastSeen;
      placed!.Version = observation.Version;
      placed.LastSeenAt = lastSeen;

      var row = await db.IntegrationObservations
        .FirstOrDefaultAsync(o => o.ServerId == server && o.AppId == observation.AppId, ct);
      var manifestJson = canonical;
      if (row is null)
      {
        db.IntegrationObservations.Add(new DbIntegrationObservation
        {
          ServerId = server,
          IntegrationId = observation.IntegrationId,
          AppId = observation.AppId,
          ApiVersion = (int)observation.ApiVersion,
          Version = observation.Version,
          Manifest = manifestJson,
          RegisteredAt = registered,
          LastSeenAt = lastSeen,
        });
      }
      else
      {
        row.IntegrationId = observation.IntegrationId;
        row.ApiVersion = (int)observation.ApiVersion;
        row.Version = observation.Version;
        row.Manifest = manifestJson;
        row.RegisteredAt = registered;
        row.LastSeenAt = lastSeen;
      }
    }

    await db.SaveChangesAsync(ct);
    await transaction.CommitAsync(ct);
    return new OperationStatus { Success = true, Message = $"recorded {list.Count} observations" };
  }

  public async Task<ListIntegrationObservationsResponse> ListObservationsAsync(
    string serverId, CancellationToken ct)
  {
    var server = (serverId ?? string.Empty).Trim();
    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    var rows = await db.IntegrationObservations.AsNoTracking()
      .Where(o => server.Length == 0 || o.ServerId == server)
      .OrderBy(o => o.ServerId)
      .ThenBy(o => o.AppId)
      .ToListAsync(ct);
    var response = new ListIntegrationObservationsResponse();
    foreach (var row in rows)
    {
      response.Observations.Add(new IntegrationObservation
      {
        IntegrationId = row.IntegrationId,
        AppId = row.AppId,
        ApiVersion = (uint)row.ApiVersion,
        Version = row.Version,
        ManifestJson = row.Manifest,
        RegisteredAt = ToTimestamp(row.RegisteredAt),
        LastSeenAt = ToTimestamp(row.LastSeenAt),
      });
    }
    return response;
  }

  private static void ValidateObservation(IntegrationObservation observation)
  {
    if (string.IsNullOrEmpty(observation.IntegrationId) ||
        !IntegrationIdPattern.IsMatch(observation.IntegrationId))
      throw InvalidArgument("integration_id must match [a-z][a-z0-9_]*");
    if (string.IsNullOrEmpty(observation.AppId) || !AppIdPattern.IsMatch(observation.AppId))
      throw InvalidArgument("app_id must match [a-z][a-z0-9._-]*");
    if (string.IsNullOrEmpty(observation.Version) ||
        observation.Version.Length > ManifestLimits.MaxVersionLength)
      throw InvalidArgument(
        $"version must be non-empty and at most {ManifestLimits.MaxVersionLength} characters");
    if (observation.ApiVersion != ManifestLimits.SupportedApiVersion)
      throw InvalidArgument(
        $"api_version {observation.ApiVersion} is not supported; this Core serves " +
        $"{ManifestLimits.SupportedApiVersion}");
  }

  private static ManifestDocument ParseManifestOrThrow(string manifestJson, string integrationId)
  {
    if (!ManifestParser.TryParse(manifestJson, out var manifest, out var errors))
      throw InvalidArgument($"manifest is invalid: {Describe(errors)}");
    if (!string.Equals(manifest!.Integration.Id, integrationId, StringComparison.Ordinal))
      throw InvalidArgument(
        $"manifest integration.id '{manifest.Integration.Id}' does not match '{integrationId}'");
    return manifest;
  }

  public async Task<OperationStatus> HeartbeatAsync(
    IntegrationHeartbeat request,
    string callerAppId,
    CancellationToken ct)
  {
    if (!string.Equals(request.AppId, callerAppId, StringComparison.Ordinal))
    {
      throw new RpcException(new Status(
        StatusCode.PermissionDenied,
        $"app_id '{request.AppId}' does not match the calling sidecar '{callerAppId}'"));
    }

    var now = DateTime.UtcNow;
    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    var updated = await db.IntegrationInstances
      .Where(i => i.IntegrationId == request.IntegrationId && i.AppId == request.AppId)
      .ExecuteUpdateAsync(s => s.SetProperty(i => i.LastSeenAt, now), ct);

    if (updated == 0)
    {
      // The instance was never registered, or VmsCfg lost the row; the SDK registers again.
      throw new RpcException(new Status(
        StatusCode.NotFound,
        $"integration instance '{request.IntegrationId}/{request.AppId}' is not registered"));
    }

    if (profile is { NodeProfile: true })
    {
      var localServerId = await db.MediaServerNodes.AsNoTracking()
        .Where(n => n.Active)
        .OrderBy(n => n.ServerId)
        .Select(n => n.ServerId)
        .FirstOrDefaultAsync(ct);
      if (localServerId is not null)
      {
        await db.IntegrationObservations
          .Where(o => o.ServerId == localServerId && o.AppId == request.AppId)
          .ExecuteUpdateAsync(s => s.SetProperty(o => o.LastSeenAt, now), ct);
      }
    }

    return new OperationStatus { Success = true };
  }

  public async Task<ListDeviceKindsResponse> ListKindsAsync(
    string integrationFilter,
    CancellationToken ct)
  {
    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    var query = db.IntegrationManifests.AsNoTracking().AsQueryable();
    if (!string.IsNullOrEmpty(integrationFilter))
    {
      query = query.Where(m => m.IntegrationId == integrationFilter);
    }

    var rows = await query.OrderBy(m => m.IntegrationId).ToListAsync(ct);
    var response = new ListDeviceKindsResponse();

    foreach (var row in rows)
    {
      if (!ManifestParser.TryParse(row.Manifest, out var manifest, out var errors))
      {
        logger.LogWarning(
          "Stored manifest of integration '{IntegrationId}' is invalid and is skipped: {Errors}",
          row.IntegrationId, Describe(errors));
        continue;
      }

      foreach (var kind in manifest!.Kinds.OrderBy(k => k.Kind, StringComparer.Ordinal))
      {
        response.Kinds.Add(ToDescriptor(row.IntegrationId, kind));
      }
    }

    return response;
  }

  public async Task<ListIntegrationsResponse> ListIntegrationsAsync(CancellationToken ct)
  {
    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    var manifests = await db.IntegrationManifests.AsNoTracking()
      .OrderBy(m => m.IntegrationId)
      .ToListAsync(ct);
    var instances = await db.IntegrationInstances.AsNoTracking().ToListAsync(ct);
    var now = DateTime.UtcNow;
    var response = new ListIntegrationsResponse();

    foreach (var row in manifests)
    {
      var own = instances
        .Where(i => string.Equals(i.IntegrationId, row.IntegrationId, StringComparison.Ordinal))
        .ToList();
      var fresh = own.Count(i => IsFresh(i.LastSeenAt, now));
      var parsed = ManifestParser.TryParse(row.Manifest, out var manifest, out var errors);

      var summary = new IntegrationSummary
      {
        IntegrationId = row.IntegrationId,
        ApiVersion = (uint)row.ApiVersion,
        Instances = (uint)own.Count,
        AvailableInstances = (uint)fresh,
        Available = fresh > 0,
        // Declared by the manifest, not inferred from the instance count: a regular integration
        // that has not registered an instance yet is unavailable, not built-in.
        Builtin = parsed && manifest!.Integration.Builtin,
        TitleKey = parsed ? manifest!.Integration.TitleKey ?? string.Empty : string.Empty,
      };

      if (parsed)
      {
        summary.InstanceFields.AddRange(
          manifest!.Integration.Instance.Config.Select(ToFieldDescriptor));
      }

      var lastSeen = own.Max(i => i.LastSeenAt);
      if (lastSeen is { } seen)
      {
        summary.LastSeenAt = ToTimestamp(seen);
      }

      summary.Versions.AddRange(
        own.Select(i => i.Version)
          .OfType<string>()
          .Distinct(StringComparer.Ordinal)
          .Order(StringComparer.Ordinal));

      if (parsed)
      {
        foreach (var kind in manifest!.Kinds.OrderBy(k => k.Kind, StringComparer.Ordinal))
        {
          summary.Kinds.Add(ToDescriptor(row.IntegrationId, kind));
        }
      }
      else
      {
        logger.LogWarning(
          "Stored manifest of integration '{IntegrationId}' is invalid: {Errors}",
          row.IntegrationId, Describe(errors));
      }

      response.Integrations.Add(summary);
    }

    return response;
  }

  public async Task<ListIntegrationInstancesResponse> ListIntegrationInstancesAsync(
    string integrationId, CancellationToken ct)
  {
    await using (var db = await dbContextFactory.CreateDbContextAsync(ct))
    {
      var exists = await db.IntegrationManifests.AsNoTracking()
        .AnyAsync(m => m.IntegrationId == integrationId, ct);
      if (!exists)
      {
        throw new RpcException(new Status(
          StatusCode.NotFound, $"no integration '{integrationId}' is registered"));
      }
    }

    var rows = await ListInstancesAsync(integrationId, ct);
    var placements = await ListPlacementsAsync(rows.Select(r => r.AppId).ToList(), ct);
    var now = DateTime.UtcNow;
    var response = new ListIntegrationInstancesResponse();
    response.Instances.AddRange(rows.Select(row =>
      ToInstanceProto(row, placements.GetValueOrDefault(row.AppId), now)));

    return response;
  }

  /// <summary>
  /// Defines an instance by hand. A row already registered under this app id is adopted rather than
  /// duplicated: the process keeps running, and the administrator gains the right to edit it.
  /// </summary>
  public async Task<IntegrationInstance> CreateInstanceAsync(
    CreateIntegrationInstanceRequest request,
    CancellationToken ct)
  {
    if (string.IsNullOrEmpty(request.IntegrationId)
        || !IntegrationIdPattern.IsMatch(request.IntegrationId))
      throw InvalidArgument("integration_id must match [a-z][a-z0-9_]*");

    if (string.IsNullOrEmpty(request.AppId) || !AppIdPattern.IsMatch(request.AppId))
      throw InvalidArgument("app_id must match [a-z][a-z0-9._-]*");

    var manifest = await ReadManifestAsync(request.IntegrationId, ct);
    // The camera declares itself builtin: its instances are the deployment's nodes, and creating
    // one here would be a second truth about the same machine.
    if (manifest.Integration.Builtin)
      throw FailedPrecondition(
        $"integration '{request.IntegrationId}' is built-in; its instances are projected from nodes");

    var displayName = NormalizeDisplayName(
      string.IsNullOrEmpty(request.DisplayName) ? request.AppId : request.DisplayName);
    var config = NormalizeInstanceConfig(manifest, request.ConfigJson);

    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    await AcquireRegistrationLockAsync(db, ct);

    if (!string.IsNullOrEmpty(request.PlacementNode))
      await RequireKnownNodeAsync(db, request.PlacementNode, ct);

    var existing = await db.IntegrationInstances
      .FirstOrDefaultAsync(i => i.AppId == request.AppId, ct);

    if (existing is null)
    {
      existing = new DbIntegrationInstance
      {
        IntegrationId = request.IntegrationId,
        AppId = request.AppId,
        DisplayName = displayName,
        Config = config,
        DesiredState = DbIntegrationInstance.DesiredRunning,
        ManagedBy = DbIntegrationInstance.ManagedDefined,
      };
      db.IntegrationInstances.Add(existing);
    }
    else if (!string.Equals(existing.IntegrationId, request.IntegrationId, StringComparison.Ordinal))
    {
      throw new RpcException(new Status(
        StatusCode.AlreadyExists,
        $"app_id '{request.AppId}' already belongs to integration '{existing.IntegrationId}'"));
    }
    else if (string.Equals(existing.ManagedBy, DbIntegrationInstance.ManagedRegistered, StringComparison.Ordinal))
    {
      // Adoption: the registration facts stay, the administrator's fields replace the defaults.
      existing.ManagedBy = DbIntegrationInstance.ManagedDefined;
      existing.DisplayName = displayName;
      existing.Config = config;
    }
    else
    {
      throw new RpcException(new Status(
        StatusCode.AlreadyExists,
        existing.ManagedBy == DbIntegrationInstance.ManagedBuiltin
          ? $"integration instance '{request.IntegrationId}/{request.AppId}' is projected from a node"
          : $"integration instance '{request.IntegrationId}/{request.AppId}' is already defined"));
    }

    // The instance row first: the placement's foreign key makes the order a fact the database
    // enforces, and EF has no navigation between two entities keyed differently.
    await db.SaveChangesAsync(ct);

    if (!string.IsNullOrEmpty(request.PlacementNode))
    {
      await UpsertPlacementAsync(db, request.AppId, request.PlacementNode, ct);
      await db.SaveChangesAsync(ct);
    }

    await transaction.CommitAsync(ct);

    logger.LogInformation(
      "Integration instance {IntegrationId}/{AppId} defined for node {Node}",
      request.IntegrationId, request.AppId,
      string.IsNullOrEmpty(request.PlacementNode) ? "(none)" : request.PlacementNode);

    return await ReadInstanceAsync(request.IntegrationId, request.AppId, ct);
  }

  /// <summary>Changes the administrator's fields of a defined instance.</summary>
  public async Task<IntegrationInstance> UpdateInstanceAsync(
    UpdateIntegrationInstanceRequest request,
    CancellationToken ct)
  {
    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    await AcquireRegistrationLockAsync(db, ct);

    var row = await FindDefinedAsync(db, request.IntegrationId, request.AppId, ct);

    if (request.HasDisplayName)
      row.DisplayName = NormalizeDisplayName(request.DisplayName);

    if (request.HasConfigJson)
    {
      var manifest = await ReadManifestAsync(request.IntegrationId, ct);
      row.Config = NormalizeInstanceConfig(manifest, request.ConfigJson);
    }

    if (request.HasPlacementNode)
    {
      if (string.IsNullOrEmpty(request.PlacementNode))
      {
        await db.IntegrationInstancePlacements
          .Where(p => p.AppId == request.AppId)
          .ExecuteDeleteAsync(ct);
      }
      else
      {
        await RequireKnownNodeAsync(db, request.PlacementNode, ct);
        await UpsertPlacementAsync(db, request.AppId, request.PlacementNode, ct);
      }
    }

    await db.SaveChangesAsync(ct);
    await transaction.CommitAsync(ct);

    return await ReadInstanceAsync(request.IntegrationId, request.AppId, ct);
  }

  public async Task<IntegrationInstance> SetDesiredStateAsync(
    SetIntegrationInstanceDesiredStateRequest request,
    CancellationToken ct)
  {
    if (request.DesiredState is not (DbIntegrationInstance.DesiredRunning
        or DbIntegrationInstance.DesiredStopped))
    {
      throw InvalidArgument("desired_state must be 'running' or 'stopped'");
    }

    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    await AcquireRegistrationLockAsync(db, ct);

    var row = await FindDefinedAsync(db, request.IntegrationId, request.AppId, ct);
    row.DesiredState = request.DesiredState;
    await db.SaveChangesAsync(ct);
    await transaction.CommitAsync(ct);

    logger.LogInformation(
      "Integration instance {IntegrationId}/{AppId} desired state {State}",
      request.IntegrationId, request.AppId, request.DesiredState);

    return await ReadInstanceAsync(request.IntegrationId, request.AppId, ct);
  }

  /// <summary>
  /// Removes a definition. This is not a promise that the process stops: deployment applies the
  /// definitions, so a process that is still alive registers again as an external instance.
  /// </summary>
  public async Task<OperationStatus> DeleteInstanceAsync(
    DeleteIntegrationInstanceRequest request,
    CancellationToken ct)
  {
    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    await AcquireRegistrationLockAsync(db, ct);
    // The device check below is only a promise if a create cannot commit a device for this
    // instance after it: the foreign key would clear that device's assignment instead of failing.
    await IntegrationLocks.AcquireDeviceAssignmentAsync(db, request.IntegrationId, ct);

    var row = await FindDefinedAsync(db, request.IntegrationId, request.AppId, ct);

    if (row.DesiredState != DbIntegrationInstance.DesiredStopped)
      throw FailedPrecondition(
        $"integration instance '{request.IntegrationId}/{request.AppId}' is desired " +
        $"'{row.DesiredState}'; stop it and apply before deleting it");

    if (await db.Devices.AnyAsync(
        d => d.Integration == request.IntegrationId && d.InstanceAppId == request.AppId, ct))
    {
      throw FailedPrecondition(
        $"integration instance '{request.IntegrationId}/{request.AppId}' still owns devices; " +
        "delete or reassign them first");
    }

    // A fresh heartbeat is proof the process is alive; an old one proves nothing (apply may not
    // have run for a long time), so only the fresh case refuses.
    if (IsFresh(row.LastSeenAt, DateTime.UtcNow))
      throw FailedPrecondition(
        $"integration instance '{request.IntegrationId}/{request.AppId}' is running; " +
        "stop it and apply the change first");

    db.IntegrationInstances.Remove(row);
    await db.SaveChangesAsync(ct);
    await transaction.CommitAsync(ct);

    logger.LogInformation(
      "Integration instance {IntegrationId}/{AppId} definition removed",
      request.IntegrationId, request.AppId);

    return new OperationStatus { Success = true };
  }

  /// <summary>
  /// A definition's configuration, with the manifest defaults applied.
  /// </summary>
  /// <remarks>
  /// Only a definition has a configuration to serve. A registered row is a fact reported by a
  /// process that runs outside the registry, and a builtin row is a projected media server node:
  /// neither carries the administrator's settings, so both answer NOT_FOUND and the adapter keeps
  /// its environment as its explicit configuration.
  /// </remarks>
  public async Task<GetIntegrationInstanceConfigResponse> GetInstanceConfigAsync(
    string appId,
    string callerAppId,
    CancellationToken ct)
  {
    if (!string.Equals(appId, callerAppId, StringComparison.Ordinal))
    {
      throw new RpcException(new Status(
        StatusCode.PermissionDenied,
        $"app_id '{appId}' does not match the calling sidecar '{callerAppId}'"));
    }

    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    var row = await db.IntegrationInstances.AsNoTracking()
      .FirstOrDefaultAsync(i => i.AppId == appId, ct)
      ?? throw new RpcException(new Status(
        StatusCode.NotFound, $"integration instance '{appId}' is not defined"));

    if (!string.Equals(row.ManagedBy, DbIntegrationInstance.ManagedDefined, StringComparison.Ordinal))
    {
      throw new RpcException(new Status(
        StatusCode.NotFound, $"integration instance '{appId}' has no definition"));
    }

    var manifest = await ReadManifestAsync(row.IntegrationId, ct);
    return new GetIntegrationInstanceConfigResponse
    {
      ConfigJson = ConfigWithDefaults(manifest, row.Config),
    };
  }

  public async Task<IntegrationRoute> ResolveRouteAsync(
    string integrationId,
    string deviceId,
    CancellationToken ct)
  {
    await using var db = await dbContextFactory.CreateDbContextAsync(ct);

    var exists = await db.IntegrationManifests.AsNoTracking()
      .AnyAsync(m => m.IntegrationId == integrationId, ct);
    if (!exists)
    {
      throw new RpcException(new Status(
        StatusCode.NotFound, $"no integration '{integrationId}' is registered"));
    }

    var placementsByApp = await (
        from placement in db.IntegrationInstancePlacements.AsNoTracking()
        select placement).ToListAsync(ct);
    string? PlacementOf(string? appId) =>
      string.IsNullOrEmpty(appId)
        ? null
        : placementsByApp.FirstOrDefault(p => string.Equals(p.AppId, appId, StringComparison.Ordinal))?.DeploymentNode;

    if (!string.IsNullOrEmpty(deviceId))
    {
      if (!Guid.TryParse(deviceId, out _))
      {
        throw new RpcException(new Status(
          StatusCode.NotFound, $"device '{deviceId}' is not known"));
      }

      var device = await db.Devices.AsNoTracking()
        .FirstOrDefaultAsync(d => d.Id == deviceId, ct);
      if (device is null
          || !string.Equals(device.Integration, integrationId, StringComparison.Ordinal))
      {
        throw new RpcException(new Status(
          StatusCode.NotFound, $"device '{deviceId}' is not known"));
      }

      var instances = await db.IntegrationInstances.AsNoTracking()
        .Where(i => i.IntegrationId == integrationId)
        .ToListAsync(ct);
      var inactiveBuiltin = await InactiveOnvifAppIdsAsync(db, integrationId, ct);

      if (!string.IsNullOrEmpty(device.InstanceAppId))
      {
        var assigned = instances.FirstOrDefault(i =>
          string.Equals(i.AppId, device.InstanceAppId, StringComparison.Ordinal));
        if (assigned is null)
        {
          // The instance row went away; the assignment is cleared by the foreign key. A route
          // exists but cannot be used, and it must not fall through to another instance.
          return new IntegrationRoute
          {
            IntegrationId = integrationId,
            AppId = device.InstanceAppId,
            Available = false,
            PlacementNode = PlacementOf(device.InstanceAppId) ?? string.Empty,
          };
        }

        return new IntegrationRoute
        {
          IntegrationId = integrationId,
          AppId = assigned.AppId,
          Available = !inactiveBuiltin.Contains(assigned.AppId)
            && IsFresh(assigned.LastSeenAt, DateTime.UtcNow),
          PlacementNode = PlacementOf(assigned.AppId) ?? string.Empty,
        };
      }

      var eligible = instances.Where(i => !inactiveBuiltin.Contains(i.AppId)).ToList();
      if (eligible.Count == 0)
        return new IntegrationRoute { IntegrationId = integrationId, Available = false };

      if (eligible.Count > 1)
      {
        throw FailedPrecondition(
          $"device '{deviceId}' has no instance assignment and integration " +
          $"'{integrationId}' has {eligible.Count} instances; the assignment is explicit");
      }

      // The assignment should have been persisted by CreateDevice or registration. Resolve the
      // sole instance for an unassigned row rather than failing a device that is otherwise usable;
      // a second instance later still refuses, because the row stays unassigned.
      logger.LogWarning(
        "Device {DeviceId} has no instance assignment; using the sole instance {AppId}",
        deviceId, eligible[0].AppId);
      return new IntegrationRoute
      {
        IntegrationId = integrationId,
        AppId = eligible[0].AppId,
        Available = IsFresh(eligible[0].LastSeenAt, DateTime.UtcNow),
        PlacementNode = PlacementOf(eligible[0].AppId) ?? string.Empty,
      };
    }

    var allInstances = await db.IntegrationInstances.AsNoTracking()
      .Where(i => i.IntegrationId == integrationId)
      .ToListAsync(ct);
    var inactiveBuiltinAll = await InactiveOnvifAppIdsAsync(db, integrationId, ct);
    var activeInstances = allInstances.Where(i => !inactiveBuiltinAll.Contains(i.AppId)).ToList();

    if (activeInstances.Count == 0)
    {
      // A built-in manifest or an integration whose instances have all gone away.
      return new IntegrationRoute { IntegrationId = integrationId, Available = false };
    }

    if (activeInstances.Count > 1)
    {
      throw FailedPrecondition(
        $"integration '{integrationId}' has {activeInstances.Count} instances; a route needs a " +
        "device and its explicit assignment");
    }

    var instance = activeInstances[0];
    return new IntegrationRoute
    {
      IntegrationId = integrationId,
      AppId = instance.AppId,
      Available = IsFresh(instance.LastSeenAt, DateTime.UtcNow),
      PlacementNode = PlacementOf(instance.AppId) ?? string.Empty,
    };
  }

  // The camera's instances are the media server nodes: an onvif instance whose app id names a
  // node row that is not active (registered without admission, historical) is not an executor for
  // new routes and assignments. An onvif instance that names no node at all stays an external fact
  // reported by an adapter, as before.
  private static async Task<HashSet<string>> InactiveOnvifAppIdsAsync(
    VmsCfgDbContext db, string integrationId, CancellationToken ct)
  {
    if (!string.Equals(integrationId, BuiltinIntegrationId, StringComparison.Ordinal))
      return new HashSet<string>(StringComparer.Ordinal);

    var nodes = await db.MediaServerNodes.AsNoTracking()
      .Select(n => new { n.OnvifId, n.Active })
      .ToListAsync(ct);
    var active = nodes.Where(n => n.Active).Select(n => n.OnvifId).ToHashSet(StringComparer.Ordinal);
    return nodes.Select(n => n.OnvifId)
      .Where(id => !string.IsNullOrEmpty(id) && !active.Contains(id))
      .ToHashSet(StringComparer.Ordinal);
  }

  /// <summary>
  /// The parsed kind and its descriptor, for the write path's identity and config validation.
  /// Null when the integration or kind is not registered.
  /// </summary>
  public async Task<(ManifestKind Kind, DeviceKindDescriptor Descriptor)?> GetKindAsync(
    string kind,
    string integrationId,
    CancellationToken ct)
  {
    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    var row = await db.IntegrationManifests.AsNoTracking()
      .FirstOrDefaultAsync(m => m.IntegrationId == integrationId, ct);
    if (row is null || !ManifestParser.TryParse(row.Manifest, out var manifest, out _))
      return null;

    var found = manifest!.Kinds.FirstOrDefault(k =>
      string.Equals(k.Kind, kind, StringComparison.Ordinal));
    return found is null ? null : (found, ToDescriptor(integrationId, found));
  }

  public async Task<List<DbIntegrationInstance>> ListInstancesAsync(
    string integrationId, CancellationToken ct)
  {
    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    return await db.IntegrationInstances.AsNoTracking()
      .Where(i => i.IntegrationId == integrationId)
      .OrderBy(i => i.AppId)
      .ToListAsync(ct);
  }

  // Seeds the camera's built-in declaration when the onvif integration has no instances. It is
  // not a registration: there is no app_id and nothing to route to, which the UI shows as
  // "built-in", not as a failure.
  public async Task EnsureBuiltinAsync(CancellationToken ct)
  {
    var json = await ReadBuiltinManifestAsync(ct);
    if (!ManifestParser.TryParse(json, out var manifest, out var errors))
    {
      // A broken embedded resource is a build error, not a row to skip: the Core must not start
      // with a camera kind it cannot describe.
      throw new InvalidOperationException(
        $"Built-in camera manifest is invalid: {Describe(errors)}");
    }

    var canonical = ManifestParser.ToCanonicalJson(manifest!);

    await using var connection = await dataSource.OpenConnectionAsync(ct);
    await using var transaction = await connection.BeginTransactionAsync(ct);
    await AcquireRegistrationLockAsync(connection, transaction, ct);

    // ON CONFLICT is the bulk upsert EF cannot express, kept inside this method. The WHERE makes
    // the update a no-op once a real instance exists, and the shared advisory lock closes the
    // window in which a concurrently registering adapter is invisible to this statement.
    await using (var command = new NpgsqlCommand("""
      INSERT INTO integration_manifest (integration_id, api_version, manifest)
      VALUES (@integration_id, @api_version, @manifest::jsonb)
      ON CONFLICT (integration_id) DO UPDATE
      SET api_version = EXCLUDED.api_version,
          manifest = EXCLUDED.manifest
      WHERE NOT EXISTS (
        SELECT 1 FROM integration_instance i
        WHERE i.integration_id = @integration_id AND i.managed_by <> 'builtin'
      );
      """, connection, transaction))
    {
      command.Parameters.AddWithValue("integration_id", BuiltinIntegrationId);
      command.Parameters.AddWithValue("api_version", manifest!.Integration.ApiVersion);
      command.Parameters.AddWithValue("manifest", canonical);
      await command.ExecuteNonQueryAsync(ct);
    }

    await transaction.CommitAsync(ct);
  }

  /// <summary>
  /// Projects the media server nodes onto onvif instances: one builtin row per node, its placement
  /// on the node's machine, and the node's app id on every camera it serves. Since the node's
  /// app id is what VmsOnvif will eventually register, this is the same identity — the projection
  /// writes facts deployment already knows.
  /// </summary>
  /// <remarks>
  /// A row that is <c>registered</c> or <c>defined</c> is left alone: an adapter has reported it, or
  /// an administrator adopted it. One active-node criterion gates creation, update and executor
  /// selection: only an <c>active</c> media server node has a builtin running instance and a
  /// placement, and devices are assigned only to such a node's instance. A builtin row of an
  /// inactive node that still has devices stays as the historical link of those devices (stopped,
  /// without placement); one with no active node and no devices goes away, so the row is not
  /// silently cleared by the foreign key.
  /// </remarks>
  public async Task SyncOnvifInstancesAsync(CancellationToken ct)
  {
    await using var connection = await dataSource.OpenConnectionAsync(ct);
    await using var transaction = await connection.BeginTransactionAsync(ct);
    await AcquireRegistrationLockAsync(connection, transaction, ct);
    // The projection deletes builtin rows too; the same reason as DeleteInstanceAsync's lock
    // applies — a device created for one must not lose its assignment through the foreign key.
    await IntegrationLocks.AcquireDeviceAssignmentAsync(
      connection, transaction, BuiltinIntegrationId, ct);

    // Insert the active nodes' rows, and refresh the label and state of a row this method owns.
    await using (var upsert = new NpgsqlCommand("""
      INSERT INTO integration_instance
        (integration_id, app_id, display_name, managed_by, desired_state, version, last_seen_at)
      SELECT 'onvif', n.onvif_id, n.server_id, 'builtin', 'running', NULL, NULL
      FROM media_server_node n
      WHERE n.active
      ON CONFLICT (integration_id, app_id) DO UPDATE
      SET display_name = EXCLUDED.display_name,
          desired_state = EXCLUDED.desired_state
      WHERE integration_instance.managed_by = 'builtin';
      """, connection, transaction))
    {
      await upsert.ExecuteNonQueryAsync(ct);
    }

    // A projection row whose node is no longer active is not an executor any more, but stays as the
    // historical link of any device assigned to it.
    await using (var stop = new NpgsqlCommand("""
      UPDATE integration_instance i
      SET desired_state = 'stopped'
      FROM media_server_node n
      WHERE i.integration_id = 'onvif'
        AND i.managed_by = 'builtin'
        AND i.app_id = n.onvif_id
        AND NOT n.active
        AND NOT EXISTS (
          SELECT 1 FROM media_server_node n_active
          WHERE n_active.onvif_id = i.app_id AND n_active.active)
        AND i.desired_state <> 'stopped';
      """, connection, transaction))
    {
      await stop.ExecuteNonQueryAsync(ct);
    }

    // Placement follows the active node for a projection row only. A defined instance keeps the
    // machine the administrator chose, even if a node happens to carry the same app id.
    await using (var place = new NpgsqlCommand("""
      INSERT INTO integration_instance_placement (app_id, deployment_node)
      SELECT n.onvif_id, n.server_id
      FROM media_server_node n
      JOIN integration_instance i
        ON i.integration_id = 'onvif' AND i.app_id = n.onvif_id
      WHERE i.managed_by = 'builtin' AND n.active
      ON CONFLICT (app_id) DO UPDATE
      SET deployment_node = EXCLUDED.deployment_node;
      """, connection, transaction))
    {
      await place.ExecuteNonQueryAsync(ct);
    }

    await using (var unplace = new NpgsqlCommand("""
      DELETE FROM integration_instance_placement p
      USING integration_instance i
      WHERE p.app_id = i.app_id
        AND i.integration_id = 'onvif'
        AND i.managed_by = 'builtin'
        AND NOT EXISTS (
          SELECT 1 FROM media_server_node n
          WHERE n.onvif_id = i.app_id AND n.active);
      """, connection, transaction))
    {
      await unplace.ExecuteNonQueryAsync(ct);
    }

    var removed = 0;
    await using (var delete = new NpgsqlCommand("""
      DELETE FROM integration_instance i
      WHERE i.integration_id = 'onvif'
        AND i.managed_by = 'builtin'
        AND NOT EXISTS (
          SELECT 1 FROM media_server_node n
          WHERE n.onvif_id = i.app_id AND n.active)
        AND NOT EXISTS (
          SELECT 1 FROM device d
          WHERE d.integration = 'onvif' AND d.instance_app_id = i.app_id);
      """, connection, transaction))
    {
      removed = await delete.ExecuteNonQueryAsync(ct);
    }

    // The backfill device_assignment relies on: a camera on an active node belongs to that node's
    // instance, and registration alone cannot infer it for a node that was already there.
    await using (var backfill = new NpgsqlCommand("""
      UPDATE device d
      SET instance_app_id = n.onvif_id
      FROM camera_setup c
      JOIN media_server_node n ON n.server_id = c.server_id AND n.active
      WHERE d.id = c.camera_id
        AND d.kind = 'camera'
        AND d.integration = 'onvif'
        AND d.instance_app_id IS NULL;
      """, connection, transaction))
    {
      await backfill.ExecuteNonQueryAsync(ct);
    }

    await transaction.CommitAsync(ct);

    if (removed > 0)
      logger.LogInformation("Removed {Count} builtin onvif instance(s) with no active node", removed);
  }

  private async Task<ManifestDocument> ReadManifestAsync(
    string integrationId, CancellationToken ct)
  {
    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    var row = await db.IntegrationManifests.AsNoTracking()
      .FirstOrDefaultAsync(m => m.IntegrationId == integrationId, ct)
      ?? throw new RpcException(new Status(
        StatusCode.NotFound, $"no integration '{integrationId}' is registered"));

    if (!ManifestParser.TryParse(row.Manifest, out var manifest, out var errors))
    {
      logger.LogError(
        "Stored manifest of integration '{IntegrationId}' is invalid: {Errors}",
        integrationId, Describe(errors));
      throw FailedPrecondition(
        $"the stored manifest of integration '{integrationId}' cannot be read");
    }

    return manifest!;
  }

  private static async Task<DbIntegrationInstance> FindDefinedAsync(
    VmsCfgDbContext db,
    string integrationId,
    string appId,
    CancellationToken ct)
  {
    var row = await db.IntegrationInstances
      .FirstOrDefaultAsync(i => i.IntegrationId == integrationId && i.AppId == appId, ct)
      ?? throw new RpcException(new Status(
        StatusCode.NotFound,
        $"integration instance '{integrationId}/{appId}' is not defined"));

    if (row.ManagedBy == DbIntegrationInstance.ManagedRegistered)
    {
      throw FailedPrecondition(
        $"integration instance '{integrationId}/{appId}' is external; adopt it by creating " +
        "an instance with the same app id");
    }

    if (row.ManagedBy == DbIntegrationInstance.ManagedBuiltin)
    {
      throw FailedPrecondition(
        $"integration instance '{integrationId}/{appId}' is projected from a deployment node");
    }

    return row;
  }

  private static string NormalizeDisplayName(string value)
  {
    var trimmed = value.Trim();
    if (trimmed.Length == 0)
      throw InvalidArgument("display_name must not be empty");

    if (trimmed.Length > MaxDisplayNameLength)
    {
      throw InvalidArgument(
        $"display_name must be at most {MaxDisplayNameLength} characters");
    }

    return trimmed;
  }

  // The stored configuration is the normalised object, as for a device; a configuration that only
  // restates the manifest's defaults is stored as NULL, so "unset" and "set to the default" read
  // back alike.
  private static string? NormalizeInstanceConfig(ManifestDocument manifest, string? json)
  {
    if (!TryReadConfigJson(json, out var input, out var error))
      throw InvalidArgument(error);

    var fields = manifest.Integration.Instance.Config;
    var owner = $"integration '{manifest.Integration.Id}'";
    if (!DeviceConfigValidator.TryNormalize(
        fields, owner, input, out var normalized, out var errors))
    {
      throw InvalidArgument($"instance config is invalid: {Describe(errors)}");
    }

    if (normalized.Count == 0)
      return null;

    if (DeviceConfigValidator.TryNormalize(fields, owner, null, out var defaults, out _)
        && JsonNode.DeepEquals(normalized, defaults))
    {
      return null;
    }

    return JsonCanonicalizer.Canonicalize(normalized);
  }

  private static string ConfigWithDefaults(ManifestDocument manifest, string? stored)
  {
    JsonObject? input = null;
    if (!string.IsNullOrEmpty(stored))
    {
      try
      {
        input = JsonNode.Parse(stored) as JsonObject;
      }
      catch (JsonException ex)
      {
        throw FailedPrecondition(
          $"the stored config of instance '{manifest.Integration.Id}' is not valid JSON: " +
          ex.Message);
      }
    }

    if (!DeviceConfigValidator.TryNormalize(
        manifest.Integration.Instance.Config,
        $"integration '{manifest.Integration.Id}'",
        input, out var normalized, out var errors))
    {
      throw FailedPrecondition(
        $"the stored config of instance '{manifest.Integration.Id}' is invalid: " +
        Describe(errors));
    }

    return JsonCanonicalizer.Canonicalize(normalized);
  }

  private static bool TryReadConfigJson(string? json, out JsonObject? input, out string error)
  {
    input = null;
    error = string.Empty;
    if (string.IsNullOrWhiteSpace(json))
      return true;

    try
    {
      input = JsonNode.Parse(json) as JsonObject;
    }
    catch (JsonException ex)
    {
      error = $"config_json is not valid JSON: {ex.Message}";
      return false;
    }

    if (input is null)
    {
      error = "config_json must be a JSON object";
      return false;
    }

    return true;
  }

  private static async Task RequireKnownNodeAsync(
    VmsCfgDbContext db, string deploymentNode, CancellationToken ct)
  {
    // Only the id: the universal registry has no business reading the node's video columns or
    // status. ListNodes is the list this id must come from.
    if (!await db.MediaServerNodes.AsNoTracking()
        .AnyAsync(n => n.ServerId == deploymentNode && n.Active, ct))
    {
      throw InvalidArgument(
        $"placement_node '{deploymentNode}' is not a known deployment node");
    }
  }

  private static async Task UpsertPlacementAsync(
    VmsCfgDbContext db, string appId, string deploymentNode, CancellationToken ct)
  {
    var placement = await db.IntegrationInstancePlacements
      .FirstOrDefaultAsync(p => p.AppId == appId, ct);
    if (placement is null)
    {
      db.IntegrationInstancePlacements.Add(new DbIntegrationInstancePlacement
      {
        AppId = appId,
        DeploymentNode = deploymentNode,
      });
    }
    else
    {
      placement.DeploymentNode = deploymentNode;
    }
  }

  private async Task<Dictionary<string, string>> ListPlacementsAsync(
    IReadOnlyList<string> appIds, CancellationToken ct)
  {
    if (appIds.Count == 0)
      return new Dictionary<string, string>(StringComparer.Ordinal);

    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    var rows = await db.IntegrationInstancePlacements.AsNoTracking()
      .Where(p => appIds.Contains(p.AppId))
      .ToListAsync(ct);

    return rows.ToDictionary(p => p.AppId, p => p.DeploymentNode, StringComparer.Ordinal);
  }

  private async Task<IntegrationInstance> ReadInstanceAsync(
    string integrationId, string appId, CancellationToken ct)
  {
    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    var row = await db.IntegrationInstances.AsNoTracking()
      .FirstOrDefaultAsync(i => i.IntegrationId == integrationId && i.AppId == appId, ct)
      ?? throw new RpcException(new Status(
        StatusCode.NotFound, $"integration instance '{integrationId}/{appId}' is not defined"));
    var placement = await db.IntegrationInstancePlacements.AsNoTracking()
      .FirstOrDefaultAsync(p => p.AppId == appId, ct);

    return ToInstanceProto(row, placement?.DeploymentNode, DateTime.UtcNow);
  }

  private static IntegrationInstance ToInstanceProto(
    DbIntegrationInstance row, string? placementNode, DateTime now) => new()
    {
      AppId = row.AppId,
      Version = row.Version ?? string.Empty,
      LastSeenAt = row.LastSeenAt is { } seen ? ToTimestamp(seen) : null,
      Available = IsFresh(row.LastSeenAt, now),
      DisplayName = row.DisplayName,
      PlacementNode = placementNode ?? string.Empty,
      DesiredState = row.DesiredState,
      ManagedBy = row.ManagedBy,
      ConfigJson = row.Config ?? string.Empty,
    };

  private static async Task AcquireRegistrationLockAsync(
    VmsCfgDbContext db, CancellationToken ct)
  {
    await db.Database.ExecuteSqlRawAsync(
      $"SELECT pg_advisory_xact_lock({RegistrationLockExpression});", ct);
  }

  private static void ValidateRegistrationFields(RegisterIntegrationRequest request)
  {
    if (string.IsNullOrEmpty(request.IntegrationId) ||
        !IntegrationIdPattern.IsMatch(request.IntegrationId))
    {
      throw InvalidArgument("integration_id must match [a-z][a-z0-9_]*");
    }

    if (string.IsNullOrEmpty(request.AppId) || !AppIdPattern.IsMatch(request.AppId))
    {
      throw InvalidArgument("app_id must match [a-z][a-z0-9._-]*");
    }

    if (string.IsNullOrEmpty(request.Version) ||
        request.Version.Length > ManifestLimits.MaxVersionLength)
    {
      throw InvalidArgument(
        $"version must be non-empty and at most {ManifestLimits.MaxVersionLength} characters");
    }

    if (request.ApiVersion != ManifestLimits.SupportedApiVersion)
    {
      throw InvalidArgument(
        $"api_version {request.ApiVersion} is not supported; this Core serves " +
        $"{ManifestLimits.SupportedApiVersion}");
    }
  }

  private static async Task AcquireRegistrationLockAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    CancellationToken ct)
  {
    await using var command = new NpgsqlCommand(
      $"SELECT pg_advisory_xact_lock({RegistrationLockExpression});", connection, transaction);
    await command.ExecuteNonQueryAsync(ct);
  }

  // Assigns the devices that have no explicit instance yet: a camera whose node names this app id,
  // or every device of the integration when this is its only instance. An existing assignment is
  // never rewritten, so a second instance cannot take over devices the first one already serves.
  private static async Task AssignUnassignedDevicesAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    string integrationId,
    string appId,
    CancellationToken ct)
  {
    await using var command = new NpgsqlCommand("""
      UPDATE device d
      SET instance_app_id = @app_id
      WHERE d.integration = @integration_id
        AND d.instance_app_id IS NULL
        AND NOT (
          @integration_id = 'onvif' AND EXISTS (
            SELECT 1 FROM media_server_node n_self
            WHERE n_self.onvif_id = @app_id
              AND NOT EXISTS (
                SELECT 1 FROM media_server_node n_self_active
                WHERE n_self_active.onvif_id = @app_id AND n_self_active.active)))
        AND (
          (d.kind = 'camera' AND EXISTS (
            SELECT 1
            FROM camera_setup c
            JOIN media_server_node n ON n.server_id = c.server_id AND n.active
            WHERE c.camera_id = d.id AND n.onvif_id = @app_id))
          OR NOT EXISTS (
            SELECT 1 FROM integration_instance i2
            WHERE i2.integration_id = @integration_id AND i2.app_id <> @app_id
              AND NOT (
                @integration_id = 'onvif' AND EXISTS (
                  SELECT 1 FROM media_server_node n2
                  WHERE n2.onvif_id = i2.app_id
                    AND NOT EXISTS (
                      SELECT 1 FROM media_server_node n2_active
                      WHERE n2_active.onvif_id = i2.app_id AND n2_active.active))))
        );
      """, connection, transaction);
    command.Parameters.AddWithValue("integration_id", integrationId);
    command.Parameters.AddWithValue("app_id", appId);
    await command.ExecuteNonQueryAsync(ct);
  }

  private static async Task<(string Manifest, int ApiVersion)?> ReadManifestForUpdateAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    string integrationId,
    CancellationToken ct)
  {
    await using var command = new NpgsqlCommand("""
      SELECT manifest::text, api_version
      FROM integration_manifest
      WHERE integration_id = @integration_id
      FOR UPDATE;
      """, connection, transaction);
    command.Parameters.AddWithValue("integration_id", integrationId);

    await using var reader = await command.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
    {
      return null;
    }

    return (reader.GetString(0), reader.GetInt32(1));
  }

  private static async Task<bool> HasInstancesAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    string integrationId,
    CancellationToken ct)
  {
    // A builtin projection is not a registration: the placeholder manifest it was projected from
    // must still yield to the first adapter that registers.
    await using var command = new NpgsqlCommand("""
      SELECT EXISTS (
        SELECT 1 FROM integration_instance
        WHERE integration_id = @integration_id AND managed_by <> 'builtin'
      );
      """, connection, transaction);
    command.Parameters.AddWithValue("integration_id", integrationId);
    return (bool)(await command.ExecuteScalarAsync(ct))!;
  }

  private static async Task InsertManifestAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    string integrationId,
    int apiVersion,
    string canonical,
    CancellationToken ct)
  {
    await using var command = new NpgsqlCommand("""
      INSERT INTO integration_manifest (integration_id, api_version, manifest)
      VALUES (@integration_id, @api_version, @manifest::jsonb);
      """, connection, transaction);
    command.Parameters.AddWithValue("integration_id", integrationId);
    command.Parameters.AddWithValue("api_version", apiVersion);
    command.Parameters.AddWithValue("manifest", canonical);
    await command.ExecuteNonQueryAsync(ct);
  }

  private static async Task ReplaceManifestAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    string integrationId,
    int apiVersion,
    string canonical,
    CancellationToken ct)
  {
    await using var command = new NpgsqlCommand("""
      UPDATE integration_manifest
      SET api_version = @api_version, manifest = @manifest::jsonb
      WHERE integration_id = @integration_id;
      """, connection, transaction);
    command.Parameters.AddWithValue("integration_id", integrationId);
    command.Parameters.AddWithValue("api_version", apiVersion);
    command.Parameters.AddWithValue("manifest", canonical);
    await command.ExecuteNonQueryAsync(ct);
  }

  private static async Task RejectForeignAppIdAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    string integrationId,
    string appId,
    CancellationToken ct)
  {
    await using var command = new NpgsqlCommand("""
      SELECT integration_id FROM integration_instance
      WHERE app_id = @app_id AND integration_id <> @integration_id;
      """, connection, transaction);
    command.Parameters.AddWithValue("app_id", appId);
    command.Parameters.AddWithValue("integration_id", integrationId);

    if (await command.ExecuteScalarAsync(ct) is string owner)
    {
      throw new RpcException(new Status(
        StatusCode.AlreadyExists,
        $"app_id '{appId}' already belongs to integration '{owner}'"));
    }
  }

  private static async Task<string?> ReadInstanceVersionAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    string integrationId,
    string appId,
    CancellationToken ct)
  {
    await using var command = new NpgsqlCommand("""
      SELECT version FROM integration_instance
      WHERE integration_id = @integration_id AND app_id = @app_id;
      """, connection, transaction);
    command.Parameters.AddWithValue("integration_id", integrationId);
    command.Parameters.AddWithValue("app_id", appId);
    // A definition has no version until it runs; ExecuteScalar answers DBNull for that.
    return await command.ExecuteScalarAsync(ct) is string version ? version : null;
  }

  private static async Task UpsertInstanceAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    string integrationId,
    string appId,
    string version,
    CancellationToken ct)
  {
    // Heartbeat keeps the row alive; registration is what may change the build version. The
    // administrator's fields (display_name, config, desired_state, managed_by) are not registration
    // facts and are never overwritten here: a defined instance keeps its name when it starts, and
    // an adopted external one stops being `registered` once Create made it `defined`.
    await using var command = new NpgsqlCommand("""
      INSERT INTO integration_instance
        (integration_id, app_id, display_name, managed_by, version, last_seen_at)
      VALUES (@integration_id, @app_id, @app_id, 'registered', @version, now())
      ON CONFLICT (integration_id, app_id) DO UPDATE
      SET version = EXCLUDED.version,
          last_seen_at = now(),
          -- A projection yields to the fact it stood in for; a definition keeps its own class.
          managed_by = CASE
            WHEN integration_instance.managed_by = 'builtin' THEN 'registered'
            ELSE integration_instance.managed_by
          END;
      """, connection, transaction);
    command.Parameters.AddWithValue("integration_id", integrationId);
    command.Parameters.AddWithValue("app_id", appId);
    command.Parameters.AddWithValue("version", version);
    await command.ExecuteNonQueryAsync(ct);
  }

  // The same state code with two classes would make an alarm's severity depend on which
  // integration observed it, so the class is one per code across the whole registry.
  private async Task EnsureNoStateClassConflictAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    string integrationId,
    ManifestDocument manifest,
    CancellationToken ct)
  {
    var incoming = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var kind in manifest.Kinds)
    {
      foreach (var state in kind.States)
      {
        if (state.Code is { Length: > 0 } && state.Class is { Length: > 0 })
        {
          incoming[state.Code] = state.Class;
        }
      }
    }

    if (incoming.Count == 0)
    {
      return;
    }

    await using var command = new NpgsqlCommand("""
      SELECT integration_id, manifest::text
      FROM integration_manifest
      WHERE integration_id <> @integration_id;
      """, connection, transaction);
    command.Parameters.AddWithValue("integration_id", integrationId);

    await using var reader = await command.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
    {
      var otherId = reader.GetString(0);
      var text = reader.GetString(1);
      if (!ManifestParser.TryParse(text, out var other, out var errors))
      {
        logger.LogWarning(
          "Stored manifest of integration '{IntegrationId}' is invalid: {Errors}",
          otherId, Describe(errors));
        continue;
      }

      foreach (var kind in other!.Kinds)
      {
        foreach (var state in kind.States)
        {
          if (state.Code is { Length: > 0 } &&
              incoming.TryGetValue(state.Code, out var incomingClass) &&
              !string.Equals(incomingClass, state.Class, StringComparison.Ordinal))
          {
            throw FailedPrecondition(
              $"state code '{state.Code}' is class '{state.Class}' in integration " +
              $"'{otherId}' and class '{incomingClass}' here");
          }
        }
      }
    }
  }

  private string CanonicalizeStored(
    string storedManifest, string integrationId, bool allowBuiltinPlaceholder = false)
  {
    if (!ManifestParser.TryParse(storedManifest, out var stored, out var errors))
    {
      logger.LogError(
        "Stored manifest of integration '{IntegrationId}' is invalid: {Errors}",
        integrationId, Describe(errors));
      throw FailedPrecondition(
        $"the stored manifest of integration '{integrationId}' cannot be read; " +
        "update it through the manual manifest procedure");
    }

    if (allowBuiltinPlaceholder && stored!.Integration.Builtin)
      stored.Integration.Builtin = false;
    return ManifestParser.ToCanonicalJson(stored!);
  }

  private static async Task<string> ReadBuiltinManifestAsync(CancellationToken ct)
  {
    var assembly = typeof(IntegrationRegistry).Assembly;
    await using var stream = assembly.GetManifestResourceStream(BuiltinManifestResource)
      ?? throw new InvalidOperationException(
        $"Embedded resource '{BuiltinManifestResource}' is missing");
    using var reader = new StreamReader(stream);
    return await reader.ReadToEndAsync(ct);
  }

  private static bool IsFresh(DateTime? lastSeenAt, DateTime now) =>
    lastSeenAt is { } seen && now - seen <= StaleAfter;

  private static Timestamp ToTimestamp(DateTime value) =>
    Timestamp.FromDateTime(
      value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime());

  private static DeviceKindDescriptor ToDescriptor(string integrationId, ManifestKind kind)
  {
    var descriptor = new DeviceKindDescriptor
    {
      Kind = kind.Kind ?? string.Empty,
      Integration = integrationId,
      TitleKey = kind.TitleKey ?? string.Empty,
      Icon = kind.Icon ?? string.Empty,
      Container = kind.Container,
      ConnectionLossState = kind.ConnectionLossState ?? string.Empty,
      ConfigStorage = kind.ConfigStorage,
      Placeable = kind.Map?.Placeable ?? true,
      ChildrenPlaceable = kind.Map?.ChildrenPlaceable ?? false,
      ConfigSchemaVersion = (uint)kind.ConfigSchemaVersion,
      Identity = new IdentityDescriptor
      {
        Rule = kind.Identity?.Rule ?? string.Empty,
        Namespace = kind.Identity?.Namespace ?? string.Empty,
      },
    };

    descriptor.Fields.AddRange(kind.Config.Select(ToFieldDescriptor));
    descriptor.Capabilities.AddRange(kind.Capabilities.Select(c => new CapabilityDescriptor
    {
      Id = c.Id ?? string.Empty,
      Version = (uint)c.Version,
    }));
    descriptor.States.AddRange(kind.States.Select(s => new StateDescriptor
    {
      Code = s.Code ?? string.Empty,
      Class = s.Class ?? string.Empty,
    }));
    descriptor.Commands.AddRange(kind.Commands.Select(ToCommandDescriptor));
    descriptor.Extensions.AddRange(kind.Extensions.Select(e => new ExtensionDescriptor
    {
      Id = e.Id ?? string.Empty,
      Version = (uint)e.Version,
      Schema = e.Schema ?? string.Empty,
    }));
    descriptor.Features.AddRange(kind.Features);
    descriptor.ObjectTypes.AddRange(kind.ObjectTypes.Select(o => new ObjectTypeDescriptor
    {
      Kind = o.Kind ?? string.Empty,
      TitleKey = o.TitleKey ?? string.Empty,
      Parent = o.Parent ?? string.Empty,
    }));

    if (kind.Identity is not null)
    {
      descriptor.Identity.Fields.AddRange(kind.Identity.Fields);
    }

    return descriptor;
  }

  private static DeviceFieldDescriptor ToFieldDescriptor(ManifestField field)
  {
    var descriptor = new DeviceFieldDescriptor
    {
      Name = field.Name ?? string.Empty,
      Type = field.Type ?? string.Empty,
      Required = field.Required,
      DefaultValue = field.DefaultValue ?? string.Empty,
      EditableOnUpdate = field.EditableOnUpdate,
      Pattern = field.Pattern ?? string.Empty,
      Min = field.Min ?? string.Empty,
      Max = field.Max ?? string.Empty,
    };
    descriptor.EnumValues.AddRange(field.EnumValues);
    return descriptor;
  }

  private static CommandDescriptor ToCommandDescriptor(ManifestCommand command)
  {
    var descriptor = new CommandDescriptor
    {
      Id = command.Id ?? string.Empty,
      TitleKey = command.TitleKey ?? string.Empty,
      Idempotent = command.Idempotent,
      TimeoutSeconds = (uint)command.TimeoutSeconds,
    };
    descriptor.Params.AddRange(command.Params.Select(ToFieldDescriptor));
    return descriptor;
  }

  private static string Describe(IReadOnlyList<ManifestError> errors)
  {
    const int shown = 5;
    var text = string.Join("; ", errors.Take(shown).Select(e => $"{e.Path}: {e.Message}"));
    return errors.Count > shown ? $"{text} (+{errors.Count - shown} more)" : text;
  }

  private static RpcException InvalidArgument(string message) =>
    new(new Status(StatusCode.InvalidArgument, message));

  private static RpcException FailedPrecondition(string message) =>
    new(new Status(StatusCode.FailedPrecondition, message));
}
