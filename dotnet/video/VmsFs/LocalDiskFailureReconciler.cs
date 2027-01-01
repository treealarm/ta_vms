using Npgsql;

namespace VmsFs;

/// <summary>
/// After the volume recovers, verifies that the FS archive index and outbound journal tables are
/// readable again and only then clears the local disk failure signal and its out-of-volume marker.
/// No clips are deleted for the queue; cleanup remains the rules-49 and StorageSpaceCleaner path.
/// </summary>
public sealed class LocalDiskFailureReconciler(
  NpgsqlDataSource dataSource,
  LocalDiskFailureSignal signal,
  ILogger<LocalDiskFailureReconciler> logger) : BackgroundService
{
  private static readonly TimeSpan Retry = TimeSpan.FromSeconds(5);

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await Task.Delay(Retry, stoppingToken);
      }
      catch (OperationCanceledException)
      {
        break;
      }
      if (!signal.IsActive)
        continue;
      try
      {
        await using var conn = await dataSource.OpenConnectionAsync(stoppingToken);
        await using var cmd = new NpgsqlCommand("""
          SELECT (SELECT count(*) FROM clips),
                 (SELECT count(*) FROM outbound_stream),
                 (SELECT COALESCE(sum(used_bytes), 0) FROM outbound_storage_budget);
          """, conn);
        await using var reader = await cmd.ExecuteReaderAsync(stoppingToken);
        if (await reader.ReadAsync(stoppingToken))
        {
          signal.MarkReconciled();
          logger.LogInformation(
            "FS/journal reconciliation after local disk recovery succeeded: {Clips} clips, {Streams} outbound streams, {Used} queue bytes",
            reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
        }
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Local disk failure reconciler could not read FS/journal state yet");
      }
    }
  }
}
