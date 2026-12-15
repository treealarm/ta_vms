using Vms.Map;
using web_srv.Types.Dto;

namespace web_srv.Tests;

// A placement is a device's, not a camera's: the geometry the DTO carries is present only when the
// service stored it, and a panel's placement maps back without inventing a view cone.
public class SpatialPlacementMappingTests
{
  private const string DeviceId = "33333333-3333-3333-3333-333333333333";
  private const string SpaceId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  private const string NodeId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
  private const string DeviceNodeId = "cccccccc-cccc-cccc-cccc-cccccccccccc";
  private const string PanelKind = "fire_panel";
  private const double Height = 3;
  private const double Heading = 90;
  private const double Hfov = 60;
  private const double Range = 30;

  [Fact]
  public void APanelPlacementHasNoGeometry()
  {
    var dto = SpatialMapper.ToDto(new DevicePlacement
    {
      DeviceId = DeviceId,
      Kind = PanelKind,
      NodeId = NodeId,
      DeviceNodeId = DeviceNodeId,
      SpaceId = SpaceId,
      IsReference = true,
      Lat = 0.5,
      Lon = 0.5,
    });

    Assert.Null(dto.HeightM);
    Assert.Null(dto.HeadingDeg);
    Assert.Null(dto.HfovDeg);
    Assert.Null(dto.RangeM);
    Assert.Equal(PanelKind, dto.Kind);
    Assert.Equal(NodeId, dto.NodeId);
    Assert.Equal(DeviceNodeId, dto.DeviceNodeId);

    var back = SpatialMapper.ToProto(DeviceId, SpaceId, dto);
    Assert.False(back.HasHeightM);
    Assert.False(back.HasHeadingDeg);
    Assert.False(back.HasHfovDeg);
    Assert.False(back.HasRangeM);
  }

  [Fact]
  public void ACameraPlacementCarriesTheViewCone()
  {
    var dto = SpatialMapper.ToDto(new DevicePlacement
    {
      DeviceId = DeviceId,
      Kind = "camera",
      SpaceId = SpaceId,
      IsReference = true,
      Lat = 0.5,
      Lon = 0.5,
      HeightM = Height,
      HeadingDeg = Heading,
      HfovDeg = Hfov,
      RangeM = Range,
    });

    Assert.Equal(Height, dto.HeightM);
    Assert.Equal(Heading, dto.HeadingDeg);
    Assert.Equal(Hfov, dto.HfovDeg);
    Assert.Equal(Range, dto.RangeM);

    var back = SpatialMapper.ToProto(DeviceId, SpaceId, dto);
    Assert.True(back.HasHeightM);
    Assert.Equal(Heading, back.HeadingDeg);
  }
}
