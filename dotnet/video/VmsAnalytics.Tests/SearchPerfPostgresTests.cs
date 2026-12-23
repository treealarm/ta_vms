using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using Xunit.Abstractions;

namespace VmsAnalytics.Tests;

// Opt-in benchmark on a large archive. Enable with VMS_ANALYTICS_PERF_DSN pointing at a database
// whose name contains "perf" (or set VMS_ANALYTICS_PERF_ALLOW=1). It seeds 1 000 000 vectors
// person/reid/256 over 90 days on 200 cameras; the dataset is marked and reused on later runs.
// Run manually on a PostgreSQL container with enough memory and /dev/shm (HNSW build uses
// maintenance_work_mem and shared memory).
[Trait("Category", "Perf")]
public sealed class SearchPerfPostgresTests
{
  private const string DsnVariable = "VMS_ANALYTICS_PERF_DSN";
  private const string AllowVariable = "VMS_ANALYTICS_PERF_ALLOW";
  private const string ColdVariable = "VMS_ANALYTICS_PERF_COLD";
  private const string Schema = "search_perf";
  private const string MarkerTable = "search_perf_marker";
  private const int SeedVersion = 2;
  private const int TotalVectors = 1_000_000;
  private const int Dim = 256;
  private const int CameraCount = 200;
  private const int Days = 90;
  private const int DominanceClusterRows = 300;
  private const string PersonKind = "person";
  private const string Model = "reid";
  private const int Limit = 100;
  private const int Overfetch = 4;
  private const int Pool = 400;
  private const int Runs = 50;
  private const int MatrixRuns = 3;
  private const int IdentityCount = 1000;
  private const int ProbeRow = 500_000;
  private const int IdentitySeed = 987_654;
  private const int RowSeed = 1_234_567;
  private const int ProbeVariantSeed = 55_000;
  private const int BaseProbeVectors = 16;
  private const int ExactScanProbes = 1;
  private const float DominanceMinScore = 0.5f;
  private const float ThresholdMinScore = 0.98f;
  private const double DominanceClusterNoise = 0.01;
  private const double DominanceOtherNoise = 0.05;
  private const double ClusterNoise = 0.08;
  private const int WriterBatchRows = 10;
  private const int ConcurrentWriteBatches = 100;
  private const int ConcurrentSearchRuns = 100;
  private static readonly TimeSpan WriterInterval = TimeSpan.FromMilliseconds(100);
  private static readonly TimeSpan SearchInterval = TimeSpan.FromMilliseconds(200);
  private static readonly TimeSpan QuickSearchWindow = TimeSpan.FromDays(1);
  private static readonly SearchBudgetOptions DefaultBudget =
    new(SearchBudgetOptions.DefaultEfSearch, SearchBudgetOptions.DefaultMaxScanTuples,
      SearchBudgetOptions.DefaultTimeoutMs, Overfetch);
  private static readonly int[] EfSearchValues = [40, 100, 200];
  private static readonly string[] IterativeScanValues = ["off", "relaxed_order", "strict_order"];
  private static readonly int[] MaxScanTuplesValues = [5_000, 20_000, 100_000];
  private static readonly Lazy<float[]> DominanceBase = new(() => BaseVector());
  private static readonly Lazy<float[][]> IdentityBases = new(BuildIdentityBases);
  private static readonly Lazy<float[]> DefaultProbe = new(() => VectorForRow(ProbeRow));

  private readonly ITestOutputHelper _output;

  public SearchPerfPostgresTests(ITestOutputHelper output)
  {
    _output = output;
  }

  [Fact]
  public async Task DefaultScenariosOnMillionVectors()
  {
    var dsn = Environment.GetEnvironmentVariable(DsnVariable);
    if (!PerfEnabled(dsn))
      return;
    await using var perf = await Perf.OpenAsync(dsn!);
    ReportSetup(perf);
    await RunDefaultScenariosAsync(perf);
  }

  [Fact]
  public async Task SettingsMatrixAndRecallOnMillionVectors()
  {
    var dsn = Environment.GetEnvironmentVariable(DsnVariable);
    if (!PerfEnabled(dsn))
      return;
    await using var perf = await Perf.OpenAsync(dsn!);
    ReportSetup(perf);
    await RunSettingsMatrixAsync(perf);
  }

  [Fact]
  public async Task ColdCacheSingleQuery()
  {
    if (Environment.GetEnvironmentVariable(ColdVariable) != "1")
      return;
    var dsn = Environment.GetEnvironmentVariable(DsnVariable);
    if (!PerfEnabled(dsn))
      return;
    await using var perf = await Perf.OpenAsync(dsn!);
    var query = ScenarioQuery(
      perf.EndAt.AddDays(-Days), perf.EndAt, [], [DefaultProbe.Value], Limit);
    var store = new PostgresEmbeddingSearchStore(perf.Factory, DefaultBudget);
    var sw = Stopwatch.StartNew();
    var result = await store.SearchAsync(query, default);
    sw.Stop();
    Log(
      $"COLD full90d ms={sw.Elapsed.TotalMilliseconds:F1} candidates={result.Candidates.Count}");
  }

  private void Log(string format, params object?[] args)
  {
    Console.WriteLine(format, args);
    _output.WriteLine(format, args);
  }

