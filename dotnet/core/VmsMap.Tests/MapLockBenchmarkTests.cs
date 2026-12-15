using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using VmsMap.Adapter;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Tests;

// The baseline before any lock is narrowed, and the cost of the locking mechanism itself. This is
// not a test of correctness and it decides nothing about which lock is needed: it measures the
// schema that the race tests have already proved. Off by default (`VMS_MAP_BENCH=1` turns it on),
// because it writes a few hundred rows and takes seconds; the numbers belong to one machine and
// one synthetic writer mix.
[Collection("postgis")]
public class MapLockBenchmarkTests
{
  private const string BenchFlag = "VMS_MAP_BENCH";
  private const int ObjectCount = 200;
  private const int Writers = 4;
  private const string InfoState = "INFO";
  private const string ParentName = "bench parent";
  private const string LeafPrefix = "bench leaf ";
  private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

  private sealed class CountingInterceptor : DbCommandInterceptor
  {
    private long _commands;

    public long Commands => Interlocked.Read(ref _commands);

    private void Count() => Interlocked.Increment(ref _commands);

    public override ValueTask<DbDataReader> ReaderExecutedAsync(
      System.Data.Common.DbCommand command, CommandExecutedEventData eventData,
      System.Data.Common.DbDataReader result, CancellationToken cancellationToken = default)
    {
      Count();
      return ValueTask.FromResult(result);
    }

    public override ValueTask<int> NonQueryExecutedAsync(
      System.Data.Common.DbCommand command, CommandExecutedEventData eventData, int result,
      CancellationToken cancellationToken = default)
    {
      Count();
      return ValueTask.FromResult(result);
    }

    public override ValueTask<object?> ScalarExecutedAsync(
      System.Data.Common.DbCommand command, CommandExecutedEventData eventData, object? result,
      CancellationToken cancellationToken = default)
    {
      Count();
      return ValueTask.FromResult(result);
    }
  }

  private static double Percentile(List<double> values, double percentile)
  {
    var ordered = values.OrderBy(v => v).ToList();
    var index = (int)Math.Ceiling(percentile * ordered.Count) - 1;
    return ordered[Math.Clamp(index, 0, ordered.Count - 1)];
  }

  private static string Stats(string name, double totalMs, List<double> each) =>
    $"{name}: total={totalMs:0.0} ms, throughput={each.Count / (totalMs / 1000):0.0} ops/s, " +
    $"mean={each.Average():0.00} ms, p95={Percentile(each, 0.95):0.00} ms, " +
    $"p99={Percentile(each, 0.99):0.00} ms, n={each.Count}";

  private static async Task<long> AdvisoryWaitersAsync(NpgsqlConnection connection, string key)
  {
    await using var command = connection.CreateCommand();
    command.CommandText = """
      SELECT count(*)::bigint
      FROM pg_locks
      WHERE locktype = 'advisory'
        AND objsubid = 1
        AND granted = false
        AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
        AND classid::bigint = ((hashtext(@name)::bigint >> 32) & 4294967295)
        AND objid::bigint = (hashtext(@name)::bigint & 4294967295)
      """;
    command.Parameters.AddWithValue("name", key);
    return (long)(await command.ExecuteScalarAsync())!;
  }

