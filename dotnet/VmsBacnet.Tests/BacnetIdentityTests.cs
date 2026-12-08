using VmsBacnet;

namespace VmsBacnet.Tests;

// The panel id must survive a router or DNET change: the routing number is not part of the key.
public class BacnetIdentityTests
{
  private const string NetworkKey = "bench";
  private const string OtherNetworkKey = "other site";
  private const uint DeviceInstance = 1002;

  [Fact]
  public void TheSameLogicalPanelKeepsItsId()
  {
    Assert.Equal(
      BacnetIdentity.For(NetworkKey, DeviceInstance),
      BacnetIdentity.For(NetworkKey, DeviceInstance));
  }

  [Fact]
  public void AnotherNetworkKeyOrInstanceIsAnotherDevice()
  {
    var panel = BacnetIdentity.For(NetworkKey, DeviceInstance);

    Assert.NotEqual(panel, BacnetIdentity.For(OtherNetworkKey, DeviceInstance));
    Assert.NotEqual(panel, BacnetIdentity.For(NetworkKey, DeviceInstance + 1));
  }

  [Fact]
  public void TheIdIsAUuidVersionFive()
  {
    var text = BacnetIdentity.For(NetworkKey, DeviceInstance).ToString("D");

    Assert.Equal('5', text[14]);
    Assert.Contains(text[19], "89ab");
  }
}
