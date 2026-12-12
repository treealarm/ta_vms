using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using VmsDb;
using VmsMap.Db;
using VmsMap.Domain;
using Xunit.Abstractions;

namespace VmsMap.Tests;

// The seed SQL below is built only from compile-time constants and integers; it never carries
// user input, so the injection analyser's raw-SQL warnings are noise here.
#pragma warning disable EF1002, EF1003

// The journal's rights filter at scale. Two independent databases so the trees do not mix:
//   * VMS_MAP_PERF_DSN       -- thousands of nodes, 1M events, the A/B comparison;
//   * VMS_MAP_PERF_LARGE_DSN -- 100 000 cameras (~300k nodes), 1M events, the full path.
// Both are opt-in and refuse a database whose name does not contain "perf" (they seed a million
// rows), mirroring the other Postgres tests: without the variables every test returns.
[Trait("Category", "Perf")]
public class EventJournalRightsPerfTests
{
  private const int SmallCameras = 1_000;
  private const int LargeCameras = 100_000;
  private const int Events = 1_000_000;
  private const int PageSize = 100;
  private const int Pages = 5;
  // The loop is bounded so a pathological run stays finite; 100 candidate pages (10k rows) is
  // enough to show it cannot fill a page at 0.1% visible, while 20 rounds stay affordable.
  private const int MaxCandidatePages = 100;
  // Both A and B are sampled the same way: one warm-up run, then 20 measured runs, reported as
  // p50 and p95. Never compare a median for one with a best-of for the other.
  private const int Rounds = 20;
  // The cached-scope series uses 100 rounds: p95 over 20 samples is effectively the single worst
  // value, which is too coarse to say anything about a cache hit. Cold loads are slow and stable,
  // so 20 measured runs are enough there.
  private const int CacheRounds = 100;
  private const int ColdRounds = 20;
  private const int SeedVersion = 2;
  private const string SmallKey = "small";
  private const string LargeKey = "large";
  private const string Enforced = "enforced";
  private const string Open = "open";

  private readonly ITestOutputHelper _output;

  public EventJournalRightsPerfTests(ITestOutputHelper output)
  {
    _output = output;
  }

  [Fact]
  public async Task SmallDatasetComparesTheQueryWithTheKeysetLoop()
  {
    var dsn = Environment.GetEnvironmentVariable("VMS_MAP_PERF_DSN");
    if (!PerfEnabled(dsn))
      return;

    await using var perf = await OpenAsync(dsn!, SmallKey, SmallCameras, 1);
    if (perf is null)
      return;

    await RunComparisonAsync(perf, SmallCameras, "thousands of nodes");
  }

  [Fact]
  public async Task LargeDatasetMeasuresTheFullPath()
  {
    var dsn = Environment.GetEnvironmentVariable("VMS_MAP_PERF_LARGE_DSN");
    if (!PerfEnabled(dsn))
      return;

    await using var perf = await OpenAsync(dsn!, LargeKey, LargeCameras, 2);
    if (perf is null)
      return;

    await RunComparisonAsync(perf, LargeCameras, "100k cameras");
  }

  [Fact]
  public async Task LargeDatasetMeasuresTheCachedScope()
  {
    var dsn = Environment.GetEnvironmentVariable("VMS_MAP_PERF_LARGE_DSN");
    if (!PerfEnabled(dsn))
      return;

    await using var perf = await OpenAsync(dsn!, LargeKey, LargeCameras, 2);
    if (perf is null)
      return;

    await MeasureCachedScopeAsync(perf);
  }

  private static bool PerfEnabled(string? dsn)
  {
    if (string.IsNullOrWhiteSpace(dsn))
      return false;

    var database = new NpgsqlConnectionStringBuilder(dsn).Database ?? string.Empty;
    if (database.Contains("perf", StringComparison.OrdinalIgnoreCase))
      return true;

    if (Environment.GetEnvironmentVariable("VMS_MAP_PERF_ALLOW") == "1")
      return true;

    Assert.Fail("Refusing to seed a million rows into a database whose name has no 'perf'; "
      + "set VMS_MAP_PERF_ALLOW=1 to override");
    return false;
  }

