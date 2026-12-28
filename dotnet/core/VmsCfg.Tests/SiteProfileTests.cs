namespace VmsCfg.Tests;

public sealed class SiteProfileTests
{
  [Fact]
  public void ManifestSiteIsANewProfileWithNoLegacyJoin()
  {
    var profile = DeploymentProfile.FromRole("site", "site");

    Assert.True(profile.NewSiteProfile);
    Assert.False(profile.LegacyJoinAvailable);
    Assert.Equal(["site"], profile.Roles);
  }

  [Fact]
  public void ManifestStandaloneSiteReportsBothRolesAndStillHasNoLegacyJoin()
  {
    var profile = DeploymentProfile.FromRole("site", "standalone");

    Assert.True(profile.NewSiteProfile);
    Assert.False(profile.LegacyJoinAvailable);
    Assert.Equal(["site", "node"], profile.Roles);
  }

  [Theory]
  [InlineData(null, null)]
  [InlineData("standalone", null)]
  [InlineData("core", null)]
  public void LegacyProfilesKeepTheLegacyJoin(string? role, string? installationProfile)
  {
    var profile = DeploymentProfile.FromRole(role, installationProfile);

    Assert.False(profile.NewSiteProfile);
    Assert.True(profile.LegacyJoinAvailable);
    Assert.Equal(["site", "node"], profile.Roles);
  }

  [Fact]
  public void EmptySiteCompositionIsAcceptedOnlyForTheNewSiteProfile()
  {
    Assert.Empty(NodeRegistry.ParseConfiguredPairs("", allowEmpty: true));
    Assert.Empty(NodeRegistry.ParseConfiguredPairs("   ", allowEmpty: true));
    Assert.Throws<InvalidOperationException>(() => NodeRegistry.ParseConfiguredPairs(""));
  }

  [Fact]
  public void MalformedPairIsStillRejectedWhenEmptyIsAllowed()
  {
    Assert.Throws<InvalidOperationException>(
      () => NodeRegistry.ParseConfiguredPairs("vms:vmsfs:vmsonvif", allowEmpty: true));
  }
}