  [Fact]
  public async Task BaselineBeforeNarrowing()
  {
    if (Environment.GetEnvironmentVariable(BenchFlag) != "1"
        || string.IsNullOrWhiteSpace(MapPostgres.Dsn))
      return;

    var counter = new CountingInterceptor();
    await using var first = await MapPostgres.OpenAsync(counter, fresh: true);
    if (first is null)
      return;

    var db = first.Db;
    var map = new MapDb(db);
    var parent = new BaseMarkerDTO { id = Guid.NewGuid().ToString(), name = ParentName };
    var leaves = Enumerable.Range(0, ObjectCount)
      .Select(i => Guid.NewGuid().ToString())
      .ToList();
    await map.UpdateHierarchyAsync(
      [parent, .. leaves.Select((id, i) => new BaseMarkerDTO { id = id, parent_id = parent.id, name = LeafPrefix + i })]);

    // ── Acquisition cost: one round trip per key, no extra SQL inside MapLocks ────────────────
    await using (var tx = await db.Database.BeginTransactionAsync())
    {
      var before = counter.Commands;
      var watch = Stopwatch.StartNew();
      await MapLocks.AcquireAllAsync(db);
      watch.Stop();
      var commands = counter.Commands - before;
      Console.WriteLine(
        $"acquisition (camera-state + alarm): {commands} SQL command(s), {watch.Elapsed.TotalMilliseconds:0.00} ms");
      await tx.RollbackAsync();
    }

    // ── Sequential state writes on independent objects: the global key serialises them ───────
    var writer = new ObjectStateWriter(
      db, new StateService(db),
      new StatesUpdateService(new StateService(db), map, db));
    var sequential = new List<double>(ObjectCount);
    var sequentialWatch = Stopwatch.StartNew();
    foreach (var leaf in leaves)
    {
      var one = Stopwatch.StartNew();
      await writer.ChangeAsync(
        leaf, add: [CameraStateWriter.Alarm], remove: [], CancellationToken.None)
        .WaitAsync(Timeout);
      one.Stop();
      sequential.Add(one.Elapsed.TotalMilliseconds);
    }
    sequentialWatch.Stop();
    Console.WriteLine(Stats("sequential ChangeAsync (independent objects)", sequentialWatch.Elapsed.TotalMilliseconds, sequential));

    // ── Concurrent writes from four replicas, one connection each ───────────────────────────
    var replicas = new List<MapPostgres.Connection>(Writers);
    for (var i = 0; i < Writers; i++)
      replicas.Add((await MapPostgres.OpenAsync(counter))!);

    // Sample the queue on the global key while the four writers run: one number for "an operation
    // was waiting", another for the longest queue. This is presence, not the wait of one operation.
    var observer = new NpgsqlConnection(MapPostgres.Dsn);
    await observer.OpenAsync();
    var sampling = 1;
    var samples = 0;
    var queued = 0;
    var longestQueue = 0L;
    var sampler = Task.Run(async () =>
    {
      while (Volatile.Read(ref sampling) == 1)
      {
        var waiters = await AdvisoryWaitersAsync(observer, MapLocks.CameraState);
        samples++;
        if (waiters > 0)
        {
          queued++;
          longestQueue = Math.Max(longestQueue, waiters);
        }
        await Task.Delay(10);
      }
    });

    var concurrent = new List<double>(ObjectCount);
    var concurrentWatch = Stopwatch.StartNew();
    var tasks = new List<Task>();
    for (var w = 0; w < Writers; w++)
    {
      var connection = replicas[w].Db;
      var partition = leaves.Where((_, i) => i % Writers == w).ToList();
      var localMap = new MapDb(connection);
      var localWriter = new ObjectStateWriter(
        connection, new StateService(connection),
        new StatesUpdateService(new StateService(connection), localMap, connection));
      tasks.Add(Task.Run(async () =>
      {
        foreach (var leaf in partition)
        {
          var one = Stopwatch.StartNew();
          await localWriter.ChangeAsync(
            leaf, add: [InfoState], remove: [], CancellationToken.None).WaitAsync(Timeout);
          one.Stop();
          lock (concurrent)
            concurrent.Add(one.Elapsed.TotalMilliseconds);
        }
      }));
    }
    await Task.WhenAll(tasks);
    concurrentWatch.Stop();
    Volatile.Write(ref sampling, 0);
    await sampler;
    await observer.DisposeAsync();
    foreach (var replica in replicas)
      await replica.DisposeAsync();
    Console.WriteLine(Stats("concurrent ChangeAsync (4 writers)", concurrentWatch.Elapsed.TotalMilliseconds, concurrent));
    Console.WriteLine(
      $"camera-state queue while 4 writers ran: {queued}/{samples} samples had a waiter " +
      $"({100.0 * queued / Math.Max(samples, 1):0.0}%), longest queue {longestQueue}");

    // ── A batch with many objects: what one UpdateStates call costs in SQL ──────────────────
    // The concurrent replicas have changed rows this context tracked during the sequential run;
    // a service instance in the process gets a fresh scope, so the benchmark does the same.
    db.ChangeTracker.Clear();
    var batchStates = new StatesUpdateService(new StateService(db), map, db);
    var batch = leaves.Select(id => new ObjectStateDTO
    {
      id = id,
      states = [CameraStateWriter.Norm],
      timestamp = DateTime.UtcNow,
    }).ToList();
    var beforeBatch = counter.Commands;
    var batchWatch = Stopwatch.StartNew();
    await batchStates.UpdateStates(batch).WaitAsync(Timeout);
    batchWatch.Stop();
    Console.WriteLine(
      $"UpdateStates batch of {batch.Count}: {counter.Commands - beforeBatch} SQL command(s), " +
      $"{batchWatch.Elapsed.TotalMilliseconds:0.0} ms");
  }
}
