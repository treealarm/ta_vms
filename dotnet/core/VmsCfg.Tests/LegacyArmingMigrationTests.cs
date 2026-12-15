using Npgsql;

namespace VmsCfg.Tests;

// The release D2 upgrade path on a database that already ran D1. The schema is built in a scratch
// PostgreSQL schema so the shared test database keeps its current schema for the other tests.
public class LegacyArmingMigrationTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");
  private const string CameraId = "11111111-1111-4111-8111-111111111111";
  private const string InputToken = "input1";
  private const string LegacyMigration = "0007_drop_legacy_arming.sql";

  [Fact]
  public async Task UpgradeFromD1KeepsArmedAndPartNameAndDropsLegacyColumns()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return;

    await using var database = await PreD2Database.OpenAsync(Dsn);
    await using var connection = database.Connection;

    foreach (var sql in new[]
             {
               """
               INSERT INTO device (id, kind, integration, name, enabled, generation)
               VALUES ($1::uuid, 'camera', 'onvif', 'hall', true, gen_random_uuid());
               """,
               """
               INSERT INTO camera_setup (camera_id, server_id, name)
               VALUES ($1::uuid, 'vms', 'hall');
               """,
               """
               INSERT INTO camera_states (camera_id, armed, arm_mode)
               VALUES ($1::uuid, true, 'armed');
               """,
               """
               INSERT INTO device_settings
                 (camera_id, kind, token, name, arm_mode, trigger_on, alarm_enabled)
               VALUES ($1::uuid, 'digital_input', $2, 'door', 'armed', 'closed', true);
               """,
             })
    {
      await using var insert = new NpgsqlCommand(sql, connection);
      insert.Parameters.AddWithValue(CameraId);
      if (sql.Contains("$2", StringComparison.Ordinal))
        insert.Parameters.AddWithValue(InputToken);
      await insert.ExecuteNonQueryAsync();
    }

    Assert.True(await LegacyArmingGuard.HasLegacySettingsAsync(connection, default));
    var missingMarker = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      LegacyArmingGuard.RequireImportedAsync(
        connection, _ => Task.FromResult<string?>(null), default));
    Assert.Contains(LegacyArmingGuard.ImportMarkerKey, missingMarker.Message);
    var wrongMarker = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      LegacyArmingGuard.RequireImportedAsync(
        connection, _ => Task.FromResult<string?>("seed"), default));
    Assert.Contains(LegacyArmingGuard.ImportMarkerKey, wrongMarker.Message);

    await LegacyArmingGuard.RequireImportedAsync(
      connection, _ => Task.FromResult<string?>(LegacyArmingGuard.ImportMarkerValue), default);

    await database.ApplyMigrationAsync(LegacyMigration);

    Assert.Equal(
      ["camera_states.armed", "camera_states.camera_id",
       "device_settings.camera_id", "device_settings.kind",
       "device_settings.name", "device_settings.token"],
      await database.LegacyTableColumnsAsync());

    Assert.True(await ScalarBoolAsync(connection,
      "SELECT armed FROM camera_states WHERE camera_id = $1::uuid;", CameraId));
    Assert.Equal("door", await ScalarStringAsync(connection,
      "SELECT name FROM device_settings WHERE camera_id = $1::uuid AND token = $2;",
      CameraId, InputToken));
    Assert.False(await LegacyArmingGuard.HasLegacySettingsAsync(connection, default));
  }

  [Fact]
  public async Task AnEmptyPreD2DatabaseNeedsNoImportMarker()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return;

    await using var database = await PreD2Database.OpenAsync(Dsn);
    await using var connection = database.Connection;

    Assert.False(await LegacyArmingGuard.HasLegacySettingsAsync(connection, default));
    var markerAsked = false;
    await LegacyArmingGuard.RequireImportedAsync(
      connection,
      _ =>
      {
        markerAsked = true;
        return Task.FromResult<string?>(null);
      },
      default);
    Assert.False(markerAsked);
  }

  private static async Task<bool> ScalarBoolAsync(
    NpgsqlConnection connection, string sql, string parameter)
  {
    await using var command = new NpgsqlCommand(sql, connection);
    command.Parameters.AddWithValue(parameter);
    return (bool)(await command.ExecuteScalarAsync())!;
  }

  private static async Task<string> ScalarStringAsync(
    NpgsqlConnection connection, string sql, params string[] parameters)
  {
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var parameter in parameters)
      command.Parameters.AddWithValue(parameter);
    return (string)(await command.ExecuteScalarAsync())!;
  }

  private sealed class PreD2Database : IAsyncDisposable
  {
    private readonly NpgsqlDataSource _baseSource;
    private readonly NpgsqlDataSource _source;
    private readonly string _schema;

    public NpgsqlConnection Connection { get; }

    private PreD2Database(
      NpgsqlDataSource baseSource,
      NpgsqlDataSource source,
      NpgsqlConnection connection,
      string schema)
    {
      _baseSource = baseSource;
      _source = source;
      Connection = connection;
      _schema = schema;
    }

    public static async Task<PreD2Database> OpenAsync(string dsn)
    {
      var schema = "d2_upgrade_" + Guid.NewGuid().ToString("N");
      var baseSource = new NpgsqlDataSourceBuilder(dsn).Build();
      await using (var admin = await baseSource.OpenConnectionAsync())
      {
        await using var create = new NpgsqlCommand($"CREATE SCHEMA {schema};", admin);
        await create.ExecuteNonQueryAsync();
      }

      var searchPath = new NpgsqlConnectionStringBuilder(dsn)
      {
        SearchPath = $"{schema},public",
      };
      var source = new NpgsqlDataSourceBuilder(searchPath.ConnectionString).Build();
      var connection = await source.OpenConnectionAsync();
      var database = new PreD2Database(baseSource, source, connection, schema);

      var migrations = Directory.EnumerateFiles(MigrationsPath(), "*.sql")
        .Where(path => string.CompareOrdinal(Path.GetFileName(path), LegacyMigration) < 0)
        // The trigram index is irrelevant to the arming tables, and creating the extension in a
        // scratch schema while other test classes migrate concurrently hits PostgreSQL's
        // CREATE EXTENSION IF NOT EXISTS race.
        .Where(path => Path.GetFileName(path) != "0004_device_name_search.sql")
        .Order()
        .ToList();
      await using (var tx = await connection.BeginTransactionAsync())
      {
        foreach (var path in migrations)
        {
          var sql = await File.ReadAllTextAsync(path);
          if (Path.GetFileName(path) == "0000_init.sql")
            sql = sql.Replace("CREATE EXTENSION IF NOT EXISTS pgcrypto;", string.Empty);
          await using var cmd = new NpgsqlCommand(sql, connection, tx);
          await cmd.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
      }

      return database;
    }

    public async Task ApplyMigrationAsync(string name)
    {
      await using var cmd = new NpgsqlCommand(
        await File.ReadAllTextAsync(Path.Combine(MigrationsPath(), name)), Connection);
      await cmd.ExecuteNonQueryAsync();
    }

    public async Task<List<string>> LegacyTableColumnsAsync()
    {
      await using var cmd = new NpgsqlCommand("""
        SELECT table_name || '.' || column_name
        FROM information_schema.columns
        WHERE table_schema = current_schema()
          AND table_name IN ('camera_states', 'device_settings')
        ORDER BY table_name, column_name;
        """, Connection);
      var result = new List<string>();
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync())
        result.Add(reader.GetString(0));
      return result;
    }

    private static string MigrationsPath() =>
      Path.Combine(AppContext.BaseDirectory, "Grpc", "migrations");

    public async ValueTask DisposeAsync()
    {
      await Connection.DisposeAsync();
      await _source.DisposeAsync();
      try
      {
        await using var admin = await _baseSource.OpenConnectionAsync();
        await using var drop = new NpgsqlCommand(
          $"DROP SCHEMA IF EXISTS {_schema} CASCADE;", admin);
        await drop.ExecuteNonQueryAsync();
      }
      finally
      {
        await _baseSource.DisposeAsync();
      }
    }
  }
}
