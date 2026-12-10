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

  // Dequeued one per call; an empty queue answers success.
  public ConcurrentQueue<StatusCode> RegistrationFailures { get; } = new();
  public ConcurrentQueue<StatusCode> HeartbeatFailures { get; } = new();

  public override Task<OperationStatus> RegisterIntegration(
    RegisterIntegrationRequest request,
    ServerCallContext context)
  {
    Registrations.Enqueue(request);
    return FailOrSucceed(RegistrationFailures, "registration");
  }

  public override Task<OperationStatus> Heartbeat(
    IntegrationHeartbeat request,
    ServerCallContext context)
  {
    Heartbeats.Enqueue(request);
    return FailOrSucceed(HeartbeatFailures, "heartbeat");
  }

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
