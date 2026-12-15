using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using NpgsqlTypes;
using VmsMap.Db;

namespace VmsMap.Tests;

/// <summary>
/// Two connections to the scratch database, as two replicas of VmsMap, plus the machinery to make
/// an interleaving deterministic: a named stop point where one operation waits until the test lets
/// it go, and a direct look at <c>pg_locks</c> for advisory keys.
/// <para>
/// A stop point is registered before the operations start and fires once, after the matching SQL
/// command has run and before its result is read. A point that is never reached or never released
/// fails the test with a timeout instead of hanging it. Waiting for a row, an FK or any other
/// resource is never taken as proof in these tests: the observer queries the exact advisory key
/// (the one-argument <c>pg_advisory_xact_lock(bigint)</c> form, <c>objsubid = 1</c>) in this
/// database.
/// </para>
/// </summary>
internal sealed class MapRace : IAsyncDisposable
{
  private const int PollIntervalMs = 25;

  private readonly object _sync = new();
  private readonly List<StopPoint> _points = [];
  private readonly TimeSpan _timeout;
  private readonly NpgsqlConnection _observer;
  private readonly MapPostgres.Connection _first;
  private readonly MapPostgres.Connection _second;

  private MapRace(
    MapPostgres.Connection first, MapPostgres.Connection second,
    NpgsqlConnection observer, TimeSpan timeout)
  {
    _first = first;
    _second = second;
    _observer = observer;
    _timeout = timeout;
  }

  /// <summary>The first replica: the operation under test usually runs here.</summary>
  public VmsMapDbContext First => _first.Db;

  /// <summary>The second replica, for the operation that has to wait.</summary>
  public VmsMapDbContext Second => _second.Db;

  /// <summary>
  /// Opens both replicas. <paramref name="fresh"/> empties the shared scratch database through the
  /// first connection; the observer joins the same database through a connection of its own, so it
  /// sees locks that no transaction of the test has open.
  /// </summary>
  public static async Task<MapRace?> OpenAsync(
    bool fresh = false, TimeSpan? timeout = null)
  {
    if (string.IsNullOrWhiteSpace(MapPostgres.Dsn))
      return null;

    var observer = new NpgsqlConnection(MapPostgres.Dsn);
    await observer.OpenAsync();

    // One interceptor for both connections: a stop point is named once and whichever replica
    // reaches the command first is the one that satisfies it.
    var interceptor = new MapRaceInterceptor();
    var race = new MapRace(
      (await MapPostgres.OpenAsync(interceptor, fresh))!,
      (await MapPostgres.OpenAsync(interceptor))!,
      observer,
      timeout ?? TimeSpan.FromSeconds(15));
    interceptor.Attach(race);
    return race;
  }

  /// <summary>Pauses after a matching command has run, before its result is consumed.</summary>
  public void StopAfter(string name, Func<string, bool> matches)
  {
    lock (_sync)
    {
      _points.Add(new StopPoint(name, matches));
    }
  }

  /// <summary>Waits until the named point has been reached, or fails the test.</summary>
  public async Task ReachedAsync(string name)
  {
    var point = Find(name);
    try
    {
      await point.Reached.Task.WaitAsync(_timeout);
    }
    catch (TimeoutException)
    {
      throw new TimeoutException(
        $"The race stop '{name}' was not reached within {_timeout.TotalSeconds:0.#} s");
    }
  }

  /// <summary>Lets the operation at the named point continue.</summary>
  public void Release(string name) => Find(name).Released.TrySetResult();

  /// <summary>
  /// The backend pid of one replica's connection. EF keeps the connection open afterwards, so the
  /// pid stays the one every later command of that context runs on; the tests pass it to
  /// <see cref="AdvisoryLocksAsync"/> and <see cref="WaitForAdvisoryWaiterAsync"/> to name the
  /// backend they mean instead of any other backend queued on the same key.
  /// </summary>
  public async Task<int> BackendPidAsync(VmsMapDbContext db, CancellationToken ct = default)
  {
    await db.Database.OpenConnectionAsync(ct);
    return ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
  }

