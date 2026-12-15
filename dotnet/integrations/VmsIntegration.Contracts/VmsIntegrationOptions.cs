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

  // Loaded by the host before the services are built (IntegrationInstanceConfigLoader): the SDK
  // does not read it, but a service that needs a wiring value lets the host carry it here.
  public IntegrationInstanceConfig? InstanceConfig { get; set; }

  // The bus the adapter's device messages travel on. Empty disables the device source and the
  // publisher: an adapter that only implements the gRPC contract (a contract test, a diagnostic
  // tool) needs neither a sidecar nor a bus.
  public string PubSubName { get; set; } = string.Empty;

  // Production values. Tests shorten them; this is a testability point, not a product knob.
  public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);
  public TimeSpan RegistrationRetryInterval { get; set; } = TimeSpan.FromSeconds(5);
  public TimeSpan DevicePollInterval { get; set; } = TimeSpan.FromSeconds(10);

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

    if (DevicePollInterval <= TimeSpan.Zero)
    {
      throw new InvalidOperationException("DevicePollInterval must be positive");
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
