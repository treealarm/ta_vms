namespace VmsBacnet.Tests;

// The registry's answer replaces the whole set in one assignment: a disabled device is not polled,
// an unusable configuration is reported instead of polled, and a real change wakes the poller while
// an identical answer does not.
public class PanelCatalogTests
{
  [Fact]
  public void ApplyKeepsEnabledPanelsAndReportsUnusableOnes()
  {
    var catalog = PanelFixtures.Catalog();

    catalog.Apply(
    [
      PanelFixtures.Device(),
      PanelFixtures.Device(deviceId: PanelFixtures.SecondDeviceId, enabled: false),
      PanelFixtures.Device(deviceId: PanelFixtures.ThirdDeviceId, host: "////"),
    ]);

    var panel = Assert.Single(catalog.Current);
    Assert.Equal(PanelFixtures.DeviceId, panel.DeviceId);

    var invalid = Assert.Single(catalog.Invalid);
    Assert.Equal(PanelFixtures.ThirdDeviceId, invalid.DeviceId);
    Assert.Contains(invalid.Errors, error =>
      error.Field == "host" && error.Code == "pattern");
  }

  [Fact]
  public void ANewConfigurationReplacesTheSetAndTheOldOneIsNoLongerCurrent()
  {
    var catalog = PanelFixtures.Catalog();

    var before = PanelFixtures.Device();
    catalog.Apply([before]);
    var oldPanel = PanelFixtures.Panel(before);
    Assert.True(catalog.IsCurrent(oldPanel));

    var after = PanelFixtures.Device(revision: 4, host: "192.0.2.11");
    catalog.Apply([after]);

    Assert.False(catalog.IsCurrent(oldPanel));
    var newPanel = PanelFixtures.Panel(after);
    Assert.True(catalog.IsCurrent(newPanel));
    Assert.Equal("192.0.2.11", Assert.Single(catalog.Current).Host);
  }

  [Fact]
  public void DisablingADeviceRemovesItFromTheSet()
  {
    var catalog = PanelFixtures.Catalog();

    catalog.Apply([PanelFixtures.Device()]);
    Assert.Single(catalog.Current);

    catalog.Apply([PanelFixtures.Device(enabled: false)]);
    Assert.Empty(catalog.Current);
    Assert.Empty(catalog.Invalid);
  }

  [Fact]
  public async Task AChangedSetWakesThePollerButAnIdenticalOneDoesNot()
  {
    var catalog = PanelFixtures.Catalog();

    catalog.Apply([PanelFixtures.Device()]);
    Assert.Equal(1, catalog.PendingSignals);

    await catalog.WaitAsync(TimeSpan.Zero, default);
    Assert.Equal(0, catalog.PendingSignals);

    catalog.Apply([PanelFixtures.Device()]);
    Assert.Equal(0, catalog.PendingSignals);

    catalog.Apply([PanelFixtures.Device(revision: 4)]);
    Assert.Equal(1, catalog.PendingSignals);
  }
}
