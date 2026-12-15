using System.IO.BACnet;
using Microsoft.Extensions.Logging.Abstractions;
using VmsBacnet.Bacnet;

namespace VmsBacnet.Tests;

// A sweep is all or nothing. A zone whose Present_Value did not come back, or a panel that
// listed no objects at all, is a failed read: the poller must count it as one instead of
// publishing a complete-looking snapshot with a zone silently in its previous state.
public class BacnetPanelClientTests
{
  private const string PanelName = "fire panel";
  private const uint DeviceInstance = 1002;
  private const uint ZoneInstance = 101;
  private const string ZoneName = "zone 101";
  private const string AlarmState = FireStates.FireAlarm;

  private static readonly PanelConfig Panel = new()
  {
    Name = PanelName,
    NetworkKey = "bench",
    DeviceInstance = DeviceInstance,
    Network = 100,
    Address = "01",
    Host = "192.0.2.10",
    Port = 47808,
  };

  private static readonly BacnetObjectId ZoneId =
    new(BacnetObjectTypes.OBJECT_LIFE_SAFETY_ZONE, ZoneInstance);

  private static readonly BacnetObjectId DeviceId =
    new(BacnetObjectTypes.OBJECT_DEVICE, DeviceInstance);

  private sealed class FakeReader : IBacnetPropertyReader
  {
    public Func<BacnetObjectId, BacnetPropertyIds, IList<BacnetValue>> Answer { get; set; } =
      (_, _) => [];

    public Task<IList<BacnetValue>> ReadAsync(
      BacnetAddress address,
      BacnetObjectId objectId,
      BacnetPropertyIds propertyId,
      CancellationToken ct) =>
      Task.FromResult(Answer(objectId, propertyId));
  }

  private sealed class PanelAnswers
  {
    public IList<BacnetValue> ObjectList { get; set; } = [new BacnetValue(ZoneId)];
    public IList<BacnetValue> Name { get; set; } = [new BacnetValue(ZoneName)];
    public IList<BacnetValue> Present { get; set; } = [new BacnetValue(2u)];
  }

  private static FakeReader ReaderWith(PanelAnswers answers) => new()
  {
    Answer = (objectId, propertyId) => (objectId, propertyId) switch
    {
      (_, BacnetPropertyIds.PROP_OBJECT_LIST) => answers.ObjectList,
      (_, BacnetPropertyIds.PROP_OBJECT_NAME) => answers.Name,
      (_, BacnetPropertyIds.PROP_PRESENT_VALUE) => answers.Present,
      _ => [],
    },
  };

  private static BacnetPanelClient Client(FakeReader reader) =>
    new(reader, NullLogger<BacnetPanelClient>.Instance);

  [Fact]
  public async Task ACompleteReadReturnsTheZoneAndItsState()
  {
    var reading = await Client(ReaderWith(new PanelAnswers())).ReadAsync(Panel, default);

    Assert.NotNull(reading);
    Assert.Equal(PanelName, reading.Name);
    var zone = Assert.Single(reading.Zones);
    Assert.Equal(ZoneInstance.ToString(), zone.Token);
    Assert.Equal(ZoneName, zone.Name);
    Assert.Equal(AlarmState, zone.State);
    Assert.True(zone.Present);
  }

  [Fact]
  public async Task AZoneWithoutAPresentValueFailsTheSweep()
  {
    var answers = new PanelAnswers { Present = [] };

    await Assert.ThrowsAsync<InvalidDataException>(
      () => Client(ReaderWith(answers)).ReadAsync(Panel, default));
  }

  [Fact]
  public async Task APanelThatListsNoObjectsFailsTheSweep()
  {
    var answers = new PanelAnswers { ObjectList = [] };

    await Assert.ThrowsAsync<InvalidDataException>(
      () => Client(ReaderWith(answers)).ReadAsync(Panel, default));
  }

  [Fact]
  public async Task AZoneWithoutANameIsNamedByItsInstance()
  {
    var answers = new PanelAnswers { Name = [] };

    var reading = await Client(ReaderWith(answers)).ReadAsync(Panel, default);

    Assert.Equal($"Zone-{ZoneInstance}", Assert.Single(reading!.Zones).Name);
  }

  [Fact]
  public async Task AnUnknownLifeSafetyValueIsNoState()
  {
    // 4 and 5 are faultPreAlarm and faultAlarm: not in the bench profile. Reporting no state
    // makes the map show UNKNOWN rather than guessing a condition from a number it does not know.
    var answers = new PanelAnswers { Present = [new BacnetValue(4u)] };

    var reading = await Client(ReaderWith(answers)).ReadAsync(Panel, default);

    Assert.Null(Assert.Single(reading!.Zones).State);
  }

  [Fact]
  public async Task TheAddressCarriesTheConfiguredPortAndRoute()
  {
    // A port other than the BACnet default proves it comes from the configuration: the
    // constructor's third argument is the network number, not the UDP port.
    var address = await BacnetPanelClient.AddressOfAsync(
      Panel with { Port = 51000 }, default);

    Assert.Equal([192, 0, 2, 10, 0xC7, 0x38], address.adr);
    Assert.Equal(Panel.Network, address.RoutedSource.net);
    Assert.Equal(Panel.AddressBytes(), address.RoutedSource.adr);
  }

  [Fact]
  public async Task AHostNameIsResolvedToAnIPv4Address()
  {
    var address = await BacnetPanelClient.AddressOfAsync(
      Panel with { Host = "localhost" }, default);

    Assert.Equal([127, 0, 0, 1, 0xBA, 0xC0], address.adr);
  }

  [Fact]
  public async Task ObjectsThatAreNotLifeSafetyZonesAreIgnored()
  {
    var answers = new PanelAnswers
    {
      ObjectList = [new BacnetValue(DeviceId), new BacnetValue(ZoneId)],
    };

    var reading = await Client(ReaderWith(answers)).ReadAsync(Panel, default);

    Assert.Equal(ZoneInstance.ToString(), Assert.Single(reading!.Zones).Token);
  }
}