  private void ReportSetup(Perf perf)
  {
    Log(
      "SETUP rows={0} end={1:O} migration_ms={2:F1} migration_wal_bytes={3} "
      + "hnsw_build_ms={4:F0} hnsw_index_bytes={5} concurrent_writes={6} write_failures={7} "
      + "concurrent_searches={8} search_max_ms={9:F1} search_budget_failures={10}",
      TotalVectors, perf.EndAt, perf.Metrics.MigrationMs, perf.Metrics.MigrationWalBytes,
      perf.Metrics.HnswBuildMs, perf.Metrics.HnswIndexBytes, perf.Metrics.ConcurrentWrites,
      perf.Metrics.ConcurrentWriteFailures, perf.Metrics.ConcurrentSearches,
      perf.Metrics.ConcurrentSearchMaxMs, perf.Metrics.ConcurrentSearchBudgetFailures);
  }

  private async Task RunDefaultScenariosAsync(Perf perf)
  {
    var store = new PostgresEmbeddingSearchStore(perf.Factory, DefaultBudget);
    foreach (var scenario in DefaultScenarios(perf.EndAt))
    {
      var query = scenario.ToQuery();
      var times = new List<double>(Runs);
      var failures = 0;
      var lastCandidates = 0;
      var lastHits = 0;
      for (var i = 0; i < 1 + Runs; i++)
      {
        var sw = Stopwatch.StartNew();
        try
        {
          var result = await store.SearchAsync(query, default);
          sw.Stop();
          if (i == 0)
            continue;
          lastCandidates = result.Candidates.Count;
          lastHits = scenario.MinScore is { } min
            ? result.Candidates.Count(c => c.Score >= min)
            : result.Candidates.Count;
          times.Add(sw.Elapsed.TotalMilliseconds);
        }
        catch (SearchBudgetExceededException)
        {
          sw.Stop();
          if (i == 0)
            continue;
          failures++;
          times.Add(sw.Elapsed.TotalMilliseconds);
        }
      }
      times.Sort();
      Log(
        "scenario={0} p50_ms={1:F1} p95_ms={2:F1} runs={3} budget_failures={4} "
        + "candidates={5} hits={6}",
        scenario.Name, Percentile(times, 0.50), Percentile(times, 0.95), Runs, failures,
        lastCandidates, lastHits);
    }

    await RunDominanceScenarioAsync(perf);
    await RunBudgetFailureScenarioAsync(perf);
  }

  private async Task RunDominanceScenarioAsync(Perf perf)
  {
    var query = ScenarioQuery(
      perf.EndAt.AddDays(-Days), perf.EndAt, [],
      [DominanceBase.Value], Limit);
    foreach (var overfetch in new[] { 1, Overfetch })
    {
      var options = DefaultBudget with { Overfetch = overfetch };
      var store = new PostgresEmbeddingSearchStore(perf.Factory, options);
      var result = await store.SearchAsync(query, default);
      var hits = result.Candidates
        .Where(c => c.Score >= DominanceMinScore)
        .OrderByDescending(c => c.Score)
        .ThenBy(c => c.Detection.DetectedAt)
        .Select(c => (c.Detection, c.Score))
        .ToList();
      var diversified = AnalyticsServiceImpl.DiversifyHitsByCamera(hits, Limit);
      var hasSecondCamera = diversified.Any(h => h.Row.CameraId == CameraIdString(1));
      Log(
        "dominance overfetch={0} candidates={1} hits={2} diversified={3} second_camera={4}",
        overfetch, result.Candidates.Count, hits.Count, diversified.Count, hasSecondCamera);
      if (overfetch == Overfetch)
        Assert.True(hasSecondCamera, "second camera must survive diversification at selected overfetch");
    }
  }

  private async Task RunBudgetFailureScenarioAsync(Perf perf)
  {
    var expired = DefaultBudget with { TimeoutMs = 1 };
    var store = new PostgresEmbeddingSearchStore(perf.Factory, expired);
    var query = ScenarioQuery(
      perf.EndAt.AddDays(-Days), perf.EndAt, [],
      ProbeVectors(BaseProbeVectors), Limit);
    try
    {
      var result = await store.SearchAsync(query, default);
      Assert.Fail($"expected search budget failure, got {result.Candidates.Count} candidates");
    }
    catch (SearchBudgetExceededException)
    {
      Log("budget short_timeout=1ms result=search_budget_exceeded");
    }
  }

