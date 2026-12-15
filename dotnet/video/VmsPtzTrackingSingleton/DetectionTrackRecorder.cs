using System.Threading.Channels;

namespace VmsPtzTrackingSingleton;

/// <summary>
/// Turns the live detection stream into the map's track history: one point per detector track,
/// sampled, projected onto the ground by the camera's own spatial model, and written in batches.
/// </summary>
/// <remarks>
/// <para>
/// The detection stream is the whole input — this service already consumes it for PTZ and the
/// broadcaster fans out to every subscriber, so the recorder keeps its own <see cref="IDetectionStream"/>
/// loop for the whole lifetime of the service instead of borrowing the PTZ pump's.
/// </para>
/// <para>
/// Nothing here decides identity: the detector's own track id is the track, within one camera and
/// one source. A track id reused after a detector restart is the accepted limitation of this
/// version and is recorded in the plan, not hidden here.
/// </para>
/// <para>
/// The queue is bounded and drops the oldest entry under pressure. That is a deliberate loss: the
/// live stream is lossy already, the sampler keeps a few points per second at most, and counting
/// the drops is what makes the loss visible. The counter comes from the channel's itemDropped
/// callback because <c>TryWrite</c> returns true when it has merely evicted an older entry.
/// </para>
/// </remarks>
public sealed class DetectionTrackRecorder : BackgroundService
{
  private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(1);
  private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(10);
  private static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(10);
  private const int QueueCapacity = 4096;

  private readonly IDetectionStream _stream;
  private readonly ITrackSettingsSource _settings;
  private readonly ISpatialModelSource _spatial;
  private readonly ITrackPointSink _sink;
  private readonly ILogger<DetectionTrackRecorder> _logger;

  private readonly Channel<Queued> _queue;
  private readonly TrackSamplingPolicy _sampling = new(
    interval: TimeSpan.FromSeconds(2),
    distanceM: 1,
    heartbeat: TimeSpan.FromSeconds(30),
    keepFor: TimeSpan.FromMinutes(5));
  private readonly List<RecordedTrackPoint> _pending = new();
  private readonly object _pendingLock = new();
  private readonly CancellationTokenSource _drainCts = new();
  private long _dropped;

  public DetectionTrackRecorder(
    IDetectionStream stream,
    ITrackSettingsSource settings,
    ISpatialModelSource spatial,
    ITrackPointSink sink,
    ILogger<DetectionTrackRecorder> logger)
  {
    _stream = stream;
    _settings = settings;
    _spatial = spatial;
    _sink = sink;
    _logger = logger;

    _queue = Channel.CreateBounded<Queued>(
      new BoundedChannelOptions(QueueCapacity)
      {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = false,
      },
      _ => Interlocked.Increment(ref _dropped));
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    // The processor and the flusher run alongside the stream, not after it: the queue exists to
    // keep the stream loop free, and points are written every second while detections arrive.
    var flushLoop = FlushLoopAsync(stoppingToken);
    var process = ProcessAsync(_drainCts.Token);

    try
    {
      await _stream.ConsumeAsync(Dispatch, stoppingToken);
    }
    catch (OperationCanceledException)
    {
      // The stream stopped because the service is stopping; the queue is drained below.
    }
    catch (Exception ex)
    {
      // DetectionStreamClient reconnects on its own; anything reaching here is fatal enough to
      // log, and the points already accepted are still worth writing.
      _logger.LogWarning(ex, "Live detection stream ended");
    }
    finally
    {
      // The stream is the only writer: once it has returned, nothing more can arrive.
      _queue.Writer.TryComplete();
    }

    // The loop ends on its own once the channel is completed and drained; the grace is only for
    // a worker stuck in a bad call, and what it did not reach is stated in the log.
    if (await Task.WhenAny(process, Task.Delay(DrainGrace)) != process)
    {
      _drainCts.Cancel();
      _logger.LogWarning(
        "Track recorder stopped with {Count} detections still queued", _queue.Reader.Count);
    }
    try { await process; } catch (OperationCanceledException) { }

    try { await flushLoop; } catch (OperationCanceledException) { }

    // What the sampler accepted is worth one last write even when the queue had to be abandoned.
    await FlushAsync();

    var dropped = Interlocked.Read(ref _dropped);
    if (dropped > 0)
      _logger.LogWarning(
        "Track recorder dropped {Count} detections because its queue was full", dropped);
  }

  private void Dispatch(string cameraId, DetectionSample sample)
  {
    _queue.Writer.TryWrite(new Queued(cameraId, sample));
  }

  private async Task ProcessAsync(CancellationToken ct)
  {
    while (await _queue.Reader.WaitToReadAsync(ct))
    {
      while (_queue.Reader.TryRead(out var queued))
        await ProcessOneAsync(queued, ct);
    }
  }

  private async Task ProcessOneAsync(Queued queued, CancellationToken ct)
  {
    var sample = queued.Sample;

    // No id, no track: everything without one would merge into a single line. A class whose box
    // does not touch the ground (a face, a plate) has no place to be written to.
    if (sample.TrackId <= 0 || TrackKinds.Word(sample.Kind) is null)
      return;

    if (!await _settings.StoreTracksAsync(queued.CameraId, ct))
      return;

    var model = (await _spatial.LookupAsync(queued.CameraId, fresh: false, ct)).Value;
    if (GroundPoint.Project(model, sample) is not { } at)
      return;

    if (!_sampling.ShouldWrite(
          queued.CameraId, sample.Source, sample.TrackId, at.Lat, at.Lon, sample.DetectedAt))
      return;

    lock (_pendingLock)
    {
      _pending.Add(new RecordedTrackPoint(
        queued.CameraId, sample.Source, sample.TrackId, sample.Kind,
        at.Lat, at.Lon, sample.DetectedAt));
    }
  }

  private async Task FlushLoopAsync(CancellationToken ct)
  {
    using var timer = new PeriodicTimer(FlushInterval);
    while (await timer.WaitForNextTickAsync(ct))
      await FlushAsync();
  }

  private async Task FlushAsync()
  {
    RecordedTrackPoint[] batch;
    lock (_pendingLock)
    {
      if (_pending.Count == 0)
        return;

      batch = _pending.ToArray();
      _pending.Clear();
    }

    // Once the batch has left the buffer, the service's own cancellation must not abort its
    // write: a stop during the call would lose exactly the points the drain exists to save. The
    // write has its own deadline instead, and shutdown waits for it within the drain grace.
    using var timeout = new CancellationTokenSource(FlushTimeout);
    try
    {
      await _sink.WriteAsync(batch, timeout.Token);
    }
    catch (OperationCanceledException)
    {
      _logger.LogWarning("Writing {Count} track points timed out", batch.Length);
    }
    catch (Exception ex)
    {
      // The batch is lost, and with it the points the sampler has already counted: the next point
      // waits for the object to move again. Accepted for this version; see the plan's risks.
      _logger.LogWarning(ex, "Could not write {Count} track points", batch.Length);
    }
  }

  private sealed record Queued(string CameraId, DetectionSample Sample);
}