  private sealed record Perf(
    NpgsqlDataSource DataSource,
    VmsMapDbContext Db,
    EventsService Events,
    RightsService Rights,
    CommandCounter Counter) : IAsyncDisposable
  {
    public async ValueTask DisposeAsync()
    {
      await Db.DisposeAsync();
      await DataSource.DisposeAsync();
    }
  }

  private static async Task<Perf?> OpenAsync(
    string dsn, string key, int cameras, int cameraStartOffset)
  {
    await using (var migration = new NpgsqlDataSourceBuilder(dsn).Build())
    {
      await new VmsDbMigrator(migration, "VmsMapPerf", AppContext.BaseDirectory, "7743512881")
        .MigrateAsync();
    }

    var builder = new NpgsqlDataSourceBuilder(dsn);
    builder.EnableDynamicJson();
    builder.UseNetTopologySuite();
    var dataSource = builder.Build();

    var counter = new CommandCounter();
    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseNpgsql(dataSource, o => o.UseNetTopologySuite())
      .AddInterceptors(counter)
      .Options;
    var db = new VmsMapDbContext(options);

    await SeedAsync(db, key, cameras, cameraStartOffset);

    var map = new MapDb(db);
    // A/B run with the production cache: the published baseline was uncached, so the delta this
    // produces is the point of the comparison.
    var cache = new TreeStructureCache(TimeProvider.System);
    return new Perf(dataSource, db, new EventsService(db, map), new RightsService(db, cache), counter);
  }

  // ── Seeding ────────────────────────────────────────────────────────────────────────────────

  private static async Task SeedAsync(
    VmsMapDbContext db, string key, int cameras, int cameraStartOffset)
  {
    await db.Database.ExecuteSqlRawAsync("""
      CREATE TABLE IF NOT EXISTS perf_dataset (
        key       text PRIMARY KEY,
        cameras   integer NOT NULL,
        events    integer NOT NULL,
        seeded_at timestamptz NOT NULL DEFAULT now()
      );
      ALTER TABLE perf_dataset ADD COLUMN IF NOT EXISTS version integer NOT NULL DEFAULT 1;
      """);

    // The version lets a change to the seed (a new subject, a different mix) re-seed an existing
    // database instead of silently measuring the old one. The stored sizes and the actual row
    // counts guard the other way round: a seed whose numbers changed without a version bump, or a
    // database left half-seeded, is rebuilt rather than measured as if it were the dataset asked
    // for.
    var seeded = await db.Database
      .SqlQuery<int>($"""
        SELECT count(*)::int AS "Value" FROM perf_dataset WHERE key = {key}
          AND version = {SeedVersion} AND cameras = {cameras} AND events = {Events}
        """)
      .SingleAsync();
    if (seeded > 0)
    {
      var eventRows = await db.Database
        .SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM events").SingleAsync();
      var objectRows = await db.Database
        .SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM objects").SingleAsync();
      if (eventRows == Events && objectRows == ExpectedObjects(cameras))
        return;
    }

    var cameraBase = cameraStartOffset * 1_000_000;
    var replicaBase = cameraBase + cameras;
    var partBase = replicaBase + cameras;

    await db.Database.ExecuteSqlRawAsync(
      "TRUNCATE events, alarms, objects CASCADE; DELETE FROM rights; DELETE FROM device_node; "
      + "DELETE FROM device_placement;");

    // Postgres has no uuid arithmetic, so a node id is built from its decimal number in SQL.
    static string Node(long baseNumber, string offset) =>
      $"('00000000-0000-0000-0000-' || lpad(({baseNumber} + {offset})::text, 12, '0'))::uuid";

    // Root and ten spaces.
    await db.Database.ExecuteSqlRawAsync(
      $"INSERT INTO objects (id, parent_id, name) VALUES ({Node(1, "0")}, NULL, 'root') "
      + "ON CONFLICT (id) DO NOTHING;");
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO objects (id, parent_id, name) "
      + $"SELECT {Node(10, "i")}, {Node(1, "0")}, 'space ' || i "
      + "FROM generate_series(0, 9) i ON CONFLICT (id) DO NOTHING;");