  private async Task RunSettingsMatrixAsync(Perf perf)
  {
    var scenarios = RecallScenarios(perf.EndAt);
    await using var connection = await perf.DataSource.OpenConnectionAsync();

    var exact = new Dictionary<string, List<long>>();
    foreach (var scenario in scenarios)
    {
      var query = scenario.ToQuery();
      var rows = await ExactCandidatesAsync(connection, query, Limit);
      exact[scenario.Name] = rows.OrderByDescending(r => r.Score).Take(Limit).Select(r => r.Id).ToList();
    }

    foreach (var scenario in scenarios)
    {
      var query = scenario.ToQuery();
      var exactTop = exact[scenario.Name];
      foreach (var ef in EfSearchValues)
      foreach (var iterative in IterativeScanValues)
      {
        await SetGucAsync(connection, "hnsw.ef_search", ef.ToString());
        await SetGucAsync(connection, "hnsw.iterative_scan", iterative);
        await SetGucAsync(connection, "hnsw.max_scan_tuples",
          SearchBudgetOptions.DefaultMaxScanTuples.ToString());
        var (times, rows) = await MeasureRawAsync(connection, query, Pool, MatrixRuns);
        var recall = Recall(rows, exactTop, Limit);
        Log(
          "matrix scenario={0} ef={1} iterative={2} max_scan={3} p50_ms={4:F1} recall={5:F3}",
          scenario.Name, ef, iterative, SearchBudgetOptions.DefaultMaxScanTuples,
          Percentile(times, 0.50), recall);
      }
    }

    foreach (var scenario in scenarios.Where(s => s.Name != "full90d"))
    {
      var query = scenario.ToQuery();
      var exactTop = exact[scenario.Name];
      foreach (var maxScan in MaxScanTuplesValues)
      {
        await SetGucAsync(connection, "hnsw.ef_search", "100");
        await SetGucAsync(connection, "hnsw.iterative_scan", "relaxed_order");
        await SetGucAsync(connection, "hnsw.max_scan_tuples", maxScan.ToString());
        var (times, rows) = await MeasureRawAsync(connection, query, Pool, MatrixRuns);
        var recall = Recall(rows, exactTop, Limit);
        Log(
          "max_scan scenario={0} max_scan={1} p50_ms={2:F1} recall={3:F3}",
          scenario.Name, maxScan, Percentile(times, 0.50), recall);
      }
    }
  }

  private static async Task SetGucAsync(NpgsqlConnection connection, string name, string value)
  {
    await using var command = new NpgsqlCommand($"SET {name} = '{value}'", connection);
    await command.ExecuteNonQueryAsync();
  }

  private static async Task<(List<double> Times, List<(long Id, float Score)> Rows)> MeasureRawAsync(
    NpgsqlConnection connection, EmbeddingSearchQuery query, int pool, int runs)
  {
    var times = new List<double>(runs);
    List<(long Id, float Score)> last = [];
    for (var i = 0; i < 1 + runs; i++)
    {
      var sw = Stopwatch.StartNew();
      await using var command = PostgresEmbeddingSearchStore.BuildCandidatesCommand(
        connection, null, query, pool);
      var rows = new List<(long Id, float Score)>();
      await using (var reader = await command.ExecuteReaderAsync())
      {
        while (await reader.ReadAsync())
          rows.Add((reader.GetInt64(0), (float)reader.GetDouble(1)));
      }
      sw.Stop();
      last = rows;
      if (i > 0)
        times.Add(sw.Elapsed.TotalMilliseconds);
    }
    times.Sort();
    return (times, last);
  }

  private static async Task<List<(long Id, float Score)>> ExactCandidatesAsync(
    NpgsqlConnection connection, EmbeddingSearchQuery query, int pool)
  {
    await using var tx = await connection.BeginTransactionAsync();
    await using (var off = new NpgsqlCommand(
      "SET LOCAL enable_indexscan = off; SET LOCAL enable_bitmapscan = off;", connection, tx))
    {
      await off.ExecuteNonQueryAsync();
    }
    await using var command = PostgresEmbeddingSearchStore.BuildCandidatesCommand(
      connection, tx, query, pool);
    var rows = new List<(long Id, float Score)>();
    await using (var reader = await command.ExecuteReaderAsync())
    {
      while (await reader.ReadAsync())
        rows.Add((reader.GetInt64(0), (float)reader.GetDouble(1)));
    }
    await tx.CommitAsync();
    return rows;
  }

  private static double Recall(
    List<(long Id, float Score)> approximate, List<long> exactTop, int take)
  {
    if (exactTop.Count == 0)
      return 1.0;
    var topApprox = approximate
      .OrderByDescending(r => r.Score)
      .Take(take)
      .Select(r => r.Id)
      .ToHashSet();
    return (double)exactTop.Count(id => topApprox.Contains(id)) / exactTop.Count;
  }

  private static double Percentile(List<double> sorted, double percentile)
  {
    if (sorted.Count == 0)
      return 0;
    var index = (int)Math.Ceiling(percentile * sorted.Count) - 1;
    return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
  }

  private static IEnumerable<Scenario> DefaultScenarios(DateTime endAt)
  {
    var probe = DefaultProbe.Value;
    yield return new Scenario(
      "full90d", endAt.AddDays(-Days), endAt, [], [probe], Limit, null);
    yield return new Scenario(
      "last7d", endAt.AddDays(-7), endAt, [], [probe], Limit, null);
    yield return new Scenario(
      "last1d", endAt.AddDays(-1), endAt, [], [probe], Limit, null);
    yield return new Scenario(
      "one_camera", endAt.AddDays(-Days), endAt, [CameraIdString(3)], [probe], Limit, null);
    yield return new Scenario(
      "hundred_cameras", endAt.AddDays(-Days), endAt,
      CameraIdStrings(0, 100), [probe], Limit, null);
    yield return new Scenario(
      "narrow_window_cameras", endAt.AddDays(-30), endAt.AddDays(-30).AddHours(6),
      CameraIdStrings(0, 10), [probe], Limit, null);
    yield return new Scenario(
      "probes16", endAt.AddDays(-Days), endAt, [], ProbeVectors(BaseProbeVectors), Limit, null);
    yield return new Scenario(
      "min_score_threshold", endAt.AddDays(-Days), endAt, [],
      [DominanceBase.Value], Limit, ThresholdMinScore);
  }

