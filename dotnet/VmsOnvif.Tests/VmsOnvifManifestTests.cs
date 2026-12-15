using VmsIntegration.Contracts;

namespace VmsOnvif.Tests;

// The manifest is the adapter's technical carrier of the platform's camera kind description, not
// the owner of the camera model. These checks keep the YAML copy honest to what VmsCfg expects.
public sealed class VmsOnvifManifestTests
{
  private static readonly string ManifestPath =
    Path.Combine(AppContext.BaseDirectory, "manifest.yml");

  [Fact]
  public void TheManifestDescribesTheLiveOnvifCameraIntegration()
  {
    var manifest = new IntegrationManifestLoader().LoadYaml(ManifestPath);

    Assert.Equal("onvif", manifest.Integration.Id);
    Assert.Equal(1, manifest.Integration.ApiVersion);
    Assert.False(manifest.Integration.Builtin);
    Assert.Equal("integration.onvif", manifest.Integration.TitleKey);
    Assert.Empty(manifest.Integration.Instance.Config);

    var kind = Assert.Single(manifest.Kinds);
    Assert.Equal("camera", kind.Kind);
    Assert.Equal("deviceKind.camera", kind.TitleKey);
    Assert.Equal("camera", kind.Icon);
    Assert.Equal("server", kind.Container);
    Assert.Equal("typed", kind.ConfigStorage);
    Assert.Equal(1, kind.ConfigSchemaVersion);
    Assert.Equal("DISCONNECTED", kind.ConnectionLossState);
    Assert.Equal("caller", kind.Identity.Rule);
    Assert.Empty(kind.Config);
    Assert.Equal(["video_stream", "ptz", "telemetry"], kind.Features);
    Assert.Empty(kind.Capabilities);
    Assert.Empty(kind.Extensions);
    Assert.Equal(["NO_VIDEO"], kind.States.Select(state => state.Code));
    Assert.Equal(["digital_input", "relay"], kind.ObjectTypes.Select(type => type.Kind));
    Assert.True(kind.Map.Placeable);
    Assert.False(kind.Map.ChildrenPlaceable);
    Assert.Empty(kind.Commands);
  }
}
