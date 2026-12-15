using Vms.Cfg;
using VmsMap.Adapter;
using Xunit;

namespace VmsMap.Tests;

// A kind is a domain concept, not a protocol: two integrations may serve it, and a message from one
// must never be handled with the other's descriptor.
public class DeviceKindIndexTests
{
  private const string Kind = "fire_panel";
  private const string FirstIntegration = "bacnet";
  private const string SecondIntegration = "other";

  private static DeviceKindDescriptor Descriptor(string kind, string integration) => new()
  {
    Kind = kind,
    Integration = integration,
  };

  private static DeviceKindIndex SharedKind() => DeviceKindIndex.Build(
  [
    Descriptor(Kind, FirstIntegration),
    Descriptor(Kind, SecondIntegration),
    Descriptor("test_sensor", "test"),
  ]);

  [Fact]
  public void ThePairSelectsTheDescriptor()
  {
    var index = SharedKind();

    Assert.True(index.TryGet(Kind, SecondIntegration, out var descriptor));
    Assert.Equal(SecondIntegration, descriptor.Integration);
  }

  [Fact]
  public void AnIntegrationThatDoesNotServeTheKindIsNotGivenAnothersDescriptor()
  {
    var index = SharedKind();

    Assert.False(index.TryGet(Kind, "unknown", out _));
  }

  [Fact]
  public void WithoutAnIntegrationASingleDescriptorIsTheFallback()
  {
    var index = SharedKind();

    Assert.True(index.TryGet("test_sensor", null, out var descriptor));
    Assert.Equal("test", descriptor.Integration);
  }

  [Fact]
  public void WithoutAnIntegrationAnAmbiguousKindIsNotGuessed()
  {
    var index = SharedKind();

    Assert.False(index.TryGet(Kind, null, out _));
    Assert.True(index.IsAmbiguous(Kind));
  }

  [Fact]
  public void AKindOnlyOneIntegrationServesIsNotAmbiguous()
  {
    var index = SharedKind();

    Assert.False(index.IsAmbiguous("test_sensor"));
    Assert.True(index.TryGetUnique("test_sensor", out var descriptor));
    Assert.False(index.TryGetUnique(Kind, out _));
    Assert.Equal("test", descriptor.Integration);
  }
}
