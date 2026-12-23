using Microsoft.Extensions.Logging.Abstractions;

namespace VmsAnalyticsSingleton.Tests;

public sealed class DetectionCropWriterTests
{
  private const long TrackId = 7;
  private static readonly DateTime At = new(2026, 12, 23, 12, 0, 0, 123, DateTimeKind.Utc);
  private static readonly byte[] Jpeg = [1, 2, 3, 4];

  [Fact]
  public void RelativePathIsDeterministicAndIncludesKindAndMicroseconds()
  {
    var key = DetectionDeliveryKey.Create(
      TestDetection.CameraA, TrackId, TestDetection.FaceKind, At.AddTicks(4560));

    var path = DetectionCropWriter.BuildRelativePath(key);

    Assert.Equal(
      $"crops/{TestDetection.CameraA}/2026/12/23/12/7_face_20261223T120000123456.jpg",
      path);
  }

  [Fact]
  public void FaceAndPersonOnTheSameTrackDoNotShareCropFile()
  {
    var face = DetectionDeliveryKey.Create(
      TestDetection.CameraA, TrackId, TestDetection.FaceKind, At);
    var person = DetectionDeliveryKey.Create(
      TestDetection.CameraA, TrackId, TestDetection.PersonKind, At);

    Assert.NotEqual(
      DetectionCropWriter.BuildRelativePath(face),
      DetectionCropWriter.BuildRelativePath(person));
  }

  [Fact]
  public async Task WriteGoesThroughTemporaryFileAndAtomicRename()
  {
    using var temp = new TempDirectory();
    var lookup = new FakeCameraStorageLookup();
    lookup.Roots[TestDetection.StorageA] = temp.FullPath;
    var writer = new DetectionCropWriter(lookup, NullLogger<DetectionCropWriter>.Instance);
    var relative = "crops/camera/2026/12/23/12/crop.jpg";

    var ok = await writer.WriteAsync(TestDetection.StorageA, relative, Jpeg, default);

    Assert.True(ok);
    var finalPath = Path.Combine(temp.FullPath, relative);
    Assert.Equal(Jpeg, await File.ReadAllBytesAsync(finalPath));
    Assert.False(File.Exists(finalPath + ".tmp"));
  }

  [Fact]
  public async Task WriteFailureReturnsFalseAndLeavesNoTemporaryFile()
  {
    using var temp = new TempDirectory();
    var lookup = new FakeCameraStorageLookup();
    lookup.Roots[TestDetection.StorageA] = temp.FullPath;
    var writer = new DetectionCropWriter(lookup, NullLogger<DetectionCropWriter>.Instance);
    // A file where the "crops" directory must be makes directory creation fail.
    await File.WriteAllBytesAsync(Path.Combine(temp.FullPath, "crops"), [0]);

    var ok = await writer.WriteAsync(
      TestDetection.StorageA, "crops/camera/crop.jpg", Jpeg, default);

    Assert.False(ok);
    Assert.False(File.Exists(Path.Combine(temp.FullPath, "crops", "camera", "crop.jpg.tmp")));
    Assert.False(File.Exists(Path.Combine(temp.FullPath, "crops", "camera", "crop.jpg")));
  }

  [Fact]
  public async Task MissingStorageRootReturnsFalse()
  {
    var lookup = new FakeCameraStorageLookup();
    var writer = new DetectionCropWriter(lookup, NullLogger<DetectionCropWriter>.Instance);

    var ok = await writer.WriteAsync(TestDetection.StorageA, "crops/camera/crop.jpg", Jpeg, default);

    Assert.False(ok);
  }

  [Fact]
  public async Task PlanReturnsNullWhenCameraHasNoStorage()
  {
    var lookup = new FakeCameraStorageLookup();
    var writer = new DetectionCropWriter(lookup, NullLogger<DetectionCropWriter>.Instance);
    var key = DetectionDeliveryKey.Create(
      TestDetection.CameraA, TrackId, TestDetection.PersonKind, At);

    var target = await writer.PlanAsync(TestDetection.CameraA, key, default);

    Assert.Null(target);
  }
}
