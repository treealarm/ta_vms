namespace VmsCfg;

/// <summary>
/// The Dapr names VmsCfg publishes and writes its shared keys under. One place, so a notifier, the
/// gRPC service and a test name the same thing and none of them reads the environment twice.
/// </summary>
public sealed record VmsCfgBusSettings(string PubSubName, string StateStoreName)
{
  public static VmsCfgBusSettings FromEnvironment() => new(
    Require("PUBSUB_NAME"),
    Require("DAPR_STATE_STORE_NAME"));

  private static string Require(string name) =>
    Environment.GetEnvironmentVariable(name)
      ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");
}
