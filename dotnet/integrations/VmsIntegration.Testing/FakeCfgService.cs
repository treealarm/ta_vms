using System.Collections.Concurrent;
using Grpc.Core;
using Vms.Cfg;

namespace VmsIntegration.Testing;

// An in-memory CfgService for contract tests: it records what the SDK sent and can answer with a
// failure for the next call, which is how retry and re-registration are provoked.
public sealed class FakeCfgService : CfgService.CfgServiceBase
{
  public ConcurrentQueue<RegisterIntegrationRequest> Registrations { get; } = new();
  public ConcurrentQueue<IntegrationHeartbeat> Heartbeats { get; } = new();
  private int _listDevicesCalls;

  /// <summary>How many times the SDK called ListDevices, including failed attempts.</summary>
  public int ListDevicesCalls => Volatile.Read(ref _listDevicesCalls);

  /// <summary>The registry's devices, by id, as the SDK reads them through the ordinary client.</summary>
  public ConcurrentDictionary<string, Device> Devices { get; } = new(StringComparer.Ordinal);

  /// <summary>The instance each device is assigned to; no entry means unassigned.</summary>
  public ConcurrentDictionary<string, string> Assignments { get; } = new(StringComparer.Ordinal);
  public ListDeviceKindsResponse Kinds { get; } = new();

  // Dequeued one per call; an empty queue answers success.
  public ConcurrentQueue<StatusCode> RegistrationFailures { get; } = new();
  /// <summary>When set, every registration fails with this status (an unavailable registry).</summary>
  public StatusCode? RegistrationUnavailable { get; set; }
  public ConcurrentQueue<StatusCode> HeartbeatFailures { get; } = new();
  public ConcurrentQueue<StatusCode> ListDeviceFailures { get; } = new();
  public ConcurrentQueue<StatusCode> InstanceConfigFailures { get; } = new();

  /// <summary>Instance configurations by app id; no entry answers NOT_FOUND.</summary>
  public ConcurrentDictionary<string, string> InstanceConfigs { get; } = new(StringComparer.Ordinal);

  public override Task<GetIntegrationInstanceConfigResponse> GetIntegrationInstanceConfig(
    GetIntegrationInstanceConfigRequest request,
    ServerCallContext context)
  {
    if (InstanceConfigFailures.TryDequeue(out var status))
      throw new RpcException(new Status(status, "fake config failure"));

    if (!InstanceConfigs.TryGetValue(request.AppId, out var json))
      throw new RpcException(new Status(StatusCode.NotFound, "no definition"));

    return Task.FromResult(new GetIntegrationInstanceConfigResponse { ConfigJson = json });
  }

  public override Task<OperationStatus> RegisterIntegration(
    RegisterIntegrationRequest request,
    ServerCallContext context)
  {
    Registrations.Enqueue(request);
    if (RegistrationUnavailable is { } status)
      throw new RpcException(new Status(status, "fake registration unavailable"));
    return FailOrSucceed(RegistrationFailures, "registration");
  }

  public override Task<OperationStatus> Heartbeat(
    IntegrationHeartbeat request,
    ServerCallContext context)
  {
    Heartbeats.Enqueue(request);
    return FailOrSucceed(HeartbeatFailures, "heartbeat");
  }

  public override Task<ListDevicesResponse> ListDevices(
    ListDevicesRequest request,
    ServerCallContext context)
  {
    Interlocked.Increment(ref _listDevicesCalls);
    if (ListDeviceFailures.TryDequeue(out var status))
      throw new RpcException(new Status(status, "fake ListDevices failure"));

    var response = new ListDevicesResponse();
    response.Devices.AddRange(Devices.Values
      .Select(device => device.Summary)
      .Where(summary => string.IsNullOrEmpty(request.Kind) || summary.Kind == request.Kind)
      .Where(summary =>
        string.IsNullOrEmpty(request.Integration) || summary.Integration == request.Integration)
      .Where(summary => string.IsNullOrEmpty(request.InstanceAppId)
        || (Assignments.TryGetValue(summary.Id, out var instance)
            && string.Equals(instance, request.InstanceAppId, StringComparison.Ordinal)))
      .OrderBy(summary => summary.Id, StringComparer.Ordinal));
    return Task.FromResult(response);
  }

  public override Task<GetDeviceResponse> GetDevice(
    GetDeviceRequest request,
    ServerCallContext context) =>
    Task.FromResult(Devices.TryGetValue(request.Id, out var device)
      ? new GetDeviceResponse { Found = true, Device = device }
      : new GetDeviceResponse { Found = false });

  public override Task<ListDeviceKindsResponse> ListDeviceKinds(
    ListDeviceKindsRequest request,
    ServerCallContext context) =>
    Task.FromResult(Kinds);

  public override Task<IntegrationRoute> ResolveIntegrationRoute(
    IntegrationRouteRequest request,
    ServerCallContext context) =>
    Task.FromResult(new IntegrationRoute
    {
      IntegrationId = request.IntegrationId,
      AppId = request.DeviceId == string.Empty ? string.Empty : "vmstestsensor",
      Available = request.DeviceId != string.Empty,
    });

  private static Task<OperationStatus> FailOrSucceed(
    ConcurrentQueue<StatusCode> failures,
    string what)
  {
    if (failures.TryDequeue(out var status))
    {
      throw new RpcException(new Status(status, $"fake {what} failure"));
    }

    return Task.FromResult(new OperationStatus { Success = true });
  }
}
