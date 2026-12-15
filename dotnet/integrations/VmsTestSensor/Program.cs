using VmsTestSensor;

// The adapter reads its own environment, as the other services do; the SDK never does.
var app = TestSensorHost.Build(
  Require("APP_ID"),
  RequirePort("TEST_SENSOR_PORT"),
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
