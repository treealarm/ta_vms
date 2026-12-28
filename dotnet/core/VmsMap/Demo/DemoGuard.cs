namespace VmsMap.Demo;

/// <summary>
/// The demo world needs a local video node: its cameras hang off the machine's own OWN_SERVER_ID.
/// A new Site profile without one is a complete store whose startup must not depend on a demo.
/// </summary>
public static class DemoGuard
{
  public static bool RequiresLocalVideoNode(out string reason)
  {
    var role = (Environment.GetEnvironmentVariable("TAVMS_ROLE") ?? string.Empty).Trim();
    if (string.Equals(role, "site", StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OWN_SERVER_ID")))
    {
      reason = "a Site-only installation has no local video node (OWN_SERVER_ID) for the demo cameras";
      return true;
    }
    reason = string.Empty;
    return false;
  }
}