  /// <summary>
  /// The number of advisory locks currently held (<paramref name="granted"/> true) or awaited
  /// (false) on the key that <see cref="MapLocks.CameraState"/> and friends are named like.
  /// <paramref name="pid"/> narrows the count to one backend.
  /// </summary>
  public async Task<long> AdvisoryLocksAsync(string key, bool granted, int? pid = null)
  {
    await using var command = _observer.CreateCommand();
    command.CommandText = """
      SELECT count(*)::bigint
      FROM pg_locks
      WHERE locktype = 'advisory'
        AND objsubid = 1
        AND granted = @granted
        AND (@pid::int IS NULL OR pid = @pid)
        AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
        AND classid::bigint = ((hashtext(@name)::bigint >> 32) & 4294967295)
        AND objid::bigint = (hashtext(@name)::bigint & 4294967295)
      """;
    command.Parameters.AddWithValue("granted", granted);
    command.Parameters.AddWithValue("pid", NpgsqlDbType.Integer, (object?)pid ?? DBNull.Value);
    command.Parameters.AddWithValue("name", key);
    return (long)(await command.ExecuteScalarAsync())!;
  }

  /// <summary>
  /// Waits until a backend is queued on the exact advisory key — the one named by
  /// <paramref name="pid"/>, or any backend when it is null. A wait on a row, an FK or any other
  /// resource does not count and is not reported here.
  /// </summary>
  public async Task<bool> WaitForAdvisoryWaiterAsync(
    string key, TimeSpan? timeout = null, int? pid = null)
  {
    var deadline = DateTime.UtcNow + (timeout ?? _timeout);
    while (DateTime.UtcNow < deadline)
    {
      if (await AdvisoryLocksAsync(key, granted: false, pid) > 0)
        return true;
      await Task.Delay(PollIntervalMs);
    }
    return false;
  }

  /// <summary>Waits until the key has at least one holder, for the assertions that follow a release.</summary>
  public async Task<bool> WaitForAdvisoryHolderAsync(string key, TimeSpan? timeout = null)
  {
    var deadline = DateTime.UtcNow + (timeout ?? _timeout);
    while (DateTime.UtcNow < deadline)
    {
      if (await AdvisoryLocksAsync(key, granted: true) > 0)
        return true;
      await Task.Delay(PollIntervalMs);
    }
    return false;
  }

  public async ValueTask DisposeAsync()
  {
    await _observer.DisposeAsync();
    await _first.DisposeAsync();
    await _second.DisposeAsync();
  }

  internal async Task PauseAsync(string commandText)
  {
    StopPoint? point = null;
    lock (_sync)
    {
      foreach (var candidate in _points)
      {
        if (!candidate.Pending || !candidate.Matches(commandText))
          continue;
        candidate.Pending = false;
        point = candidate;
        break;
      }
    }

    if (point is null)
      return;

    point.Reached.TrySetResult();
    try
    {
      await point.Released.Task.WaitAsync(_timeout);
    }
    catch (TimeoutException)
    {
      throw new TimeoutException(
        $"The race stop '{point.Name}' was not released within {_timeout.TotalSeconds:0.#} s");
    }
  }

  private StopPoint Find(string name)
  {
    lock (_sync)
    {
      foreach (var point in _points)
      {
        if (string.Equals(point.Name, name, StringComparison.Ordinal))
          return point;
      }
    }

    throw new ArgumentException($"No race stop named '{name}'", nameof(name));
  }

  private sealed class StopPoint(string name, Func<string, bool> matches)
  {
    public string Name { get; } = name;
    public Func<string, bool> Matches { get; } = matches;
    public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Pending { get; set; } = true;
  }
}

/// <summary>
/// The interceptor side of <see cref="MapRace"/>: every command that a registered stop matches
/// pauses after it has run. It lives in the tests only — the production path knows nothing about
/// stop points.
/// </summary>
internal sealed class MapRaceInterceptor : DbCommandInterceptor
{
  private MapRace? _race;

  public void Attach(MapRace race) => _race = race;


  public override async ValueTask<DbDataReader> ReaderExecutedAsync(
    DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
    CancellationToken cancellationToken = default)
  {
    if (_race is { } race)
      await race.PauseAsync(command.CommandText);
    return result;
  }

  public override async ValueTask<int> NonQueryExecutedAsync(
    DbCommand command, CommandExecutedEventData eventData, int result,
    CancellationToken cancellationToken = default)
  {
    if (_race is { } race)
      await race.PauseAsync(command.CommandText);
    return result;
  }

  public override async ValueTask<object?> ScalarExecutedAsync(
    DbCommand command, CommandExecutedEventData eventData, object? result,
    CancellationToken cancellationToken = default)
  {
    if (_race is { } race)
      await race.PauseAsync(command.CommandText);
    return result;
  }
}
