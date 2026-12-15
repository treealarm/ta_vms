using Company.Integration;

// The adapter reads its own environment, like the other services; the SDK never does. A missing
// required variable is a misconfiguration and stops the process instead of falling back silently.
var app = IntegrationHost.Build(
  Require("APP_ID"),
  RequirePort("INTEGRATION_PORT"),
  Require("DAPR_CFG_APP_ID"),
  pubSubName: Require("PUBSUB_NAME"));

app.Run();

static string Require(string name) =>
  Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");

static int RequirePort(string name) =>
  int.TryParse(Environment.GetEnvironmentVariable(name), out var port)
    ? port
    : throw new InvalidOperationException(
      $"Required environment variable '{name}' must be a valid integer");
