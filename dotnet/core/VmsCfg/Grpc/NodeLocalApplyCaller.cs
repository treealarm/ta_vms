using System.Net;
using Grpc.Core;

namespace VmsCfg;

/// <summary>Expected local caller of the Node-only configuration apply RPC: the VmsSingleton of
/// the same Node contour. Configuration is supplied by the Node's Program.cs from the rendered
/// environment and never guessed here.</summary>
public sealed record NodeLocalApplyCaller(string SingletonAppId);

/// <summary>Guards the local apply RPC: only the local VmsSingleton on loopback may stream an
/// artifact into this Node's VmsCfg.</summary>
public static class NodeLocalApplyCallerGuard
{
  public static void Ensure(NodeLocalApplyCaller? policy, ServerCallContext context)
  {
    var expected = policy?.SingletonAppId;
    if (string.IsNullOrWhiteSpace(expected))
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition,
        "local VmsSingleton caller is not configured for node configuration apply"));
    var caller = IntegrationCaller.FromContext(context);
    if (!string.Equals(caller, expected, StringComparison.Ordinal))
      throw new RpcException(new Status(
        StatusCode.PermissionDenied,
        $"node configuration apply is allowed only for the local VmsSingleton, not '{caller}'"));
    if (!IsLoopbackPeer(context.Peer))
      throw new RpcException(new Status(
        StatusCode.PermissionDenied,
        "node configuration apply is allowed only from the local host"));
  }

  internal static bool IsLoopbackPeer(string? peer)
  {
    if (string.IsNullOrWhiteSpace(peer))
      return false;
    var separator = peer.IndexOf(':');
    if (separator < 0)
      return false;
    var endpoint = peer[(separator + 1)..];
    string host;
    if (endpoint.StartsWith('['))
    {
      var close = endpoint.IndexOf(']');
      if (close < 0)
        return false;
      host = endpoint[1..close];
    }
    else
    {
      var colon = endpoint.LastIndexOf(':');
      host = colon >= 0 ? endpoint[..colon] : endpoint;
    }
    return IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
  }
}
