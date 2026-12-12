using Vms.Analytics;
using Vms.Map;
using VmsPtzTrackingSingleton.Geo;

namespace VmsPtzTrackingSingleton.Tests;

/// <summary>
/// The border between "a box in a picture" and "a point on the map": which classes are written at
/// all, and where the bottom centre of the box lands. The fit itself is tested in the dedicated
/// homography tests; this is the contract the recorder relies on.
/// </summary>
public class TrackRecordingTests
{
  [Theory]
  [InlineData(DetectionKind.Person, "person")]
  [InlineData(DetectionKind.Vehicle, "vehicle")]
  [InlineData(DetectionKind.Animal, "animal")]
  public void TheGroundClassesAreWritten(DetectionKind kind, string word)
  {
    Assert.Equal(word, TrackKinds.Word(kind));
  }

  [Theory]
  [InlineData(DetectionKind.Face)]
  [InlineData(DetectionKind.LicensePlate)]
  [InlineData(DetectionKind.Unspecified)]
  public void AClassWhoseBoxDoesNotTouchTheGroundIsNotWritten(DetectionKind kind)
  {
    Assert.Null(TrackKinds.Word(kind));
  }

  [Fact]
  public void TheBottomCentreOfTheBoxLandsOnTheMarkedPlace()
  {
    var model = Model(out var expectedLat, out var expectedLon);

    // The square's first mark is at (0.3, 0.9) in the picture; a box that ends there has its
    // bottom centre exactly on it.
    var sample = Sample(left: 0.3f, top: 0.9f, width: 0f, height: 0f);

    var at = GroundPoint.Project(model, sample);

    Assert.NotNull(at);
    Assert.Equal(expectedLat, at.Value.Lat, 8);
    Assert.Equal(expectedLon, at.Value.Lon, 8);
  }

  [Fact]
  public void APointAboveTheHorizonHasNoGroundPoint()
  {
    var model = Model(out _, out _);

    // The frame's top row, well above the marked ground: the homography's denominator changes
    // sign there, and the point is not a place on this floor.
    Assert.Null(GroundPoint.Project(model, Sample(0.5f, -1f, 0f, 0f)));
  }

  [Fact]
  public void ACameraWithoutAGroundFitHasNoGroundPoint()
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

    Assert.Null(GroundPoint.Project(CameraSpatialModel.Build(response), Sample(0.5f, 0.9f, 0.1f, 0.1f)));
    Assert.Null(GroundPoint.Project(null, Sample(0.5f, 0.9f, 0.1f, 0.1f)));
  }

  private static DetectionSample Sample(float left, float top, float width, float height) =>
    new("cv", 7, DetectionKind.Person, left, top, width, height, null, DateTime.UtcNow);

  /// <summary>A camera 6 m up over a square of ground, with four marks fixing the fit.</summary>
  private static CameraSpatialModel Model(out double firstMarkLat, out double firstMarkLon)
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

    const double metre = 1 / (EnuFrame.EarthRadiusM * Math.PI / 180);
    (double X, double Y, double North, double East)[] marks =
      [(0.3, 0.9, 5, -2), (0.7, 0.9, 5, 2), (0.6, 0.4, 15, 2), (0.4, 0.4, 15, -2)];

    firstMarkLat = 0;
    firstMarkLon = 0;
    foreach (var (x, y, north, east) in marks)
    {
      var lat = 41.3 + north * metre;
      var lon = 69.24 + east * metre / Math.Cos(41.3 * Math.PI / 180);
      if (firstMarkLat == 0 && firstMarkLon == 0)
      {
        firstMarkLat = lat;
        firstMarkLon = lon;
      }

      response.GroundObservations.Add(new GeoGroundObservation
      {
        LandmarkId = $"{x}/{y}", Lat = lat, Lon = lon, X = (float)x, Y = (float)y,
      });
    }

    return CameraSpatialModel.Build(response);
  }
}