  private static IEnumerable<Scenario> RecallScenarios(DateTime endAt)
  {
    var probe = DefaultProbe.Value;
    yield return new Scenario("full90d", endAt.AddDays(-Days), endAt, [], [probe], Limit, null);
    yield return new Scenario("last7d", endAt.AddDays(-7), endAt, [], [probe], Limit, null);
    yield return new Scenario("last1d", endAt.AddDays(-1), endAt, [], [probe], Limit, null);
    yield return new Scenario(
      "one_camera", endAt.AddDays(-Days), endAt, [CameraIdString(3)], [probe], Limit, null);
    yield return new Scenario(
      "hundred_cameras", endAt.AddDays(-Days), endAt,
      CameraIdStrings(0, 100), [probe], Limit, null);
  }

  private static EmbeddingSearchQuery ScenarioQuery(
    DateTime from, DateTime to, string[] cameras, float[][] probes, int limit) =>
    new(PersonKind, Model, probes, from, to, cameras, limit);

  private static string CameraIdString(int index) => CameraGuid(index).ToString();

  private static string[] CameraIdStrings(int start, int count) =>
    Enumerable.Range(start, count).Select(CameraIdString).ToArray();

  private static Guid CameraGuid(int index) =>
    new($"aaaaaaaa-0000-0000-0000-{index:x12}");

  private static float[][] ProbeVectors(int count)
  {
    var probe = DefaultProbe.Value;
    var result = new float[count][];
    for (var n = 0; n < count; n++)
    {
      var rng = new Random(ProbeVariantSeed + n);
      var values = new float[Dim];
      for (var i = 0; i < Dim; i++)
        values[i] = probe[i] + (rng.NextSingle() * 2f - 1f) * (float)ClusterNoise;
      result[n] = Normalize(values);
    }
    return result;
  }

  private static float[][] BuildIdentityBases()
  {
    var bases = new float[IdentityCount][];
    for (var id = 0; id < IdentityCount; id++)
    {
      var rng = new Random(IdentitySeed + id);
      var values = new float[Dim];
      for (var i = 0; i < Dim; i++)
        values[i] = rng.NextSingle() * 2f - 1f;
      bases[id] = Normalize(values);
    }
    return bases;
  }

  private static float[] BaseVector()
  {
    var value = 1f / MathF.Sqrt(Dim);
    return Enumerable.Repeat(value, Dim).ToArray();
  }

  private static float[] VectorForRow(int row)
  {
    if (row < DominanceClusterRows + 1)
    {
      var scale = row < DominanceClusterRows ? DominanceClusterNoise : DominanceOtherNoise;
      var noiseRng = new Random(70_000 + row);
      var baseVector = DominanceBase.Value;
      var values = new float[Dim];
      for (var i = 0; i < Dim; i++)
        values[i] = (float)(baseVector[i] + (noiseRng.NextDouble() * 2 - 1) * scale);
      return Normalize(values);
    }

    var identity = (row - (DominanceClusterRows + 1)) % IdentityCount;
    var identityBase = IdentityBases.Value[identity];
    var rowRng = new Random(RowSeed + row);
    var clusterValues = new float[Dim];
    for (var i = 0; i < Dim; i++)
      clusterValues[i] = identityBase[i] + (rowRng.NextSingle() * 2f - 1f) * (float)ClusterNoise;
    return Normalize(clusterValues);
  }

  private static float[] RandomUniformVector(Random rng)
  {
    var random = new float[Dim];
    for (var i = 0; i < Dim; i++)
      random[i] = rng.NextSingle() * 2f - 1f;
    return Normalize(random);
  }

  private static float[] Normalize(float[] values)
  {
    var norm = 0.0;
    for (var i = 0; i < values.Length; i++)
      norm += (double)values[i] * values[i];
    var length = Math.Sqrt(norm);
    var result = new float[values.Length];
    for (var i = 0; i < values.Length; i++)
      result[i] = (float)(values[i] / length);
    return result;
  }

  private static (int Camera, DateTime DetectedAt) RowMeta(int row, DateTime endAt)
  {
    var camera = row < DominanceClusterRows ? 0
      : row == DominanceClusterRows ? 1
      : (row * 7 + row / 200) % CameraCount;
    var start = endAt.AddDays(-Days);
    var fraction = (double)row / (TotalVectors - 1);
    var at = start.AddTicks((long)(endAt.Subtract(start).Ticks * fraction));
    return (camera, DateTime.SpecifyKind(at, DateTimeKind.Utc));
  }

  private static bool PerfEnabled(string? dsn)
  {
    if (string.IsNullOrWhiteSpace(dsn))
      return false;
    var database = new NpgsqlConnectionStringBuilder(dsn).Database ?? string.Empty;
    if (database.Contains("perf", StringComparison.OrdinalIgnoreCase))
      return true;
    if (Environment.GetEnvironmentVariable(AllowVariable) == "1")
      return true;
    Assert.Fail(
      $"Refusing to seed 1 000 000 rows into a database whose name has no 'perf'; "
      + $"set {AllowVariable}=1 to override");
    return false;
  }

  private sealed record Scenario(
    string Name, DateTime FromUtc, DateTime ToUtc, string[] Cameras,
    float[][] Probes, int Limit, float? MinScore)
  {
    public EmbeddingSearchQuery ToQuery() =>
      new(PersonKind, Model, Probes, FromUtc, ToUtc, Cameras, Limit);
  }

