namespace VmsIntegration.Contracts;

// Every value is supplied by the adapter, which reads its own environment; the SDK never reads
// environment variables. Version is the build version of this instance, not of the manifest.
public sealed class VmsIntegrationOptions
{
  public string IntegrationId { get; set; } = string.Empty;
  public string AppId { get; set; } = string.Empty;
  public string CfgAppId { get; set; } = string.Empty;
  public string Version { get; set; } = string.Empty;
  public string ManifestPath { get; set; } = string.Empty;

  // Production values. Tests shorten them; this is a testability point, not a product knob.
  public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);
  public TimeSpan RegistrationRetryInterval { get; set; } = TimeSpan.FromSeconds(5);

  internal void Validate()
  {
    Require(IntegrationId, nameof(IntegrationId));
    Require(AppId, nameof(AppId));
    Require(CfgAppId, nameof(CfgAppId));
    Require(Version, nameof(Version));
    Require(ManifestPath, nameof(ManifestPath));

    if (HeartbeatInterval <= TimeSpan.Zero)
    {
      throw new InvalidOperationException("HeartbeatInterval must be positive");
    }

    if (RegistrationRetryInterval <= TimeSpan.Zero)
    {
      throw new InvalidOperationException("RegistrationRetryInterval must be positive");
    }
  }

  private static void Require(string value, string name)
  {
    if (string.IsNullOrWhiteSpace(value))
    {
      throw new InvalidOperationException($"VmsIntegrationOptions.{name} is required");
    }
  }
}
