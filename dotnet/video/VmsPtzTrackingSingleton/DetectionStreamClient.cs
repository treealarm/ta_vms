using System.Collections.Concurrent;
using System.Threading.Channels;
using Grpc.Core;
using Vms.Analytics;

namespace VmsPtzTrackingSingleton;

/// <summary>
/// The live detection firehose, merged from the VmsAnalytics instance of every node.
/// </summary>
/// <remarks>
/// <para>
/// One <c>StreamCameraDetections</c> call per registered analytics instance (empty camera id) is
/// demultiplexed to whichever sessions are running. A stream rather than the message bus, and this
/// is a correctness point rather than a performance one: the live feed is deliberately lossy end
/// to end (see LiveDetectionBroadcaster's drop-oldest channel), whereas a queue would hold
/// sightings for a consumer that fell behind and later drive the camera towards where the object
/// used to be.
/// </para>
/// <para>
/// Each node has its own pump that reconnects independently; the merged channel is drained and
/// <c>dispatch</c> is called sequentially from one loop, preserving the single-caller contract of
/// TrackingSessionManager and DetectionTrackRecorder.
/// </para>
/// </remarks>
public sealed class DetectionStreamClient(
  IAnalyticsInstances instances,
  ILogger<DetectionStreamClient> logger) : IDetectionStream
{
  private static readonly TimeSpan StreamEndedDelay = TimeSpan.FromSeconds(5);

  internal TimeSpan SupervisorInterval { get; set; } = TimeSpan.FromSeconds(5);
  internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);

  public async Task ConsumeAsync(Action<string, DetectionSample> dispatch, CancellationToken ct)
  {
    var channel = Channel.CreateUnbounded<AnalyticsActivityEntry>(new UnboundedChannelOptions
    {
      SingleReader = true,
      SingleWriter = false,
    });
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var pumps = new Dictionary<string, CancellationTokenSource>(StringComparer.OrdinalIgnoreCase);

    var supervisor = Task.Run(async () =>
    {
      try
      {
        while (!cts.IsCancellationRequested)
        {
          try
          {
            await instances.RefreshAsync(cts.Token);
            var ids = instances.Ids;
            foreach (var removed in pumps.Keys
                       .Where(id => !ids.Contains(id, StringComparer.OrdinalIgnoreCase))
                       .ToList())
            {
              pumps[removed].Cancel();
              pumps.Remove(removed);
            }

            foreach (var id in ids)
            {
              if (pumps.ContainsKey(id))
                continue;
              var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
              pumps[id] = pumpCts;
              _ = Task.Run(() => PumpAsync(id, channel.Writer, pumpCts.Token));
            }
          }
          catch (OperationCanceledException) when (cts.IsCancellationRequested)
          {
            break;
          }
          catch (Exception ex)
          {
            logger.LogWarning(ex, "Could not refresh the analytics instance list; keeping the current pumps");
          }

          try
          {
            await Task.Delay(SupervisorInterval, cts.Token);
          }
          catch (OperationCanceledException)
          {
            break;
          }
        }
      }
      finally
      {
        foreach (var pump in pumps.Values)
          pump.Cancel();
        channel.Writer.TryComplete();
      }
    });

    try
    {
      logger.LogInformation("Live detection stream open");
      await foreach (var entry in channel.Reader.ReadAllAsync(ct))
      {
        var sample = ToSample(entry);
        if (sample is not null)
          dispatch(entry.CameraId, sample);
      }
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
    }
    finally
    {
      cts.Cancel();
      try
      {
        await supervisor;
      }
      catch (OperationCanceledException)
      {
      }
    }
    logger.LogInformation("Live detection stream closed");
  }

  private async Task PumpAsync(string analyticsId, ChannelWriter<AnalyticsActivityEntry> writer, CancellationToken ct)
  {
    while (!ct.IsCancellationRequested)
    {
      try
      {
        using var call = instances.ClientFor(analyticsId).StreamCameraDetections(
          new StreamCameraDetectionsRequest { CameraId = string.Empty },
          new CallOptions(cancellationToken: ct));
        await foreach (var entry in call.ResponseStream.ReadAllAsync(ct))
          await writer.WriteAsync(entry, ct);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex,
          "Live detection stream from '{AnalyticsId}' dropped, retrying in {Seconds}s",
          analyticsId, RetryDelay.TotalSeconds);
      }

      try
      {
        await Task.Delay(RetryDelay, ct);
      }
      catch (OperationCanceledException)
      {
        break;
      }
    }
  }

  private static DetectionSample? ToSample(AnalyticsActivityEntry entry)
  {
    // A detection with no geometry says nothing about where to point.
    if (entry.Bbox is null)
      return null;

    return new DetectionSample(
      entry.Source,
      entry.TrackId,
      entry.Kind,
      entry.Bbox.X,
      entry.Bbox.Y,
      entry.Bbox.Width,
      entry.Bbox.Height,
      entry.HasObjectId ? entry.ObjectId : null,
      entry.DetectedAt?.ToDateTime() ?? DateTime.UtcNow);
  }
}
