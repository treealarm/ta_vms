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
  ILogger<IntegrationRegistry> logger)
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

    await using var connection = await dataSource.OpenConnectionAsync(ct);
    await using var transaction = await connection.BeginTransactionAsync(ct);
    await AcquireRegistrationLockAsync(connection, transaction, ct);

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

      var summary = new IntegrationSummary
      {
        IntegrationId = row.IntegrationId,
        ApiVersion = (uint)row.ApiVersion,
        Instances = (uint)own.Count,
        AvailableInstances = (uint)fresh,
        Available = fresh > 0,
        Builtin = own.Count == 0,
      };

      if (own.Count > 0)
      {
        summary.LastSeenAt = ToTimestamp(own.Max(i => i.LastSeenAt));
      }

      summary.Versions.AddRange(
        own.Select(i => i.Version)
          .Distinct(StringComparer.Ordinal)
          .Order(StringComparer.Ordinal));

      if (ManifestParser.TryParse(row.Manifest, out var manifest, out var errors))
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

    if (!string.IsNullOrEmpty(deviceId))
    {
      // D0 has no device table, so there is nothing to assign an instance to yet. The RPC already
      // carries the device so that D1 does not change the contract.
      throw new RpcException(new Status(
        StatusCode.NotFound,
        $"device '{deviceId}' has no assignment until D1"));
    }

    var instances = await db.IntegrationInstances.AsNoTracking()
      .Where(i => i.IntegrationId == integrationId)
      .ToListAsync(ct);

    if (instances.Count == 0)
    {
      // A built-in manifest or an integration whose instances have all gone away.
      return new IntegrationRoute { IntegrationId = integrationId, Available = false };
    }

    if (instances.Count > 1)
    {
      throw FailedPrecondition(
        $"integration '{integrationId}' has {instances.Count} instances; a route needs a " +
        "device and its explicit assignment");
    }

    var instance = instances[0];
    return new IntegrationRoute
    {
      IntegrationId = integrationId,
      AppId = instance.AppId,
      Available = IsFresh(instance.LastSeenAt, DateTime.UtcNow),
    };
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
        WHERE i.integration_id = @integration_id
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
    await using var command = new NpgsqlCommand("""
      SELECT EXISTS (
        SELECT 1 FROM integration_instance WHERE integration_id = @integration_id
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
    return (string?)await command.ExecuteScalarAsync(ct);
  }

  private static async Task UpsertInstanceAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    string integrationId,
    string appId,
    string version,
    CancellationToken ct)
  {
    // Heartbeat keeps the row alive; registration is what may change the build version.
    await using var command = new NpgsqlCommand("""
      INSERT INTO integration_instance (integration_id, app_id, version, last_seen_at)
      VALUES (@integration_id, @app_id, @version, now())
      ON CONFLICT (integration_id, app_id) DO UPDATE
      SET version = EXCLUDED.version, last_seen_at = now();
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

  private string CanonicalizeStored(string storedManifest, string integrationId)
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

  private static bool IsFresh(DateTime lastSeenAt, DateTime now) =>
    now - lastSeenAt <= StaleAfter;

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
