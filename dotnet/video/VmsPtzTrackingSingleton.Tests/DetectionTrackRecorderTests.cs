using Microsoft.Extensions.Logging.Abstractions;
using Vms.Analytics;
using Vms.Map;
using VmsPtzTrackingSingleton.Geo;

namespace VmsPtzTrackingSingleton.Tests;

// The recorder's whole path, from a detection to a written point, with the stream, the config
// and the sink replaced by fakes. These are the rules the recorder itself owns: what it refuses,
// and what survives a shutdown. One collection on purpose: the test runs the service's real
// shutdown path, and a second recorder beside it would make the timing unreadable.
[CollectionDefinition("track-recorder", DisableParallelization = true)]
public class TrackRecorderCollection
{
}

[Collection("track-recorder")]
public class DetectionTrackRecorderTests
{
  private static readonly DateTime T0 = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
  private const double MetresPerDegree = 1 / (6371000 * Math.PI / 180);

  private static DetectionSample Sample(
    DetectionKind kind = DetectionKind.Person,
    long trackId = 7,
    float left = 0.3f,
    float top = 0.9f,
    float width = 0f,
    float height = 0f) =>
    new("cv", trackId, kind, left, top, width, height, null, T0);

  private sealed record Run(List<RecordedTrackPoint> Points, string Trace);

  private static async Task<Run> RecordAsync(
    DetectionSample sample,
    bool storeTracks = true,
    CameraSpatialModel? model = null)
  {
    var sink = new Sink();
    var settings = new Settings(storeTracks);
    var spatial = new Spatial(model ?? Model());
    var stream = new ScriptedStream("camera-1", sample);
    using var recorder = new DetectionTrackRecorder(
      stream,
      settings,
      spatial,
      sink,
      NullLogger<DetectionTrackRecorder>.Instance);

    // StartAsync only schedules the background body on this runtime, and a stop that arrives
    // before it starts cancels the task without ever entering it. Wait until the stream has been
    // entered, exactly as a deployment's lifetime does.
    await recorder.StartAsync(CancellationToken.None);
    await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await recorder.StopAsync(CancellationToken.None);
    try
    {
      await recorder.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
    }
    catch (OperationCanceledException)
    {
    }

    var trace =
      $"state={recorder.ExecuteTask!.Status} settings={settings.Calls} " +
      $"spatial={spatial.Calls} writes={sink.Calls} points={sink.Points.Count}";
    return new Run(sink.Points, trace);
  }

  [Fact]
  public async Task ADetectionBecomesAPointOnTheGround()
  {
    var run = await RecordAsync(Sample());

    Assert.True(run.Points.Count == 1, run.Trace);
    var point = Assert.Single(run.Points);
    Assert.Equal("camera-1", point.CameraId);
    Assert.Equal("cv", point.Source);
    Assert.Equal(7, point.TrackId);
    Assert.Equal(DetectionKind.Person, point.Kind);
    Assert.Equal(41.3 + 5 * MetresPerDegree, point.Lat, 8);
    Assert.Equal(69.24 - 2 * MetresPerDegree / Math.Cos(41.3 * Math.PI / 180), point.Lon, 8);
  }

  [Fact]
  public async Task ACameraThatDoesNotRecordWritesNothing()
  {
    var run = await RecordAsync(Sample(), storeTracks: false);

    Assert.True(run.Points.Count == 0, run.Trace);
  }

  [Fact]
  public async Task AFaceHasNoGroundPointAndIsNotWritten()
  {
    var run = await RecordAsync(Sample(kind: DetectionKind.Face));

    Assert.True(run.Points.Count == 0, run.Trace);
  }

  [Fact]
  public async Task ATrackWithoutAnIdIsNotWritten()
  {
    var run = await RecordAsync(Sample(trackId: 0));

    Assert.True(run.Points.Count == 0, run.Trace);
  }

  [Fact]
  public async Task ACameraWithoutAGroundFitWritesNothing()
  {
    var response = new CameraSpatialModelResponse
    {
      Found = true,
      Space = new Space { Id = "yard", Name = "yard", Kind = SpaceKind.Plan, RealCoordinates = true },
      Placement = new DevicePlacement
      {
        DeviceId = "cam", SpaceId = "yard", IsReference = true, Lat = 41.3, Lon = 69.24, HeightM = 6,
      },
    };

    var run = await RecordAsync(Sample(), model: CameraSpatialModel.Build(response));

    Assert.True(run.Points.Count == 0, run.Trace);
  }

