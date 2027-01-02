using Grpc.Core;
using Npgsql;
using Vms.Cfg;
using Vms.Reactions;

namespace VmsSingleton.Reactions;

/// <summary>
/// Context stamp of a reaction fact from the Node's local VmsCfg link membership. Fetched before
/// the database transaction opens; an unavailable or absent membership leaves the outbox row
/// unassigned locally rather than blocking the local reaction.
/// </summary>
public sealed class CfgReactionsSourceContextProvider(CfgService.CfgServiceClient cfg)
  : IReactionsSourceContextProvider
{
  public async Task<ReactionsSourceContext?> GetAsync(CancellationToken ct)
  {
    var state = await cfg.GetLinkMembershipAsync(
      new GetLinkMembershipRequest(), cancellationToken: ct);
    if (!state.Found || !state.Active || string.IsNullOrWhiteSpace(state.MembershipId))
      return null;
    ulong generation = 0;
    try
    {
      var generationReply = await cfg.GetNodeConfigGenerationAsync(
        new NodeConfigGenerationRequest { ServerId = state.MemberId }, cancellationToken: ct);
      generation = generationReply.Generation;
    }
    catch (RpcException)
    {
      // The config generation is a stamp only; a missing generation never blocks recording a fact.
    }
    return new ReactionsSourceContext(
      state.MembershipId,
      ReactionsOutbox.Producer,
      state.MemberId,
      state.AuthorityId,
      state.LinkId,
      state.LiveSessionNumber,
      generation);
  }
}

/// <summary>gRPC surface of the local reactions handler on a Node.</summary>
public sealed class ReactionsGrpcService(
  ReactionsStore store,
  IReactionsSourceContextProvider contextProvider,
  NodeArmingRuntime arming,
  ILogger<ReactionsGrpcService> logger)
  : ReactionsService.ReactionsServiceBase
{
  private async Task ApplyDueArmingAsync(CancellationToken ct)
  {
    // Arming boundaries that came due before this fact are applied before the fact is accepted,
    // so the condition is evaluated against the effective arming of its moment (plan 47e §2.1).
    try
    {
      await arming.EnsureDueAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Applying due arming boundaries before accepting a reaction failed");
    }
  }

  public override async Task<AcceptFactResponse> AcceptFact(
    AcceptFactRequest request, ServerCallContext context)
  {
    var ct = context.CancellationToken;
    await ApplyDueArmingAsync(ct);
    ReactionsSourceContext? source;
    try
    {
      source = await contextProvider.GetAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Reading the link membership context for a reaction fact failed");
      source = null;
    }
    try
    {
      return await store.AcceptFactAsync(request, source, ct);
    }
    catch (ArgumentException ex)
    {
      throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex) when (ex is NpgsqlException or IOException)
    {
      logger.LogWarning(ex, "Accepting reaction fact '{Key}' failed; the source retries it",
        request.DeliveryKey);
      throw new RpcException(new Status(StatusCode.Unavailable, "reactions ingress write failed"));
    }
  }

  public override async Task<AcceptRetentionOperationResponse> AcceptRetentionOperation(
    AcceptRetentionOperationRequest request, ServerCallContext context)
  {
    var ct = context.CancellationToken;
    await ApplyDueArmingAsync(ct);
    ReactionsSourceContext? source;
    try
    {
      source = await contextProvider.GetAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Reading the link membership context for a retention operation failed");
      source = null;
    }
    try
    {
      return await store.AcceptRetentionOperationAsync(request, source, ct);
    }
    catch (ArgumentException ex)
    {
      throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex) when (ex is NpgsqlException or IOException)
    {
      logger.LogWarning(ex,
        "Accepting ONVIF retention operation '{Key}' failed; the source retries it",
        request.DeliveryKey);
      throw new RpcException(new Status(StatusCode.Unavailable, "reactions ingress write failed"));
    }
  }

  public override async Task<Vms.Reactions.OperationStatus> CompleteOperation(
    CompleteOperationRequest request, ServerCallContext context)
  {
    try
    {
      var ok = await store.CompleteOperationAsync(
        request.DeliveryKey, request.Outcome, request.Detail, context.CancellationToken);
      return new Vms.Reactions.OperationStatus
      {
        Success = ok,
        Message = ok ? string.Empty : "operation was not found",
      };
    }
    catch (ArgumentException ex)
    {
      throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
    }
  }
}
