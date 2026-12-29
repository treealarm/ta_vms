using System.Threading.Channels;
using Grpc.Core;
using Vms.Analytics;

namespace web_srv;

/// <summary>
/// Fans out a per-instance server stream into one merged stream for a browser SSE connection.
/// </summary>
/// <remarks>
/// VmsAnalytics runs per node, so a single StreamCameraDetections/StreamCameraEvents call no
/// longer covers every camera: the gateway opens one stream per registered analytics instance and
/// merges them. Each instance has its own pump and reconnects on its own, so one node going down
/// or restarting does not interrupt the others. The directory is re-read periodically; a newly
/// registered instance is added without reopening the browser's SSE connection, and one removed
/// from a successful response is stopped. A failed directory read keeps the previous set — an
/// unavailable VmsCfg must not tear down working streams.
/// </remarks>
public sealed class AnalyticsLiveFanout(
  IAnalyticsDirectory directory,
  ILogger<AnalyticsLiveFanout> logger)
{
  public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(30);
  public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);

  /// <summary>Why archive analytics is unavailable in this profile, or null when it is available.</summary>
  public string? UnavailableReason => directory.UnavailableReason;

  public AnalyticsLiveSession<T> Open<T>(
    Func<VmsAnalyticsService.VmsAnalyticsServiceClient, CallOptions, AsyncServerStreamingCall<T>> open,
    CancellationToken ct) =>
    new(directory, logger, open, ct, RefreshInterval, RetryDelay);
}

/// <summary>One open fan-out over all analytics instances; disposing it closes every pump.</summary>
public sealed class AnalyticsLiveSession<T> : IAsyncDisposable
{
  private readonly Channel<T> _channel = Channel.CreateUnbounded<T>(new UnboundedChannelOptions
  {
    SingleReader = true,
    SingleWriter = false,
  });
  private readonly CancellationTokenSource _cts;
  private readonly Task _supervisor;

  internal AnalyticsLiveSession(
    IAnalyticsDirectory directory,
    ILogger logger,
    Func<VmsAnalyticsService.VmsAnalyticsServiceClient, CallOptions, AsyncServerStreamingCall<T>> open,
    CancellationToken ct,
    TimeSpan refreshInterval,
    TimeSpan retryDelay)
  {
    _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    _supervisor = Task.Run(() => SuperviseAsync(directory, logger, open, refreshInterval, retryDelay, _cts.Token));
  }

  public ChannelReader<T> Reader => _channel.Reader;

  private async Task SuperviseAsync(
    IAnalyticsDirectory directory,
    ILogger logger,
    Func<VmsAnalyticsService.VmsAnalyticsServiceClient, CallOptions, AsyncServerStreamingCall<T>> open,
    TimeSpan refreshInterval,
    TimeSpan retryDelay,
    CancellationToken ct)
  {
    var active = new Dictionary<string, CancellationTokenSource>(StringComparer.OrdinalIgnoreCase);
    try
    {
      while (!ct.IsCancellationRequested)
      {
        try
        {
          var ids = directory.AllAnalyticsIds;
          foreach (var removed in active.Keys
                     .Where(id => !ids.Contains(id, StringComparer.OrdinalIgnoreCase))
                     .ToList())
          {
            active[removed].Cancel();
            active.Remove(removed);
          }

          foreach (var id in ids)
          {
            if (active.ContainsKey(id))
              continue;
            var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            active[id] = pumpCts;
            _ = Task.Run(() => PumpAsync(directory, logger, open, id, retryDelay, pumpCts.Token));
          }
        }
        catch (ServiceNotReadyException)
        {
          // VmsCfg has not answered yet (or is down): keep whatever is running and retry.
        }
        catch (Exception ex)
        {
          logger.LogWarning(ex, "Reading the analytics directory for live streams failed; keeping the current set");
        }

        try
        {
          await Task.Delay(refreshInterval, ct);
        }
        catch (OperationCanceledException)
        {
          break;
        }
      }
    }
    finally
    {
      foreach (var pump in active.Values)
        pump.Cancel();
      _channel.Writer.TryComplete();
    }
  }

  private async Task PumpAsync(
    IAnalyticsDirectory directory,
    ILogger logger,
    Func<VmsAnalyticsService.VmsAnalyticsServiceClient, CallOptions, AsyncServerStreamingCall<T>> open,
    string analyticsId,
    TimeSpan retryDelay,
    CancellationToken ct)
  {
    while (!ct.IsCancellationRequested)
    {
      try
      {
        using var call = open(directory.ClientFor(analyticsId), new CallOptions(cancellationToken: ct));
        await foreach (var item in call.ResponseStream.ReadAllAsync(ct))
          await _channel.Writer.WriteAsync(item, ct);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex,
          "Analytics live stream from '{AnalyticsId}' dropped; reconnecting in {Seconds}s",
          analyticsId, retryDelay.TotalSeconds);
      }

      try
      {
        await Task.Delay(retryDelay, ct);
      }
      catch (OperationCanceledException)
      {
        break;
      }
    }
  }

  public async ValueTask DisposeAsync()
  {
    _cts.Cancel();
    try
    {
      await _supervisor;
    }
    catch (OperationCanceledException)
    {
    }
    _cts.Dispose();
  }
}
