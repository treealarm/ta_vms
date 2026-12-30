namespace VmsCfg;

/// <summary>
/// What kind of installation this VmsCfg belongs to, from the manifest environment.
/// </summary>
/// <remarks>
/// The new manifest layout sets <c>TAVMS_ROLE</c> to <c>site</c> or <c>node</c>. The legacy
/// layouts keep <c>standalone</c>/<c>core</c> (or leave the variable unset in the dev stack).
/// A new Site owns its node registry in its database and has no legacy join path; the legacy
/// core keeps issuing node packages and tokens until plan 47i switches the delivery over.
/// </remarks>
public sealed record DeploymentProfile(
  bool NewSiteProfile,
  bool LegacyJoinAvailable,
  IReadOnlyList<string> Roles)
{
  /// <summary>
  /// The process runs the Node role. Read from <c>TAVMS_ROLE=node</c>, never derived from
  /// <see cref="Roles"/>: a standalone Site lists both <c>site</c> and <c>node</c> there, and
  /// treating it as a Node would turn the store's authority into an unprovisioned node.
  /// </summary>
  public bool NodeProfile { get; init; }

  public static DeploymentProfile FromEnvironment() => FromRole(
    Environment.GetEnvironmentVariable("TAVMS_ROLE"),
    Environment.GetEnvironmentVariable("TAVMS_INSTALLATION_PROFILE"));

  public static DeploymentProfile FromRole(string? roleValue, string? installationProfileValue)
  {
    var role = (roleValue ?? string.Empty).Trim().ToLowerInvariant();
    var installationProfile = (installationProfileValue ?? string.Empty).Trim().ToLowerInvariant();
    if (role == "site")
    {
      IReadOnlyList<string> roles = installationProfile == "standalone"
        ? ["site", "node"]
        : ["site"];
      return new DeploymentProfile(true, false, roles);
    }
    if (role == "node")
      return new DeploymentProfile(false, false, ["node"]) { NodeProfile = true };
    return new DeploymentProfile(false, true, ["site", "node"]);
  }
}