  private sealed class Perf : IAsyncDisposable
  {
    public NpgsqlDataSource DataSource { get; }
    public IDbContextFactory<AnalyticsDbContext> Factory { get; }
    public DateTime EndAt { get; }
    public MarkerMetrics Metrics { get; }

    private Perf(
      NpgsqlDataSource dataSource, IDbContextFactory<AnalyticsDbContext> factory,
      DateTime endAt, MarkerMetrics metrics)
    {
      DataSource = dataSource;
      Factory = factory;
      EndAt = endAt;
      Metrics = metrics;
    }

    public ValueTask DisposeAsync() => DataSource.DisposeAsync();

    public static async Task<Perf> OpenAsync(string dsn)
    {
      var baseBuilder = new NpgsqlDataSourceBuilder(dsn);
      baseBuilder.UseVector();
      bool reuseDataset;
      await using (var baseSource = baseBuilder.Build())
      {
        await using var baseConnection = await baseSource.OpenConnectionAsync();
        reuseDataset = await PrepareSchemaAsync(baseConnection);
      }

      var dataSourceBuilder = new NpgsqlDataSourceBuilder(
        new NpgsqlConnectionStringBuilder(dsn)
        {
          SearchPath = $"{Schema}, public",
        }.ConnectionString);
      dataSourceBuilder.UseVector();
      var dataSource = dataSourceBuilder.Build();
      var options = new DbContextOptionsBuilder<AnalyticsDbContext>()
        .UseNpgsql(dataSource, o => o.UseVector())
        .Options;
      var factory = new TestFactory(options);

      var marker = reuseDataset ? await ReadMarkerAsync(dataSource) : null;
      if (marker is not null)
      {
        var perf = new Perf(dataSource, factory, marker.EndAt, marker);
        if (!await HnswIndexValidAsync(dataSource))
        {
          var built = await BuildIndexWithConcurrencyAsync(perf);
          await UpdateMarkerAsync(dataSource, built);
          return new Perf(dataSource, factory, marker.EndAt, built);
        }
        return perf;
      }

      var endAt = TruncateToMilliseconds(DateTime.UtcNow);
      await RunMigrationsAndSeedAsync(dataSource, endAt);
      var (migrationMs, walBytes) = await RunSearchMigrationAsync(dataSource);
      // The current model also expects the later stage 3/4 columns/tables.
      await using (var connection = await dataSource.OpenConnectionAsync())
      {
        await AnalyticsPostgres.RunMigrationAsync(connection, "0003_sessions_idempotency.sql");
        await AnalyticsPostgres.RunMigrationAsync(connection, "0004_node_ownership.sql");
      }
      var baseline = new MarkerMetrics(
        endAt, migrationMs, walBytes, 0, 0, 0, 0, 0, 0, 0);
      await CreateMarkerTableAsync(dataSource);
      await InsertMarkerAsync(dataSource, baseline);
      var fresh = new Perf(dataSource, factory, endAt, baseline);
      var metrics = await BuildIndexWithConcurrencyAsync(fresh);
      await UpdateMarkerAsync(dataSource, metrics);
      return new Perf(dataSource, factory, endAt, metrics);
    }

