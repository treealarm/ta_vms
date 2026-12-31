using Grpc.Core;
using Vms.Link;
using VmsLog;

namespace VmsSingleton.Link;

/// <summary>
/// Node side of the node configuration artifact transfer: asks the Site for the descriptor over
/// the active mTLS session, streams the ciphertext into a staging buffer bounded by the staging
/// limit (checked before allocation) and publishes only a complete, contiguous assembly. A broken
/// or superseded transfer discards its partial buffer; a version that disappeared between Prepare
/// and Fetch starts again from Prepare. Nothing here writes to the Node database.
/// </summary>
public sealed class NodeConfigArtifactReceiver(
  LinkOptions options,
  NodeConfigArtifactStaging staging,
  TimeProvider time,
  ILogger<NodeConfigArtifactReceiver> logger)
{
  public const int MaxAttempts = 3;
  private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(25);

  private enum DownloadOutcome
  {
    Completed,
    Reprepare,
  }

  public NodeConfigArtifactStaging Staging { get; } = staging;

  public async Task<bool> TryDownloadAsync(
    LinkControl.LinkControlClient client,
    LinkMember self,
    string authorityId,
    LinkSession session,
    CancellationToken ct)
  {
    for (var attempt = 1; attempt <= MaxAttempts; attempt++)
    {
      if (ct.IsCancellationRequested || session.IsClosed)
        return false;
      try
      {
        if (await DownloadOnceAsync(client, self, authorityId, session, ct) == DownloadOutcome.Completed)
          return true;
        continue;
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested || session.IsClosed)
      {
        return false;
      }
      catch (Exception ex) when (ex is NodeConfigArtifactInvalidException or NodeConfigArtifactStagingLimitException)
      {
        logger.LogWarning(ex, "Node config artifact for '{ServerId}' was refused", self.ServerId);
        return false;
      }
      catch (Exception ex)
      {
        if (ct.IsCancellationRequested || session.IsClosed)
          return false;
        if (ex is RpcException { StatusCode: StatusCode.Cancelled } && session.IsClosed)
          return false;
        logger.LogWarning(
          ex, "Node config artifact download for '{ServerId}' failed (attempt {Attempt}/{MaxAttempts})",
          self.ServerId, attempt, MaxAttempts);
        if (attempt == MaxAttempts)
          return false;
        try
        {
          await Task.Delay(RetryDelay, time, ct);
        }
        catch (OperationCanceledException)
        {
          return false;
        }
      }
    }
    return false;
  }

  private async Task<DownloadOutcome> DownloadOnceAsync(
    LinkControl.LinkControlClient client,
    LinkMember self,
    string authorityId,
    LinkSession session,
    CancellationToken ct)
  {
    var deadline = LinkCallHelper.ComputeDeadline((DateTime?)null, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, ct);
    var token = budget.Token;
    var headers = LinkInvocation.BuildCrossContourMetadata(null, self.ServerId, session.SessionId);

    var descriptor = await client.PrepareNodeConfigArtifactAsync(
      new LinkNodeConfigArtifactRequest(), headers, deadline, token);
    // Scope and staging limit are checked before any staging bytes are reserved or a buffer is
    // allocated.
    NodeConfigArtifactRules.ValidateDescriptor(descriptor, authorityId, self, Staging.CapacityBytes);

    using var reservation = Staging.Reserve(checked((long)descriptor.CiphertextLength));
    var buffer = new byte[(int)descriptor.CiphertextLength];
    ulong received = 0;
    var anyChunk = false;
    using var call = client.FetchNodeConfigArtifact(
      new LinkNodeConfigArtifactFetchRequest { Artifact = descriptor },
      headers, deadline, token);
    try
    {
      while (await call.ResponseStream.MoveNext(token))
      {
        var chunk = call.ResponseStream.Current;
        NodeConfigArtifactRules.ValidateChunk(chunk, received, descriptor.CiphertextLength);
        NodeConfigArtifactRules.CopyChunk(chunk, buffer, received);
        received += (ulong)chunk.Data.Length;
        anyChunk = true;
      }
    }
    catch (RpcException ex) when (!anyChunk &&
      ex.StatusCode is StatusCode.NotFound or StatusCode.FailedPrecondition)
    {
      // The prepared version disappeared or the Site fixed another descriptor: start again from
      // Prepare; the partial buffer and its reservation are discarded with this attempt.
      return DownloadOutcome.Reprepare;
    }
    if (received != descriptor.CiphertextLength)
      throw new NodeConfigArtifactInvalidException(
        $"node config artifact stream ended at {received} of {descriptor.CiphertextLength} bytes");
    Staging.Complete(descriptor, buffer);
    return DownloadOutcome.Completed;
  }
}
