using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace VmsMap.Db
{
  /// <summary>
  /// Keeps <c>track_points</c> bounded: once an hour it deletes the observations older than the
  /// retention window, a batch at a time, so one delete never holds a long transaction on a table
  /// that grows with every detection. The window is the plan's 30 days; it is not configurable
  /// until an installation asks for a different one.
  /// </summary>
  internal sealed class TrackRetentionService : BackgroundService
  {
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    internal const int BatchSize = 10_000;

    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    // The first pass waits for the map's startup work rather than competing with it; history
    // older than a month is in no hurry.
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<TrackRetentionService> _logger;

    public TrackRetentionService(
      IServiceScopeFactory scopes,
      ILogger<TrackRetentionService> logger)
    {
      _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
      _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
      try
      {
        await Task.Delay(StartupDelay, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
          await RunOnceAsync(DateTime.UtcNow, stoppingToken);
          await Task.Delay(Interval, stoppingToken);
        }
      }
      catch (OperationCanceledException)
      {
        // Shutting down.
      }
      catch (Exception ex)
      {
        _logger.LogError(ex, "Track retention stopped");
      }
    }

    internal async Task RunOnceAsync(DateTime now, CancellationToken ct)
    {
      var started = Stopwatch.GetTimestamp();
      try
      {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VmsMapDbContext>();
        var deleted = await DeleteExpiredAsync(db, now - Retention, BatchSize, ct);

        _logger.LogInformation(
          "Track retention deleted {Count} points older than {Cutoff:o} in {Elapsed:0.0} s",
          deleted, now - Retention, Stopwatch.GetElapsedTime(started).TotalSeconds);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        // A database that is down or locked is not a reason to stop keeping history: the next
        // hour tries again, and until then the table is only larger than it should be.
        _logger.LogWarning(ex, "Track retention pass failed; the next hour tries again");
      }
    }

    /// <summary>
    /// Deletes every point older than <paramref name="cutoff"/> and answers how many it deleted.
    /// The rows are read by id first, a batch at a time: a single unbounded DELETE on a table that
    /// may hold millions of points is exactly the long transaction this avoids. EF cannot express
    /// "delete the first N matching rows", so the pair of queries is the batching.
    /// </summary>
    internal static async Task<int> DeleteExpiredAsync(
      VmsMapDbContext db, DateTime cutoff, int batchSize, CancellationToken ct)
    {
      var deleted = 0;
      while (true)
      {
        var ids = await db.Tracks
          .Where(t => t.timestamp < cutoff)
          .OrderBy(t => t.timestamp)
          .Select(t => t.id)
          .Take(batchSize)
          .ToListAsync(ct);

        if (ids.Count == 0)
          return deleted;

        var removed = await db.Tracks
          .Where(t => ids.Contains(t.id))
          .ExecuteDeleteAsync(ct);

        // Another replica may have taken the same batch; without this the loop would spin on
        // rows that are already gone.
        if (removed == 0)
          return deleted;
        deleted += removed;
      }
    }
  }
}
