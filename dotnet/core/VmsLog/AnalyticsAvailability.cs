namespace VmsLog;

/// <summary>
/// Whether archive analytics (plan 47f) is available in this installation profile.
/// </summary>
/// <remarks>
/// A new manifest Site (<c>TAVMS_ROLE=site</c>) has no archive analytics until plan 47f. The
/// consumers that would otherwise address a Node's VmsAnalytics from the Site are disabled
/// explicitly, and the APIs report the unavailability instead of answering with an empty result
/// that looks like "no detections". Legacy layouts and Nodes keep the old behaviour.
/// </remarks>
public sealed record AnalyticsAvailability(bool Unavailable, string? Reason)
{
  public const string SiteUnavailableReason =
    "Archive analytics is not available in the Site profile yet (plan 47f)";

  public static AnalyticsAvailability Available { get; } = new(false, null);
  public static AnalyticsAvailability UnavailableSite { get; } = new(true, SiteUnavailableReason);

  public static AnalyticsAvailability FromEnvironment() =>
    IsSiteProfile() ? UnavailableSite : Available;

  public static bool IsSiteProfile()
  {
    var role = (Environment.GetEnvironmentVariable("TAVMS_ROLE") ?? string.Empty).Trim();
    return string.Equals(role, "site", StringComparison.OrdinalIgnoreCase);
  }
}
