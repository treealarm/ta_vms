using Vms.Cfg;
using VmsMap.Clients;

namespace VmsMap.Tests;

// The catalog is the map's whole view of a camera, so a flag the map will act on has to survive
// this hop: VmsCfg keeps it, and everything downstream — the follower, the calibration refusal —
// reads it from CameraInfo alone.
public class CameraCatalogTests
{
  // The fixtures these tests share.
  private const string CameraOneId = "cam1";
  private const string ServerOneId = "srv1";
  private const string FrontDoorName = "front door";

  [Fact]
  public void TheGeoFromDeviceFlagReachesTheMap()
  {
    var info = VmsCfgCameraCatalog.ToInfo(new CameraSetup
    {
      GeoFromDevice = true,
    }, Summary(CameraOneId, FrontDoorName));

    Assert.True(info.GeoFromDevice);
    Assert.Equal(CameraOneId, info.CameraId);
  }

  [Fact]
  public void ACameraWithoutTheFlagKeepsItsPlace()
  {
    var info = VmsCfgCameraCatalog.ToInfo(
      new CameraSetup(), Summary(CameraOneId, FrontDoorName));

    Assert.False(info.GeoFromDevice);
  }

  [Fact]
  public void OnlyTheNonDisabledStreamsReachTheMap()
  {
    const string MainStream = "main";
    const string SubStream = "sub";

    var info = VmsCfgCameraCatalog.ToInfo(new CameraSetup
    {
      Streams =
      {
        new CameraStream { StreamName = MainStream },
        new CameraStream { StreamName = SubStream, Disabled = true },
      },
    }, Summary(CameraOneId, FrontDoorName));
    Assert.True(info.HasConfiguredStreams);
  }

  [Fact]
  public void ACameraWithoutStreamsHasNoConfiguredStreams()
  {
    var info = VmsCfgCameraCatalog.ToInfo(
      new CameraSetup(), Summary(CameraOneId, FrontDoorName));

    Assert.Empty(info.VideoStreams!);
    Assert.False(info.HasConfiguredStreams);
  }

  [Fact]
  public void TheOnvifConnectionReachesTheMap()
  {
    const string OnvifAddress = "10.0.0.5";
    const int OnvifPort = 80;

    var withOnvif = VmsCfgCameraCatalog.ToInfo(new CameraSetup
    {
      OnvifConn = new OnvifConnection { Ip = OnvifAddress, Port = OnvifPort },
    }, Summary(CameraOneId, FrontDoorName));
    var withoutOnvif = VmsCfgCameraCatalog.ToInfo(
      new CameraSetup(), Summary(CameraOneId, FrontDoorName));

    Assert.True(withOnvif.HasOnvif);
    Assert.False(withoutOnvif.HasOnvif);
  }

  [Fact]
  public void ADisabledCameraReachesTheMapAsDisabled()
  {
    var info = VmsCfgCameraCatalog.ToInfo(
      new CameraSetup(), Summary(CameraOneId, FrontDoorName, enabled: false));

    Assert.True(info.Disabled);
  }

  private static DeviceSummary Summary(
    string id, string name, string containerId = ServerOneId, bool enabled = true) => new()
  {
    Id = id,
    Kind = "camera",
    Integration = "onvif",
    Name = name,
    Enabled = enabled,
    ContainerId = containerId,
  };
}
