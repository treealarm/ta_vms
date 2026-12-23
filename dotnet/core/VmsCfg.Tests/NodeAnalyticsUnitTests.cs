namespace VmsCfg.Tests;

public sealed class NodeAnalyticsUnitTests
{
  [Fact]
  public void SixPartEntryCarriesEmptyRoiAndTheAnalyticsId()
  {
    var pair = Assert.Single(
      NodeRegistry.ParseConfiguredPairs("vms:vmsfs:vmsonvif:vmslogger::vmsanalytics"));

    Assert.Equal(
      ("vms", "vmsfs", "vmsonvif", "vmslogger", "", "vmsanalytics"),
      pair);
  }

  [Fact]
  public void FiveAndFourPartEntriesHaveEmptyLaterParts()
  {
    var five = Assert.Single(
      NodeRegistry.ParseConfiguredPairs("vms:vmsfs:vmsonvif:vmslogger:roitrc"));
    Assert.Equal(("vms", "vmsfs", "vmsonvif", "vmslogger", "roitrc", ""), five);

    var four = Assert.Single(
      NodeRegistry.ParseConfiguredPairs("vms-2:vmsfs-2:vmsonvif-2:vmslogger-2"));
    Assert.Equal(("vms-2", "vmsfs-2", "vmsonvif-2", "vmslogger-2", "", ""), four);
  }

  [Theory]
  [InlineData("vms:vmsfs:vmsonvif")]
  [InlineData("vms:vmsfs:vmsonvif:vmslogger:roitrc:vmsanalytics:extra")]
  [InlineData(":vmsfs:vmsonvif:vmslogger:roitrc:vmsanalytics")]
  public void MalformedEntriesAreRejected(string raw)
  {
    Assert.Throws<InvalidOperationException>(() => NodeRegistry.ParseConfiguredPairs(raw));
  }
}
