using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using VmsDb;

namespace VmsAnalyticsSingleton.Tests;

// All classes using VMS_ANALYTICS_TEST_DSN share one scratch database and truncate it before every
// test, so they must not run in parallel with one another.
[CollectionDefinition("analytics-postgres", DisableParallelization = true)]
public sealed class AnalyticsPostgresCollection;

internal static class AnalyticsPostgres
{
  public const string DsnVariable = "VMS_ANALYTICS_TEST_DSN";
  public const string MinScore = "0.5";
  public const string WindowSeconds = "600";
  public static readonly TimeSpan Window = TimeSpan.FromSeconds(600);

  public static readonly string? Dsn = Environment.GetEnvironmentVariable(DsnVariable);

  public static void EnsureReidEnvironment()
  {
    Environment.SetEnvironmentVariable("ANALYTICS_REID_MATCH_MIN_SCORE", MinScore);
    Environment.SetEnvironmentVariable("ANALYTICS_REID_GALLERY_WINDOW_SECONDS", WindowSeconds);
  }

  public sealed class Fixture(
    NpgsqlDataSource dataSource, IDbContextFactory<AnalyticsDbContext> factory, string dsn)
    : IAsyncDisposable
  {
    public NpgsqlDataSource DataSource { get; } = dataSource;
    public IDbContextFactory<AnalyticsDbContext> Factory { get; } = factory;
    public string Dsn { get; } = dsn;

    public async ValueTask DisposeAsync() => await DataSource.DisposeAsync();
  }

  private sealed class Factory(DbContextOptions<AnalyticsDbContext> options)
    : IDbContextFactory<AnalyticsDbContext>
  {
    public AnalyticsDbContext CreateDbContext() => new(options);
    public Task<AnalyticsDbContext> CreateDbContextAsync(CancellationToken ct = default) =>
      Task.FromResult(new AnalyticsDbContext(options));
  }

  public sealed class TwoDatabasesFixture(
    Fixture first, Fixture second, string adminDsn, string firstName, string secondName)
    : IAsyncDisposable
  {
    public Fixture First { get; } = first;
    public Fixture Second { get; } = second;

    public async ValueTask DisposeAsync()
    {
      await First.DisposeAsync();
      await Second.DisposeAsync();
      await using var admin = new NpgsqlConnection(adminDsn);
      await admin.OpenAsync();
      foreach (var name in new[] { firstName, secondName })
      {
        await using var drop = new NpgsqlCommand(
          $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
      }
    }
  }

  public static async Task<Fixture?> OpenAsync(bool migrate = true)
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return null;
    var fixture = await OpenDsnAsync(Dsn, migrate);
    await using var db = await fixture.Factory.CreateDbContextAsync();
    await db.Database.ExecuteSqlRawAsync(
      "TRUNCATE detection_embeddings, detection_deliveries, object_sessions, detections, object_merges, embedding_spaces RESTART IDENTITY CASCADE;");
    return fixture;
  }

  private static async Task<Fixture> OpenDsnAsync(string dsn, bool migrate)
  {
    if (migrate)
    {
      await using var migrationSource = new NpgsqlDataSourceBuilder(dsn).Build();
      await new VmsDbMigrator(
        migrationSource, "VmsAnalyticsTest", AppContext.BaseDirectory, "7743512880").MigrateAsync();
    }

    var builder = new NpgsqlDataSourceBuilder(dsn);
    builder.UseVector();
    var dataSource = builder.Build();
    var options = new DbContextOptionsBuilder<AnalyticsDbContext>()
      .UseNpgsql(dataSource, o => o.UseVector())
      .Options;
    return new Fixture(dataSource, new Factory(options), dsn);
  }

  public static async Task<TwoDatabasesFixture?> OpenTwoDatabasesAsync()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return null;

    var suffix = Guid.NewGuid().ToString("N");
    var firstName = $"ta_analytics_two_{suffix}_a";
    var secondName = $"ta_analytics_two_{suffix}_b";
    var adminDsn = Dsn;

    await using (var admin = new NpgsqlConnection(adminDsn))
    {
      await admin.OpenAsync();
      foreach (var name in new[] { firstName, secondName })
      {
        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin);
        await create.ExecuteNonQueryAsync();
      }
    }

    Fixture? first = null;
    Fixture? second = null;
    try
    {
      var firstDsn = new NpgsqlConnectionStringBuilder(Dsn) { Database = firstName }.ConnectionString;
      var secondDsn = new NpgsqlConnectionStringBuilder(Dsn) { Database = secondName }.ConnectionString;
      first = await OpenDsnAsync(firstDsn, migrate: true);
      second = await OpenDsnAsync(secondDsn, migrate: true);
      return new TwoDatabasesFixture(first, second, adminDsn, firstName, secondName);
    }
    catch
    {
      if (first is not null) await first.DisposeAsync();
      if (second is not null) await second.DisposeAsync();
      await using var admin = new NpgsqlConnection(adminDsn);
      await admin.OpenAsync();
      foreach (var name in new[] { firstName, secondName })
      {
        await using var drop = new NpgsqlCommand(
          $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
      }
      throw;
    }
  }

  public static async Task<Guid> InsertDetectionAsync(
    IDbContextFactory<AnalyticsDbContext> factory,
    string cameraId, long trackId, string kind, DateTime detectedAtUtc,
    float[]? embedding, string model = "", string? objectId = null, string? plateText = null)
  {
    await using var db = await factory.CreateDbContextAsync();
    var row = new DbDetection
    {
      Uid = Guid.NewGuid(),
      CameraId = cameraId,
      TrackId = trackId,
      Kind = kind,
      Confidence = 0.9f,
      DetectedAt = DateTime.SpecifyKind(detectedAtUtc, DateTimeKind.Utc),
      EventId = "event",
      ObjectId = objectId,
      PlateText = plateText,
    };
    db.Detections.Add(row);
    await db.SaveChangesAsync();

    if (embedding is not null && EmbeddingCodec.TryNormalize(embedding, out var normalized))
    {
      db.DetectionEmbeddings.Add(new DbDetectionEmbedding
      {
        DetectionId = row.Id,
        Kind = kind,
        CameraId = row.CameraId,
        DetectedAt = row.DetectedAt,
        Dim = normalized.Length,
        Embedding = EmbeddingCodec.ToVector(normalized),
        Model = model,
      });
      await db.SaveChangesAsync();
    }

    return row.Uid;
  }

  public static async Task RunMigrationAsync(NpgsqlConnection connection, string fileName)
  {
    var path = Path.Combine(AppContext.BaseDirectory, "Grpc", "migrations", fileName);
    var script = await File.ReadAllTextAsync(path);
    await using var command = new NpgsqlCommand(script, connection);
    await command.ExecuteNonQueryAsync();
  }

  public static IdentityQuery Query(
    float[] vector, string kind = "person", string model = "reid",
    DateTime? anchor = null, float minScore = 0.5f)
  {
    if (!EmbeddingCodec.TryNormalize(vector, out var normalized))
      throw new ArgumentException("vector must be usable", nameof(vector));
    var at = anchor ?? DateTime.UtcNow;
    return new IdentityQuery(
      kind, model, normalized.Length, EmbeddingCodec.ToVector(normalized),
      at - Window, at + Window, minScore);
  }
}
