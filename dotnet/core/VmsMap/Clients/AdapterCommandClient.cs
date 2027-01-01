using VmsLog;
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Dapr.Client;
using Grpc.Core;
using Vms.Integration;

namespace VmsMap.Clients
{
  /// <summary>One adapter's ExecuteCommand, reached through its Dapr app id.</summary>
  public interface IAdapterCommandClient
  {
    /// <param name="timeout">The command's own timeout; the transport deadline adds a margin.</param>
    Task<ExecuteCommandResponse> ExecuteAsync(
      string appId, ExecuteCommandRequest request, TimeSpan timeout, CancellationToken ct,
      string? serverId = null);
  }

  public sealed class DaprAdapterCommandClient(IServiceInvokerFactory invokers) : IAdapterCommandClient
  {
    // The adapter is given the command's own timeout; the Dapr deadline is a little longer so the
    // adapter's answer wins the race instead of the transport cutting it off.
    private static readonly TimeSpan TransportMargin = TimeSpan.FromSeconds(5);

    // One client per explicit target, kept for the process lifetime: the factory owns the cache
    // and the target includes the contour, member and app id.
    private readonly ConcurrentDictionary<string, DeviceIntegration.DeviceIntegrationClient> _clients =
      new();

    public Task<ExecuteCommandResponse> ExecuteAsync(
      string appId, ExecuteCommandRequest request, TimeSpan timeout, CancellationToken ct,
      string? serverId = null) =>
      _clients.GetOrAdd(appId + "\n" + serverId, _ =>
          new DeviceIntegration.DeviceIntegrationClient(
            invokers.Get(ServiceTarget.Node(ServiceKinds.Integration, appId, serverId))))
        .ExecuteCommandAsync(
          request,
          new CallOptions(
            deadline: DateTime.UtcNow.Add(timeout + TransportMargin),
            cancellationToken: ct))
        .ResponseAsync;
  }
}
