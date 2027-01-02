using VmsSingleton.Scheduling;

namespace VmsSingleton.Tests;

// The schedule ticker and alarm-override expiry run once per runtime contour: each Node runs its
// own copy, the legacy shared contour keeps one, and a manifest Site runs none.
public class ScheduleRuntimeModuleTests
{
  [Theory]
  [InlineData("node", true)]
  [InlineData("site", false)]
  [InlineData("", true)]
  [InlineData(null, true)]
  [InlineData("standalone", true)]
  [InlineData("core", true)]
  [InlineData("SITE", false)]
  public void ScheduleRuntimeIsEnabledForEveryContourExceptAManifestSite(string? role, bool expected)
  {
    Assert.Equal(expected, ScheduleRuntimeModule.EnabledForRole(role));
  }
}