  [Fact]
  public async Task AStopDuringAWriteDoesNotCancelTheBatch()
  {
    var sink = new BlockingSink();
    var stream = new ScriptedStream("camera-1", Sample());
    using var recorder = new DetectionTrackRecorder(
      stream,
      new Settings(true),
      new Spatial(Model()),
      sink,
      NullLogger<DetectionTrackRecorder>.Instance);

    await recorder.StartAsync(CancellationToken.None);
    await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    // The flush loop has taken the batch out of the buffer and is inside the write.
    await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var stopping = recorder.StopAsync(CancellationToken.None);
    sink.Release.TrySetResult();
    await stopping;
    try
    {
      await recorder.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
    }
    catch (OperationCanceledException)
    {
    }

    // The stop must not abort a write already under way: exactly these points are what the
    // final flush cannot see, because the batch has left the buffer.
    Assert.True(sink.Points.Count == 1, $"writes={sink.Calls} points={sink.Points.Count}");
  }

  private sealed class ScriptedStream(string cameraId, DetectionSample sample) : IDetectionStream
  {
    /// <summary>Set once the recorder has entered the stream, which is when the point is queued.</summary>
    public TaskCompletionSource Started { get; } =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task ConsumeAsync(Action<string, DetectionSample> dispatch, CancellationToken ct)
    {
      Started.TrySetResult();
      dispatch(cameraId, sample);
      return Task.Delay(Timeout.Infinite, ct);
    }
  }

  private sealed class Settings(bool on) : ITrackSettingsSource
  {
    public int Calls;
    public Task<bool> StoreTracksAsync(string cameraId, CancellationToken ct)
    {
      Interlocked.Increment(ref Calls);
      return Task.FromResult(on);
    }
  }

  private sealed class Spatial(CameraSpatialModel? model) : ISpatialModelSource
  {
    public int Calls;
    public Task<CachedLookup<CameraSpatialModel>> LookupAsync(
      string cameraId, bool fresh, CancellationToken ct)
    {
      Interlocked.Increment(ref Calls);
      return Task.FromResult(new CachedLookup<CameraSpatialModel>(model, Failed: false));
    }
  }

  private sealed class Sink : ITrackPointSink
  {
    public List<RecordedTrackPoint> Points { get; } = new();
    public int Calls;

    public Task WriteAsync(IReadOnlyList<RecordedTrackPoint> points, CancellationToken ct)
    {
      Interlocked.Increment(ref Calls);
      lock (Points)
        Points.AddRange(points);
      return Task.CompletedTask;
    }
  }

  /// <summary>A sink that holds the write open, so a stop can arrive while it is in flight.</summary>
  private sealed class BlockingSink : ITrackPointSink
  {
    public TaskCompletionSource Entered { get; } =
      new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } =
      new(TaskCreationOptions.RunContinuationsAsynchronously);
    public List<RecordedTrackPoint> Points { get; } = new();
    public int Calls;

    public async Task WriteAsync(IReadOnlyList<RecordedTrackPoint> points, CancellationToken ct)
    {
      Interlocked.Increment(ref Calls);
      Entered.TrySetResult();
      await Release.Task.WaitAsync(ct);
      lock (Points)
        Points.AddRange(points);
    }
  }

  /// <summary>A camera 6 m up over a square of ground, with four marks fixing the fit.</summary>
  private static CameraSpatialModel Model()
  {
    var response = new CameraSpatialModelResponse
    {
      Found = true,
      Space = new Space { Id = "yard", Name = "yard", Kind = SpaceKind.Plan, RealCoordinates = true },
      Placement = new DevicePlacement
      {
        DeviceId = "cam", SpaceId = "yard", IsReference = true, Lat = 41.3, Lon = 69.24, HeightM = 6,
      },
    };

    (double X, double Y, double North, double East)[] marks =
      [(0.3, 0.9, 5, -2), (0.7, 0.9, 5, 2), (0.6, 0.4, 15, 2), (0.4, 0.4, 15, -2)];
    foreach (var (x, y, north, east) in marks)
    {
      response.GroundObservations.Add(new GeoGroundObservation
      {
        LandmarkId = $"{x}/{y}",
        Lat = 41.3 + north * MetresPerDegree,
        Lon = 69.24 + east * MetresPerDegree / Math.Cos(41.3 * Math.PI / 180),
        X = (float)x,
        Y = (float)y,
      });
    }

    return CameraSpatialModel.Build(response);
  }
}
