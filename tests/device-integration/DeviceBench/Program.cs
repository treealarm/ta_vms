using Dapr.Client;
using GStruct = Google.Protobuf.WellKnownTypes.Struct;
using GValue = Google.Protobuf.WellKnownTypes.Value;
using Empty = Google.Protobuf.WellKnownTypes.Empty;
using Vms.Cfg;
using Vms.Integration;
using Vms.Map;

// The test_sensor proof: a manifest-driven device created through the ordinary registry contract
// appears on the map, moves through its declared states, raises an alarm, answers an idempotent
// command through its adapter and is removed again — with no kind-specific code in VmsMap.
//
// Runs inside the compose network with a Dapr sidecar of its own; see README.md.

var cfgAppId = Require("DAPR_CFG_APP_ID");
var mapAppId = Require("DAPR_MAP_APP_ID");
var integrationId = Require("BENCH_INTEGRATION");

var cfg = new CfgService.CfgServiceClient(DaprClient.CreateInvocationInvoker(cfgAppId));
var map = new MapService.MapServiceClient(DaprClient.CreateInvocationInvoker(mapAppId));

var caller = new Vms.Map.Caller
{
  Username = "admin",
  Roles = { "admin" },
  Unrestricted = true,
};

var name = $"bench-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
var kind = "test_sensor";
const long Threshold = 10;
const long AlarmThreshold = 500;

await WaitUntilAsync(async () =>
{
  var kinds = await cfg.ListDeviceKindsAsync(new ListDeviceKindsRequest { Integration = integrationId });
  return kinds.Kinds.Any(descriptor =>
    descriptor.Kind == kind && descriptor.Integration == integrationId);
}, "the registry declares test_sensor", TimeSpan.FromMinutes(2));

Console.WriteLine("1. creating the device through CreateDevice");
var created = await cfg.CreateDeviceAsync(new CreateDeviceRequest
{
  Kind = kind,
  Integration = integrationId,
  Name = name,
  Generic = new GenericConfig
  {
    Fields = new GStruct
    {
      Fields =
      {
        ["label"] = GValue.ForString(name),
        ["threshold"] = GValue.ForNumber(Threshold),
        ["alarm_threshold"] = GValue.ForNumber(AlarmThreshold),
      },
    },
  },
});
var deviceId = created.Device.Summary.Id;
Console.WriteLine($"   device {deviceId}");

var canonical = await WaitValueAsync(
  async () => (await map.GetByNameAsync(new GetByNameRequest { Name = name, Caller = caller }))
    .Markers.FirstOrDefault(),
  "the canonical node exists", TimeSpan.FromMinutes(2));
Console.WriteLine($"2. canonical node {canonical.Id}");

var part = await WaitValueAsync(
  async () => (await map.GetByParentAsync(new GetByParentRequest
    {
      ParentId = canonical.Id,
      Caller = caller,
    })).Children.FirstOrDefault(marker => marker.Id != canonical.Id),
  "the probe part exists", TimeSpan.FromMinutes(2));
Console.WriteLine($"3. probe part {part.Id}");

await WaitStateAsync(map, part.Id, TestStates.Ok, caller);
Console.WriteLine("4. state TEST_SENSOR_OK");

Console.WriteLine("5. the palette's sources know the device");
var listed = await cfg.ListDevicesAsync(new ListDevicesRequest
{
  Kind = kind,
  Integration = integrationId,
});
if (!listed.Devices.Any(device => device.Id == deviceId))
  throw new InvalidOperationException("ListDevices does not return the device");

var kinds = await cfg.ListDeviceKindsAsync(new ListDeviceKindsRequest { Integration = integrationId });
var descriptor = kinds.Kinds.SingleOrDefault(candidate => candidate.Kind == kind);
if (descriptor is null || !descriptor.Placeable)
  throw new InvalidOperationException($"kind {kind} is not placeable");

var deviceNodes = await map.GetDeviceNodesAsync(new GetDeviceNodesRequest
{
  Keys = { new DeviceNodeKey { Kind = kind, DeviceId = deviceId } },
  Caller = caller,
});
var node = deviceNodes.Nodes.SingleOrDefault(candidate => candidate.DeviceId == deviceId);
if (node is null || !node.Found || node.NodeId != canonical.Id)
  throw new InvalidOperationException("GetDeviceNodes does not find the canonical node");

Console.WriteLine("6. placing the device in a space");
var space = await map.UpsertSpaceAsync(new Space
{
  Name = $"bench {deviceId:N}",
  Kind = SpaceKind.Map,
  RealCoordinates = true,
  View = new GeoBounds
  {
    SouthWest = new Coordinate { Lat = 38.5, Lon = -76.5 },
    NorthEast = new Coordinate { Lat = 38.6, Lon = -76.4 },
  },
});

var placement = new DevicePlacement
{
  DeviceId = deviceId,
  SpaceId = space.Id,
  Lat = 38.55,
  Lon = -76.45,
};
await map.UpsertDevicePlacementAsync(placement);

var placements = await map.ListDevicePlacementsAsync(new Empty());
var placed = placements.Placements.SingleOrDefault(candidate => candidate.DeviceId == deviceId);
if (placed is null)
  throw new InvalidOperationException("ListDevicePlacements does not return the placement");
if (placed.Kind != kind || placed.SpaceId != space.Id || string.IsNullOrEmpty(placed.NodeId))
  throw new InvalidOperationException("the placement names another kind, space or node");
if (placed.DeviceNodeId != canonical.Id)
  throw new InvalidOperationException("the placement's device node is not the canonical node");
if (placed.HasHeightM || placed.HasHeadingDeg || placed.HasHfovDeg || placed.HasRangeM)
  throw new InvalidOperationException("a test_sensor placement must have no camera geometry");