    private static async Task<bool> PrepareSchemaAsync(NpgsqlConnection connection)
    {
      var markerExists = (bool)(await new NpgsqlCommand(
        $"SELECT to_regclass('{Schema}.{MarkerTable}') IS NOT NULL", connection)
        .ExecuteScalarAsync())!;
      if (markerExists)
      {
        await using var version = new NpgsqlCommand(
          $"SELECT count(*) FROM {Schema}.{MarkerTable} WHERE version = @version", connection);
        version.Parameters.AddWithValue("version", SeedVersion);
        var count = (long)(await version.ExecuteScalarAsync())!;
        if (count > 0)
          return true;
      }
      await using (var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {Schema} CASCADE", connection))
        await drop.ExecuteNonQueryAsync();
      await using (var create = new NpgsqlCommand($"CREATE SCHEMA {Schema}", connection))
        await create.ExecuteNonQueryAsync();
      // Install the extension before the data source is built so Npgsql loads the vector type.
      await using (var extension = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS vector", connection))
        await extension.ExecuteNonQueryAsync();
      return false;
    }

    private static async Task RunMigrationsAndSeedAsync(
      NpgsqlDataSource dataSource, DateTime endAt)
    {
      await using var connection = await dataSource.OpenConnectionAsync();
      await AnalyticsPostgres.RunMigrationAsync(connection, "0000_init.sql");
      await AnalyticsPostgres.RunMigrationAsync(connection, "0001_identity.sql");

      await using (var detections = await connection.BeginBinaryImportAsync(
        "COPY detections (id, camera_id, track_id, kind, confidence, detected_at) "
        + "FROM STDIN (FORMAT BINARY)"))
      {
        for (var row = 0; row < TotalVectors; row++)
        {
          var (camera, at) = RowMeta(row, endAt);
          await detections.StartRowAsync();
          await detections.WriteAsync((long)(row + 1), NpgsqlDbType.Bigint);
          await detections.WriteAsync(CameraGuid(camera), NpgsqlDbType.Uuid);
          await detections.WriteAsync((long)(row + 1), NpgsqlDbType.Bigint);
          await detections.WriteAsync(PersonKind, NpgsqlDbType.Text);
          await detections.WriteAsync(0.9f, NpgsqlDbType.Real);
          await detections.WriteAsync(at, NpgsqlDbType.TimestampTz);
          if (row % 100_000 == 99_999)
            Console.WriteLine($"VmsAnalytics perf seed detections {row + 1}/{TotalVectors}");
        }
        await detections.CompleteAsync();
      }

      await using (var embeddings = await connection.BeginBinaryImportAsync(
        "COPY detection_embeddings (detection_id, kind, dim, embedding, model) "
        + "FROM STDIN (FORMAT BINARY)"))
      {
        for (var row = 0; row < TotalVectors; row++)
        {
          var vector = VectorForRow(row);
          await embeddings.StartRowAsync();
          await embeddings.WriteAsync((long)(row + 1), NpgsqlDbType.Bigint);
          await embeddings.WriteAsync(PersonKind, NpgsqlDbType.Text);
          await embeddings.WriteAsync(Dim, NpgsqlDbType.Integer);
          await embeddings.WriteAsync(new Vector(vector), "vector");
          await embeddings.WriteAsync(Model, NpgsqlDbType.Text);
          if (row % 100_000 == 99_999)
            Console.WriteLine($"VmsAnalytics perf seed embeddings {row + 1}/{TotalVectors}");
        }
        await embeddings.CompleteAsync();
      }

      await using (var reset = new NpgsqlCommand(
        "SELECT setval(pg_get_serial_sequence('detections', 'id'), "
        + "(SELECT max(id) FROM detections))", connection))
      {
        await reset.ExecuteScalarAsync();
      }
      await using (var analyze = new NpgsqlCommand(
        "ANALYZE detections; ANALYZE detection_embeddings;", connection))
      {
        await analyze.ExecuteNonQueryAsync();
      }
    }

    private static async Task<(double Ms, long WalBytes)> RunSearchMigrationAsync(
      NpgsqlDataSource dataSource)
    {
      await using var connection = await dataSource.OpenConnectionAsync();
      var before = (string)(await new NpgsqlCommand(
        "SELECT pg_current_wal_lsn()::text", connection).ExecuteScalarAsync())!;
      var script = await File.ReadAllTextAsync(
        Path.Combine(AppContext.BaseDirectory, "Grpc", "migrations", "0002_search.sql"));
      var sw = Stopwatch.StartNew();
      await using (var tx = await connection.BeginTransactionAsync())
      {
        await using (var command = new NpgsqlCommand(script, connection, tx))
        {
          command.CommandTimeout = 0;
          await command.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
      }
      sw.Stop();
      await using var walCommand = new NpgsqlCommand(
        "SELECT pg_wal_lsn_diff(pg_current_wal_lsn(), CAST(@before AS pg_lsn))::bigint",
        connection);
      walCommand.Parameters.AddWithValue("before", before);
      var wal = (long)(await walCommand.ExecuteScalarAsync())!;
      return (sw.Elapsed.TotalMilliseconds, wal);
    }

    private static async Task CreateMarkerTableAsync(NpgsqlDataSource dataSource)
    {
      await using var connection = await dataSource.OpenConnectionAsync();
      await using var command = new NpgsqlCommand($"""
        CREATE TABLE {MarkerTable} (
          version integer PRIMARY KEY,
          created_at timestamptz NOT NULL,
          end_at timestamptz NOT NULL,
          total_vectors bigint NOT NULL,
          migration_ms double precision NOT NULL,
          migration_wal_bytes bigint NOT NULL,
          hnsw_build_ms double precision NOT NULL,
          hnsw_index_bytes bigint NOT NULL,
          concurrent_writes bigint NOT NULL,
          concurrent_write_failures integer NOT NULL,
          concurrent_searches integer NOT NULL,
          concurrent_search_max_ms double precision NOT NULL,
          concurrent_search_budget_failures integer NOT NULL
        )
        """, connection);
      await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertMarkerAsync(
      NpgsqlDataSource dataSource, MarkerMetrics metrics)
    {
      await using var connection = await dataSource.OpenConnectionAsync();
      await using var command = new NpgsqlCommand($"""
        INSERT INTO {MarkerTable}
          (version, created_at, end_at, total_vectors, migration_ms, migration_wal_bytes,
           hnsw_build_ms, hnsw_index_bytes, concurrent_writes, concurrent_write_failures,
           concurrent_searches, concurrent_search_max_ms, concurrent_search_budget_failures)
        VALUES (@version, now(), @endAt, @rows, @migrationMs, @wal, @buildMs, @indexBytes,
                @writes, @writeFailures, @searches, @searchMaxMs, @budgetFailures)
        """, connection);
      command.Parameters.AddWithValue("version", SeedVersion);
      AddMetricsParameters(command, metrics);
      await command.ExecuteNonQueryAsync();
    }

    private static async Task UpdateMarkerAsync(
      NpgsqlDataSource dataSource, MarkerMetrics metrics)
    {
      await using var connection = await dataSource.OpenConnectionAsync();
      await using var command = new NpgsqlCommand($"""
        UPDATE {MarkerTable}
        SET hnsw_build_ms = @buildMs,
            hnsw_index_bytes = @indexBytes,
            concurrent_writes = @writes,
            concurrent_write_failures = @writeFailures,
            concurrent_searches = @searches,
            concurrent_search_max_ms = @searchMaxMs,
            concurrent_search_budget_failures = @budgetFailures
        WHERE version = @version
        """, connection);
      command.Parameters.AddWithValue("version", SeedVersion);
      AddMetricsParameters(command, metrics);
      await command.ExecuteNonQueryAsync();
    }

    private static void AddMetricsParameters(NpgsqlCommand command, MarkerMetrics metrics)
    {
      command.Parameters.AddWithValue("endAt", metrics.EndAt);
      command.Parameters.AddWithValue("rows", (long)TotalVectors);
      command.Parameters.AddWithValue("migrationMs", metrics.MigrationMs);
      command.Parameters.AddWithValue("wal", metrics.MigrationWalBytes);
      command.Parameters.AddWithValue("buildMs", metrics.HnswBuildMs);
      command.Parameters.AddWithValue("indexBytes", metrics.HnswIndexBytes);
      command.Parameters.AddWithValue("writes", metrics.ConcurrentWrites);
      command.Parameters.AddWithValue("writeFailures", metrics.ConcurrentWriteFailures);
      command.Parameters.AddWithValue("searches", metrics.ConcurrentSearches);
      command.Parameters.AddWithValue("searchMaxMs", metrics.ConcurrentSearchMaxMs);
      command.Parameters.AddWithValue("budgetFailures", metrics.ConcurrentSearchBudgetFailures);
    }

    private static async Task<MarkerMetrics?> ReadMarkerAsync(NpgsqlDataSource dataSource)
    {
      await using var connection = await dataSource.OpenConnectionAsync();
      await using var command = new NpgsqlCommand($"""
        SELECT end_at, migration_ms, migration_wal_bytes, hnsw_build_ms, hnsw_index_bytes,
               concurrent_writes, concurrent_write_failures, concurrent_searches,
               concurrent_search_max_ms, concurrent_search_budget_failures
        FROM {MarkerTable}
        WHERE version = @version
        """, connection);
      command.Parameters.AddWithValue("version", SeedVersion);
      await using var reader = await command.ExecuteReaderAsync();
      if (!await reader.ReadAsync())
        return null;
      return new MarkerMetrics(
        reader.GetDateTime(0),
        reader.GetDouble(1),
        reader.GetInt64(2),
        reader.GetDouble(3),
        reader.GetInt64(4),
        reader.GetInt64(5),
        reader.GetInt32(6),
        reader.GetInt32(7),
        reader.GetDouble(8),
        reader.GetInt32(9));
    }

    private static async Task<bool> HnswIndexValidAsync(NpgsqlDataSource dataSource)
    {
      var name = EmbeddingSearchIndexer.IndexName(PersonKind, Model, Dim);
      await using var connection = await dataSource.OpenConnectionAsync();
      await using var command = new NpgsqlCommand("""
        SELECT i.indisvalid
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        JOIN pg_index i ON i.indexrelid = c.oid
        WHERE n.nspname = current_schema() AND c.relname = @name
        """, connection);
      command.Parameters.AddWithValue("name", name);
      var result = await command.ExecuteScalarAsync();
      return result is true;
    }

    private static async Task<MarkerMetrics> BuildIndexWithConcurrencyAsync(Perf perf)
    {
      var indexer = new EmbeddingSearchIndexer(
        perf.DataSource, new EmbeddingSpaceRegistry(),
        NullLogger<EmbeddingSearchIndexer>.Instance);
      var store = new PostgresEmbeddingSearchStore(perf.Factory, DefaultBudget);
      using var cts = new CancellationTokenSource();
      var writes = 0L;
      var writeFailures = 0;
      var writeMaxMs = 0.0;
      var searches = 0;
      var searchBudgetFailures = 0;
      var searchMaxMs = 0.0;

      var writer = Task.Run(async () =>
      {
        var nextId = (long)TotalVectors + 1;
        var batchesDone = 0;
        while (!cts.IsCancellationRequested && batchesDone < ConcurrentWriteBatches)
        {
          batchesDone++;
          try
          {
            var sw = Stopwatch.StartNew();
            await InsertConcurrentBatchAsync(perf, nextId, WriterBatchRows);
            sw.Stop();
            nextId += WriterBatchRows;
            Interlocked.Add(ref writes, WriterBatchRows);
            Interlocked.Exchange(ref writeMaxMs, Math.Max(writeMaxMs, sw.Elapsed.TotalMilliseconds));
          }
          catch (Exception)
          {
            Interlocked.Increment(ref writeFailures);
          }
          try
          {
            await Task.Delay(WriterInterval, cts.Token);
          }
          catch (OperationCanceledException)
          {
            break;
          }
        }
      });

      var searchQuery = ScenarioQuery(
        perf.EndAt - QuickSearchWindow, perf.EndAt, [CameraIdString(0)],
        [DefaultProbe.Value], Limit);
      var searcher = Task.Run(async () =>
      {
        var searchesDone = 0;
        while (!cts.IsCancellationRequested && searchesDone < ConcurrentSearchRuns)
        {
          searchesDone++;
          try
          {
            var sw = Stopwatch.StartNew();
            await store.SearchAsync(searchQuery, default);
            sw.Stop();
            Interlocked.Increment(ref searches);
            Interlocked.Exchange(ref searchMaxMs, Math.Max(searchMaxMs, sw.Elapsed.TotalMilliseconds));
          }
          catch (SearchBudgetExceededException)
          {
            Interlocked.Increment(ref searchBudgetFailures);
          }
          catch (Exception)
          {
            // A dropped connection while the index is being built is not a budget failure.
          }
          try
          {
            await Task.Delay(SearchInterval, cts.Token);
          }
          catch (OperationCanceledException)
          {
            break;
          }
        }
      });

      var buildSw = Stopwatch.StartNew();
      try
      {
        await indexer.EnsureIndexesAsync();
      }
      finally
      {
        cts.Cancel();
        await Task.WhenAll(writer, searcher);
        buildSw.Stop();
      }

      var indexName = EmbeddingSearchIndexer.IndexName(PersonKind, Model, Dim);
      var indexBytes = await RelationSizeAsync(perf.DataSource, indexName);
      Console.WriteLine(
        $"VmsAnalytics perf build done: ms={buildSw.Elapsed.TotalMilliseconds:F0} "
        + $"index_bytes={indexBytes} writes={writes} write_failures={writeFailures} "
        + $"write_max_ms={writeMaxMs:F1} searches={searches} search_max_ms={searchMaxMs:F1} "
        + $"search_budget_failures={searchBudgetFailures}");
      if (writes == 0 || searches == 0)
        throw new InvalidOperationException(
          $"concurrent activity did not run during index build: writes={writes} searches={searches}");
      if (writeFailures > 0)
        throw new InvalidOperationException($"concurrent writes failed {writeFailures} times during index build");
      if (searchBudgetFailures > 0)
        throw new InvalidOperationException(
          $"search exceeded budget {searchBudgetFailures} times during index build");

      return perf.Metrics with
      {
        HnswBuildMs = buildSw.Elapsed.TotalMilliseconds,
        HnswIndexBytes = indexBytes,
        ConcurrentWrites = writes,
        ConcurrentWriteFailures = writeFailures,
        ConcurrentSearches = searches,
        ConcurrentSearchMaxMs = searchMaxMs,
        ConcurrentSearchBudgetFailures = searchBudgetFailures,
      };
    }

    private static async Task InsertConcurrentBatchAsync(
      Perf perf, long firstId, int count)
    {
      await using var connection = await perf.DataSource.OpenConnectionAsync();
      await using var tx = await connection.BeginTransactionAsync();
      var rng = new Random((int)(firstId % int.MaxValue));
      for (var row = 0; row < count; row++)
      {
        var id = firstId + row;
        var at = perf.EndAt.AddSeconds(-1);
        var camera = CameraGuid(0);
        var vector = RandomUniformVector(rng);
        await using (var detection = new NpgsqlCommand("""
          INSERT INTO detections (id, camera_id, track_id, kind, confidence, detected_at, server_id)
          VALUES (@id, @camera, @track, @kind, 0.9, @at, 'vms')
          """, connection, tx))
        {
          detection.Parameters.AddWithValue("id", id);
          detection.Parameters.AddWithValue("camera", camera);
          detection.Parameters.AddWithValue("track", id);
          detection.Parameters.AddWithValue("kind", PersonKind);
          detection.Parameters.AddWithValue("at", at);
          await detection.ExecuteNonQueryAsync();
        }
        await using (var embedding = new NpgsqlCommand("""
          INSERT INTO detection_embeddings
            (detection_id, kind, model, dim, embedding, camera_id, detected_at)
          VALUES (@detection, @kind, @model, @dim, @embedding, @camera, @at)
          """, connection, tx))
        {
          embedding.Parameters.AddWithValue("detection", id);
          embedding.Parameters.AddWithValue("kind", PersonKind);
          embedding.Parameters.AddWithValue("model", Model);
          embedding.Parameters.AddWithValue("dim", Dim);
          embedding.Parameters.Add(new NpgsqlParameter("embedding", new Vector(vector)));
          embedding.Parameters.AddWithValue("camera", camera);
          embedding.Parameters.AddWithValue("at", at);
          await embedding.ExecuteNonQueryAsync();
        }
      }
      await tx.CommitAsync();
    }

    private static async Task<long> RelationSizeAsync(
      NpgsqlDataSource dataSource, string relation)
    {
      await using var connection = await dataSource.OpenConnectionAsync();
      await using var command = new NpgsqlCommand(
        "SELECT pg_relation_size(to_regclass(@relation))::bigint", connection);
      command.Parameters.AddWithValue("relation", relation);
      var size = await command.ExecuteScalarAsync();
      return size is null or DBNull ? 0 : (long)size;
    }

    private static DateTime TruncateToMilliseconds(DateTime value) =>
      new(value.Ticks / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond,
        DateTimeKind.Utc);

    private sealed class TestFactory(DbContextOptions<AnalyticsDbContext> options)
      : IDbContextFactory<AnalyticsDbContext>
    {
      public AnalyticsDbContext CreateDbContext() => new(options);
      public Task<AnalyticsDbContext> CreateDbContextAsync(CancellationToken ct = default) =>
        Task.FromResult(new AnalyticsDbContext(options));
    }
  }

  private sealed record MarkerMetrics(
    DateTime EndAt,
    double MigrationMs,
    long MigrationWalBytes,
    double HnswBuildMs,
    long HnswIndexBytes,
    long ConcurrentWrites,
    int ConcurrentWriteFailures,
    int ConcurrentSearches,
    double ConcurrentSearchMaxMs,
    int ConcurrentSearchBudgetFailures);
}