    // Cameras under the spaces, one reference replica each, one digital input each.
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO objects (id, parent_id, name) "
      + $"SELECT {Node(cameraBase, "i")}, {Node(10, "i % 10")}, 'camera ' || i "
      + $"FROM generate_series(0, {cameras - 1}) i ON CONFLICT (id) DO NOTHING;");
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO objects (id, parent_id, owner_id, name) "
      + $"SELECT {Node(replicaBase, "i")}, {Node(10, "i % 10")}, {Node(cameraBase, "i")}, "
      + "'camera picture ' || i "
      + $"FROM generate_series(0, {cameras - 1}) i ON CONFLICT (id) DO NOTHING;");
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO objects (id, parent_id, name) "
      + $"SELECT {Node(partBase, "i")}, {Node(cameraBase, "i")}, 'input ' || i "
      + $"FROM generate_series(0, {cameras - 1}) i ON CONFLICT (id) DO NOTHING;");

    // The registry that makes a camera node a device and its input a part of it, and the
    // reference placement that anchors the device in the space it is drawn in.
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO device_node (object_id, source_kind, source_id, part_kind, part_token) "
      + $"SELECT {Node(cameraBase, "i")}, 'camera', {Node(cameraBase, "i")}, 'device', '' "
      + $"FROM generate_series(0, {cameras - 1}) i ON CONFLICT DO NOTHING;");
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO device_node (object_id, source_kind, source_id, part_kind, part_token) "
      + $"SELECT {Node(partBase, "i")}, 'camera', {Node(cameraBase, "i")}, 'digital_input', '1' "
      + $"FROM generate_series(0, {cameras - 1}) i ON CONFLICT DO NOTHING;");
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO device_placement (object_id, device_id, is_reference) "
      + $"SELECT {Node(replicaBase, "i")}, {Node(cameraBase, "i")}, true "
      + $"FROM generate_series(0, {cameras - 1}) i ON CONFLICT DO NOTHING;");

    // Rights: 90%, 50%, 5% and 0.1%, plus a foreign row so open mode has something to close.
    await db.Database.ExecuteSqlRawAsync("DELETE FROM rights WHERE subject IN "
      + "('op90', 'op50', 'op5', 'op001', 'other');");
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO rights (object_id, subject, action) "
      + $"SELECT {Node(cameraBase, "i")}, 'op90', 'view' "
      + $"FROM generate_series(0, {cameras - 1}) i WHERE i % 10 <> 0 ON CONFLICT DO NOTHING;");
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO rights (object_id, subject, action) "
      + $"SELECT {Node(cameraBase, "i")}, 'op50', 'view' "
      + $"FROM generate_series(0, {cameras - 1}) i WHERE i % 2 = 0 ON CONFLICT DO NOTHING;");
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO rights (object_id, subject, action) "
      + $"SELECT {Node(cameraBase, "i")}, 'op5', 'view' "
      + $"FROM generate_series(0, {cameras - 1}) i WHERE i % 20 = 0 ON CONFLICT DO NOTHING;");
    // 0.1%: one camera of a thousand, so the same predicate means 1 camera here and 100 in the
    // large tree.
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO rights (object_id, subject, action) "
      + $"SELECT {Node(cameraBase, "i")}, 'op001', 'view' "
      + $"FROM generate_series(0, {cameras - 1}) i WHERE i % 1000 = 0 ON CONFLICT DO NOTHING;");
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO rights (object_id, subject, action) "
      + $"VALUES ({Node(10, "0")}, 'other', 'edit') ON CONFLICT DO NOTHING;");
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO rights_mode (id, mode) VALUES (true, 'enforced') "
      + "ON CONFLICT (id) DO UPDATE SET mode = 'enforced';");

    // A million events, uniformly across the cameras and spread over time.
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO events (id, object_id, event_name, event_priority, \"timestamp\", param0, param1) "
      + "SELECT gen_random_uuid(), "
      + $"{Node(cameraBase, "g % " + cameras)} , "
      + "(ARRAY['sensor', 'relay', 'alarm'])[1 + (g % 3)], 0, "
      + $"now() - (g || ' seconds')::interval, 'p0', 'p1' "
      + $"FROM generate_series(1, {Events}) g;");

    await db.Database.ExecuteSqlRawAsync(
      "ANALYZE events; ANALYZE objects; ANALYZE rights; ANALYZE device_node; "
      + "ANALYZE device_placement;");
    await db.Database.ExecuteSqlRawAsync(
      $"INSERT INTO perf_dataset (key, cameras, events, version) "
      + $"VALUES ('{key}', {cameras}, {Events}, {SeedVersion}) "
      + "ON CONFLICT (key) DO UPDATE SET cameras = EXCLUDED.cameras, "
      + "events = EXCLUDED.events, version = EXCLUDED.version, seeded_at = now();");
  }

  // Root, ten spaces, and a camera with its reference replica and its digital input.
  private static int ExpectedObjects(int cameras) => 1 + 10 + 3 * cameras;

  // ── Measurement ───────────────────────────────────────────────────────────────────────────

  private async Task RunComparisonAsync(Perf perf, int cameras, string label)
  {
    var callers = new (string Name, CallerContext Caller)[]
    {
      ("admin", new CallerContext("admin", ["admin"], Unrestricted: false)),
      ("90%", new CallerContext("op90", [], Unrestricted: false)),
      ("50%", new CallerContext("op50", [], Unrestricted: false)),
      ("5%", new CallerContext("op5", [], Unrestricted: false)),
      ("0.1%", new CallerContext("op001", [], Unrestricted: false)),
      ("no rights", new CallerContext("nobody", [], Unrestricted: false)),
    };

    _output.WriteLine($"== {label}: {cameras} cameras, {Events} events ==");
    _output.WriteLine("scenario\tpage\tA_scope_p50\tA_scope_p95\tA_page_p50\tA_page_p95"
      + "\tA_p50\tA_p95\tA_cmds\tA_kind\tA_hasMore\tB_p50\tB_p95\tB_cmds\tB_scanned");

    await SetModeAsync(perf, Enforced);
    foreach (var (name, caller) in callers)
      await MeasureAsync(perf, name, caller);

    // Open mode: rows anywhere above close a node, so the scope is the hidden set's complement.
    await SetModeAsync(perf, Open);
    var openCaller = new CallerContext("op5", [], Unrestricted: false);
    await MeasureAsync(perf, "open mode", openCaller);
    await SetModeAsync(perf, Enforced);
  }

  private static Task SetModeAsync(Perf perf, string mode) =>
    perf.Db.Database.ExecuteSqlRawAsync(
      $"UPDATE rights_mode SET mode = '{mode}';");

  private async Task MeasureAsync(Perf perf, string scenario, CallerContext caller)
  {
    string? aCursor = null;
    string? bCursor = null;

    for (var page = 1; page <= Pages; page++)
    {
      // Alternate which variant runs first: otherwise the same one always warms the shared
      // buffers and the OS page cache for the other. Each variant still has its own warm-up.
      PageResult a;
      LoopResult b;
      if (page % 2 == 1)
      {
        a = await MeasureAAsync(perf, caller, aCursor);
        b = await MeasureBAsync(perf, caller, bCursor);
      }
      else
      {
        b = await MeasureBAsync(perf, caller, bCursor);
        a = await MeasureAAsync(perf, caller, aCursor);
      }

      _output.WriteLine($"{scenario}\t{page}\t{a.ScopeP50Ms:F1}\t{a.ScopeP95Ms:F1}"
        + $"\t{a.PageP50Ms:F1}\t{a.PageP95Ms:F1}\t{a.P50Ms:F1}\t{a.P95Ms:F1}\t{a.Commands}"
        + $"\t{a.Kind}\t{a.HasMore}\t{b.P50Ms:F1}\t{b.P95Ms:F1}\t{b.Commands}\t{b.Scanned}");

      if (a.Events.Count == 0 || !a.HasMore)
        break;

      aCursor = a.Events[^1].id;
      bCursor = b.Events.Count > 0 ? b.Events[^1].id : null;
      if (bCursor is null)
        break;
    }
  }

  private sealed record PageResult(
    double ScopeP50Ms, double ScopeP95Ms, double PageP50Ms, double PageP95Ms,
    double P50Ms, double P95Ms, int Commands, NodeScopeKind Kind, bool HasMore,
    IReadOnlyList<EventDTO> Events);

  private sealed record LoopResult(
    double P50Ms, double P95Ms, int Commands, int Scanned, IReadOnlyList<EventDTO> Events);

  // Nearest-rank percentile: the same statistic for every scenario, A and B alike.
  private static double Percentile(List<double> values, double fraction)
  {
    var sorted = values.OrderBy(value => value).ToList();
    var index = Math.Clamp((int)Math.Ceiling(fraction * sorted.Count) - 1, 0, sorted.Count - 1);
    return sorted[index];
  }

  // Nearest-rank p50 for an even count is the lower middle value, so the run whose commands,
  // kind and scanned rows are reported is that one — the same run the p50 describes.
  private const int MedianIndex = (Rounds - 1) / 2;

  // One invocation's three intervals, measured inside the same call: the scope, the page query,
  // and the full path (transaction included). They are separate series, so every p50/p95 is a
  // real statistic — the page's cost is never inferred by subtracting one p95 from another.
  private sealed record AOnce(
    double ScopeMs, double PageMs, double TotalMs, int Commands, NodeScopeKind Kind,
    bool HasMore, List<EventDTO> Events);

  // The gRPC method's full path: one repeatable-read snapshot, the scope, and the page.
  private static async Task<PageResult> MeasureAAsync(
    Perf perf, CallerContext caller, string? cursor)
  {
    await RunAOnceAsync(perf, caller, cursor); // warm-up, not measured
    var runs = new List<AOnce>();
    for (var round = 0; round < Rounds; round++)
      runs.Add(await RunAOnceAsync(perf, caller, cursor));

    var scopes = runs.Select(r => r.ScopeMs).ToList();
    var pages = runs.Select(r => r.PageMs).ToList();
    var totals = runs.Select(r => r.TotalMs).ToList();
    var median = runs.OrderBy(r => r.TotalMs).ElementAt(MedianIndex);
    return new PageResult(
      Percentile(scopes, 0.50), Percentile(scopes, 0.95),
      Percentile(pages, 0.50), Percentile(pages, 0.95),
      Percentile(totals, 0.50), Percentile(totals, 0.95),
      median.Commands, median.Kind, median.HasMore, median.Events);
  }

  private static async Task<AOnce> RunAOnceAsync(
    Perf perf, CallerContext caller, string? cursor)
  {
    perf.Counter.Reset();
    var totalWatch = Stopwatch.StartNew();
    await using var transaction = await perf.Db.Database.BeginTransactionAsync(
      IsolationLevel.RepeatableRead);
    await perf.Db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
    var scopeWatch = Stopwatch.StartNew();
    var scope = await perf.Rights.GetVisibleNodesAsync(caller, default);
    scopeWatch.Stop();
    var pageWatch = Stopwatch.StartNew();
    var page = await perf.Events.GetEventsPageAsync(
      new SearchEventFilterDTO { count = PageSize, start_id = cursor }, scope, default);
    pageWatch.Stop();
    await transaction.CommitAsync();
    totalWatch.Stop();
    return new AOnce(
      scopeWatch.Elapsed.TotalMilliseconds, pageWatch.Elapsed.TotalMilliseconds,
      totalWatch.Elapsed.TotalMilliseconds, perf.Counter.Count, scope.Kind, page.HasMore,
      page.Events.ToList());
  }

  // ── The cached scope ──────────────────────────────────────────────────────────────────────

  // Cold, warm and production-TTL cost of GetVisibleNodesAsync alone on the same world the full
  // path uses. The gate is the warm p95; the production-TTL series says how often a real request
  // pays a reload, and the concurrent run shows that simultaneous misses share one load.
  private async Task MeasureCachedScopeAsync(Perf perf)
  {
    var callers = new (string Name, CallerContext Caller)[]
    {
      ("admin", new CallerContext("admin", ["admin"], Unrestricted: false)),
      ("90%", new CallerContext("op90", [], Unrestricted: false)),
      ("50%", new CallerContext("op50", [], Unrestricted: false)),
      ("5%", new CallerContext("op5", [], Unrestricted: false)),
      ("0.1%", new CallerContext("op001", [], Unrestricted: false)),
      ("no rights", new CallerContext("nobody", [], Unrestricted: false)),
    };

    _output.WriteLine("== cached scope: 100k cameras, 1M events ==");
    _output.WriteLine("scenario\tcold_p50\tcold_p95\twarm_p50\twarm_p95"
      + "\tprod_p50\tprod_p95\tprod_loads");

    await SetModeAsync(perf, Enforced);
    foreach (var (name, caller) in callers)
      await MeasureCachedAsync(perf, name, caller);

    await SetModeAsync(perf, Open);
    await MeasureCachedAsync(perf, "open mode", new CallerContext("op5", [], Unrestricted: false));
    await SetModeAsync(perf, Enforced);

    await MeasureConcurrentColdAsync(perf);
  }

  private async Task MeasureCachedAsync(Perf perf, string scenario, CallerContext caller)
  {
    // Cold: no entry at all, so every measured call pays the full structure load.
    var cold = new TreeStructureCache(TimeProvider.System, TimeSpan.Zero);
    var coldRights = new RightsService(perf.Db, cold);
    var coldMs = new List<double>();
    for (var round = 0; round < ColdRounds; round++)
      coldMs.Add(await TimeScopeAsync(perf.Db, coldRights, caller));

    // Warm: one unmeasured prime, then a TTL long enough that no measured round reloads it.
    var warm = new TreeStructureCache(TimeProvider.System, TimeSpan.FromMinutes(10));
    var warmRights = new RightsService(perf.Db, warm);
    await TimeScopeAsync(perf.Db, warmRights, caller);
    var warmMs = new List<double>();
    for (var round = 0; round < CacheRounds; round++)
      warmMs.Add(await TimeScopeAsync(perf.Db, warmRights, caller));
    // Admin returns All before touching the cache, so only a scoped caller loads it.
    if (!caller.IsAdmin)
      Assert.Equal(1, warm.Loads);

    // Production TTL: the first call primes, then requests share the entry until five seconds
    // pass. The reported load count is how many measured rounds had to reload.
    var production = new TreeStructureCache(TimeProvider.System);
    var productionRights = new RightsService(perf.Db, production);
    await TimeScopeAsync(perf.Db, productionRights, caller);
    var loadsBefore = production.Loads;
    var productionMs = new List<double>();
    for (var round = 0; round < CacheRounds; round++)
      productionMs.Add(await TimeScopeAsync(perf.Db, productionRights, caller));
    var reloads = production.Loads - loadsBefore;

    _output.WriteLine($"{scenario}\t{Percentile(coldMs, 0.50):F1}\t{Percentile(coldMs, 0.95):F1}"
      + $"\t{Percentile(warmMs, 0.50):F1}\t{Percentile(warmMs, 0.95):F1}"
      + $"\t{Percentile(productionMs, 0.50):F1}\t{Percentile(productionMs, 0.95):F1}"
      + $"\t{reloads}");
  }

  private static async Task<double> TimeScopeAsync(
    VmsMapDbContext db, RightsService rights, CallerContext caller)
  {
    await using var transaction = await db.Database.BeginTransactionAsync(
      IsolationLevel.RepeatableRead);
    await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
    var watch = Stopwatch.StartNew();
    await rights.GetVisibleNodesAsync(caller, default);
    watch.Stop();
    await transaction.CommitAsync();
    return watch.Elapsed.TotalMilliseconds;
  }

  // Eight simultaneous misses on an empty cache: the gate must turn them into one load.
  private async Task MeasureConcurrentColdAsync(Perf perf)
  {
    const int callers = 8;
    var cache = new TreeStructureCache(TimeProvider.System);
    var caller = new CallerContext("op90", [], Unrestricted: false);
    var contexts = Enumerable.Range(0, callers)
      .Select(_ => new VmsMapDbContext(new DbContextOptionsBuilder<VmsMapDbContext>()
        .UseNpgsql(perf.DataSource, options => options.UseNetTopologySuite())
        .Options))
      .ToList();
    try
    {
      var watch = Stopwatch.StartNew();
      var scopes = await Task.WhenAll(contexts.Select(db => RunScopeOnceAsync(db, cache, caller)));
      watch.Stop();

      Assert.Equal(1, cache.Loads);
      Assert.All(scopes, scope => Assert.NotEqual(NodeScopeKind.All, scope.Kind));
      _output.WriteLine($"concurrent cold ({callers})\t{watch.Elapsed.TotalMilliseconds:F1} ms"
        + $"\tloads={cache.Loads}");
    }
    finally
    {
      foreach (var db in contexts)
        await db.DisposeAsync();
    }
  }

  private static async Task<NodeScope> RunScopeOnceAsync(
    VmsMapDbContext db, TreeStructureCache cache, CallerContext caller)
  {
    await using var transaction = await db.Database.BeginTransactionAsync(
      IsolationLevel.RepeatableRead);
    await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
    var scope = await new RightsService(db, cache).GetVisibleNodesAsync(caller, default);
    await transaction.CommitAsync();
    return scope;
  }

  // The comparison: a rights-blind page, VisibleAsync on its nodes, repeated until count+1
  // visible rows are collected. It re-reads the hidden gap on every page.
  private static async Task<LoopResult> MeasureBAsync(
    Perf perf, CallerContext caller, string? cursor)
  {
    await RunBOnceAsync(perf, caller, cursor); // warm-up, not measured
    var runs = new List<(double Ms, int Commands, int Scanned, List<EventDTO> Events)>();
    for (var round = 0; round < Rounds; round++)
      runs.Add(await RunBOnceAsync(perf, caller, cursor));

    var times = runs.Select(r => r.Ms).ToList();
    var median = runs.OrderBy(r => r.Ms).ElementAt(MedianIndex);
    return new LoopResult(Percentile(times, 0.50), Percentile(times, 0.95),
      median.Commands, median.Scanned, median.Events);
  }

  private static async Task<(double Ms, int Commands, int Scanned, List<EventDTO> Events)>
    RunBOnceAsync(Perf perf, CallerContext caller, string? cursor)
  {
    perf.Counter.Reset();
    var watch = Stopwatch.StartNew();
    var collected = new List<EventDTO>();
    var next = cursor;
    var scanned = 0;
    var pages = 0;

    while (collected.Count <= PageSize)
    {
      // The pathological case would need thousands of round trips; stop at a bounded number
      // and report the scan, so a run stays finite while the cost is still visible.
      if (++pages > MaxCandidatePages)
        break;

      var page = await perf.Events.GetEventsPageAsync(
        new SearchEventFilterDTO { count = PageSize, start_id = next },
        NodeScope.All, default);
      scanned += page.Events.Count;
      if (page.Events.Count == 0)
        break;

      var ids = page.Events
        .Select(e => e.object_id)
        .Where(id => !string.IsNullOrEmpty(id))
        .Distinct(StringComparer.Ordinal)
        .ToList();
      var visible = await perf.Rights.VisibleAsync(ids!, caller, default);
      collected.AddRange(page.Events.Where(e =>
        e.object_id is not null && visible.Contains(e.object_id)));
      next = page.Events[^1].id;
    }

    watch.Stop();
    return (watch.Elapsed.TotalMilliseconds, perf.Counter.Count, scanned,
      collected.Take(PageSize).ToList());
  }

  private sealed class CommandCounter : DbCommandInterceptor
  {
    private int _count;

    public int Count => _count;

    public void Reset() => Interlocked.Exchange(ref _count, 0);

    public override InterceptionResult<DbDataReader> ReaderExecuting(
      DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
      Interlocked.Increment(ref _count);
      return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
      DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
      CancellationToken cancellationToken = default)
    {
      Interlocked.Increment(ref _count);
      return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> NonQueryExecuting(
      DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
      Interlocked.Increment(ref _count);
      return base.NonQueryExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
      DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
      CancellationToken cancellationToken = default)
    {
      Interlocked.Increment(ref _count);
      return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
  }
}

#pragma warning restore EF1002, EF1003
