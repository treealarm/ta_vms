using Grpc.Core;
using Vms.Live;
using VmsLog;
using VmsSingleton.Live;

namespace VmsSingleton.Link;

/// <summary>
/// Node side of owner-side WHEP session control. It authenticates the Site's link session and
/// scope, then runs the in-process live-session executor — no Dapr hop back to itself and no Site
/// supplied path, origin or credentials. The executor reads the Node's local VmsCfg.
/// </summary>
public sealed class NodeLinkLiveGateway(
  LinkOptions options,
  NodeLinkAuthenticator authenticator,
  ILiveSessionExecutor executor,
  TimeProvider time)
  : LiveSessionService.LiveSessionServiceBase
{
  private async Task<T> RunAsync<T>(
    ServerCallContext context,
    Func<LinkMember, CancellationToken, Task<T>> body)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var authenticated = await authenticator.AuthenticateAsync(context, budget.Token);
    if (!authenticated.Self.Services.TryGetValue(ServiceKinds.Live, out var configured) ||
        string.IsNullOrWhiteSpace(configured))
      throw new RpcException(new Status(
        StatusCode.PermissionDenied,
        "live session service is not declared by this node's membership"));
    using var lease = authenticated.Session.RegisterCall(budget.Token);
    try
    {
      return await body(authenticated.Self, lease.Token);
    }
    catch (RpcException ex)
    {
      throw LinkCallHelper.MapFailure(ex, context.CancellationToken, lease, budget);
    }
    catch (Exception ex)
    {
      throw LinkCallHelper.MapFailure(ex, context.CancellationToken, lease, budget);
    }
  }

  public override Task<LiveOpenResponse> OpenSession(LiveOpenRequest request, ServerCallContext context) =>
    RunAsync(context, (member, ct) =>
    {
      LinkScopeFilter.ValidateRequest(request, member.Scope);
      return executor.OpenAsync(request, ct);
    });

  public override Task<LiveSessionStatus> RenewSession(LiveSessionRef request, ServerCallContext context) =>
    RunAsync(context, (member, ct) =>
    {
      ValidateRef(request, member.Scope);
      return executor.RenewAsync(request, ct);
    });

  public override Task<LiveSessionStatus> CloseSession(LiveSessionRef request, ServerCallContext context) =>
    RunAsync(context, (member, ct) =>
    {
      ValidateRef(request, member.Scope);
      return executor.CloseAsync(request, ct);
    });

  private static void ValidateRef(LiveSessionRef request, LinkMembershipScope scope)
  {
    if (string.IsNullOrWhiteSpace(request.CameraId))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "camera id is required"));
    LinkScopeFilter.ValidateRequest(request, scope);
  }
}