await map.RemoveDevicePlacementAsync(new DevicePlacementRequest
{
  DeviceId = deviceId,
  SpaceId = space.Id,
});

// A second placement stays until DeleteDevice, so the cascade is checked too.
await map.UpsertDevicePlacementAsync(placement);

Console.WriteLine("7. resolving the adapter route and executing set_value");
var route = await cfg.ResolveIntegrationRouteAsync(new IntegrationRouteRequest
{
  IntegrationId = integrationId,
  DeviceId = deviceId,
});
if (string.IsNullOrEmpty(route.AppId) || !route.Available)
  throw new InvalidOperationException($"no available adapter route for {deviceId}");

var adapter = new DeviceIntegration.DeviceIntegrationClient(
  DaprClient.CreateInvocationInvoker(route.AppId));

Console.WriteLine("8. executing set_value and repeating the same request id");
var first = await CommandAsync(adapter, integrationId, kind, deviceId, "bench-1", 10);
var repeated = await CommandAsync(adapter, integrationId, kind, deviceId, "bench-1", 600);
if (!first.Accepted || !repeated.Accepted || !first.Result.Equals(repeated.Result))
  throw new InvalidOperationException("a repeated request id did not return the first result");

await WaitStateAsync(map, part.Id, TestStates.Open, caller);
Console.WriteLine("9. state TEST_SENSOR_OPEN");

var alarmValue = await CommandAsync(adapter, integrationId, kind, deviceId, "bench-2", AlarmThreshold);
if (!alarmValue.Accepted)
  throw new InvalidOperationException($"set_value was refused: {alarmValue.Error}");

await WaitStateAsync(map, part.Id, TestStates.Alarm, caller);
await WaitAggregatedAsync(map, canonical.Id, caller);
Console.WriteLine("10. state TEST_SENSOR_ALARM aggregates onto the canonical node");

Console.WriteLine("11. deleting the device");
await cfg.DeleteDeviceAsync(new DeleteDeviceRequest { Id = deviceId });

await WaitUntilAsync(async () =>
{
  var markers = await map.GetByNameAsync(new GetByNameRequest { Name = name, Caller = caller });
  return markers.Markers.Count == 0;
}, "the device's subtree is removed", TimeSpan.FromMinutes(2));
var placementsAfterDelete = await map.ListDevicePlacementsAsync(new Empty());
if (placementsAfterDelete.Placements.Any(candidate => candidate.DeviceId == deviceId))
  throw new InvalidOperationException("the device deletion left a placement behind");
await map.RemoveSpaceAsync(new SpaceRequest { SpaceId = space.Id });
Console.WriteLine("12. the subtree and its placement are gone");

Console.WriteLine("device bench passed");
return 0;

static async Task<ExecuteCommandResponse> CommandAsync(
  DeviceIntegration.DeviceIntegrationClient adapter,
  string integrationId,
  string kind,
  string deviceId,
  string requestId,
  long value)
{
  var response = await adapter.ExecuteCommandAsync(new ExecuteCommandRequest
  {
    Device = new Vms.Integration.DeviceRef
    {
      DeviceId = deviceId,
      Kind = kind,
      Integration = integrationId,
    },
    CommandId = "set_value",
    RequestId = requestId,
    Params = new GStruct { Fields = { ["value"] = GValue.ForNumber(value) } },
  });
  return response;
}

static async Task WaitStateAsync(
  MapService.MapServiceClient map, string objectId, string state, Vms.Map.Caller caller) =>
  await WaitUntilAsync(async () =>
  {
    var answer = await map.GetStatesAsync(new GetStatesRequest
    {
      Ids = { objectId },
      Caller = caller,
    });
    return answer.States.Any(row => row.Id == objectId && row.States.Contains(state));
  }, $"object {objectId} reaches {state}", TimeSpan.FromMinutes(2));

static async Task WaitAggregatedAsync(
  MapService.MapServiceClient map, string objectId, Vms.Map.Caller caller) =>
  await WaitUntilAsync(async () =>
  {
    var answer = await map.GetAlarmedStatesAsync(new GetStatesRequest
    {
      Ids = { objectId },
      Caller = caller,
    });
    return answer.States.Any(row => row.Id == objectId && row.ChildrenAlarms > 0);
  }, $"object {objectId} aggregates its child's alarm", TimeSpan.FromMinutes(2));

static async Task<T> WaitValueAsync<T>(Func<Task<T>> probe, string what, TimeSpan timeout)
{
  var deadline = DateTime.UtcNow + timeout;
  while (DateTime.UtcNow < deadline)
  {
    try
    {
      var answer = await probe();
      if (answer is not null && !answer.Equals(default(T)))
        return answer;
    }
    catch (Exception)
    {
      // A sidecar or a service still starting; the next attempt is a second away.
    }

    await Task.Delay(TimeSpan.FromSeconds(1));
  }

  throw new TimeoutException($"timed out waiting for {what}");
}

static async Task WaitUntilAsync(Func<Task<bool>> probe, string what, TimeSpan timeout)
{
  var deadline = DateTime.UtcNow + timeout;
  while (DateTime.UtcNow < deadline)
  {
    try
    {
      if (await probe())
        return;
    }
    catch (Exception)
    {
      // The call itself can fail while a service is starting; try again.
    }

    await Task.Delay(TimeSpan.FromSeconds(1));
  }

  throw new TimeoutException($"timed out waiting for {what}");
}

static string Require(string name) =>
  Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");

static class TestStates
{
  public const string Ok = "TEST_SENSOR_OK";
  public const string Open = "TEST_SENSOR_OPEN";
  public const string Alarm = "TEST_SENSOR_ALARM";
}
