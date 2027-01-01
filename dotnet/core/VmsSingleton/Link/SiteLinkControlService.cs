using System.Security.Cryptography.X509Certificates;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Vms.Link;

namespace VmsSingleton.Link;

/// <summary>
/// Site side of the outbound control session. The Node opens a duplex OpenSession stream over
/// mTLS; every connection is checked against the active membership and pinned certificate, gets a
/// strictly higher session number within its membership epoch and replaces the previous stream.
/// A closed, revoked, expired or replaced session cancels its in-flight bound calls immediately.
/// </summary>
public sealed class SiteLinkControlService(
  LinkOptions options,
  LinkTlsMaterial material,
  ILinkMembership membership,
  ILinkConfigGeneration generation,
  SiteLinkState state,
  SiteLinkService linkService,
  SiteLinkAuthenticator authenticator,
  TimeProvider time,
  ILogger<SiteLinkControlService> logger,
  ILinkNodeConfigReportSink? reportSink = null,
  ILinkNodeConfigArtifactSource? artifactSource = null,
  SiteOutboundJournalGateway? journalGateway = null,
  SiteOutboundBarrierCoordinator? barrierCoordinator = null,
  SiteStateGateway? stateGateway = null,
  ILinkIntegrationObservationSink? integrationObservations = null) : LinkControl.LinkControlBase
{
  public const uint ProtocolVersion = 1;

  // The descriptor the Site fixed for each open session. Fetch serves only the artifact this
  // exact descriptor names; a session without a successful Prepare cannot start a download.
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LinkNodeConfigArtifactDescriptor>
    _preparedDescriptors = new(StringComparer.Ordinal);

  public override async Task OpenSession(
    IAsyncStreamReader<LinkFrame> requestStream,
    IServerStreamWriter<LinkFrame> responseStream,
    ServerCallContext context)
  {
    // The handshake timeout starts before reading hello and also bounds writing welcome.
    using var handshake = LinkCallBudget.Create(
      time.GetUtcNow().UtcDateTime + options.CallTimeout, time, context.CancellationToken);
    var handshakeToken = handshake.Token;

    var cert = await context.GetHttpContext().Connection.GetClientCertificateAsync(handshakeToken)
      ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "client certificate is required"));

    if (!await requestStream.MoveNext(handshakeToken))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "control stream closed before hello"));
    var first = requestStream.Current;
    if (first.BodyCase != LinkFrame.BodyOneofCase.Hello || first.Hello is null)
      throw new RpcException(new Status(StatusCode.InvalidArgument, "first control frame must be a hello"));
    var hello = first.Hello;

    if (string.IsNullOrWhiteSpace(hello.AuthorityId) ||
        string.IsNullOrWhiteSpace(hello.MemberId) ||
        string.IsNullOrWhiteSpace(hello.MembershipId) ||
        string.IsNullOrWhiteSpace(hello.LinkId))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "hello identifiers are incomplete"));

    var snapshot = await membership.LoadSnapshotAsync(handshakeToken);
    var document = snapshot.Document;
    if (!string.Equals(document.Site.Identity, options.Identity, StringComparison.Ordinal))
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition, "Site identity does not match the membership fixture"));
    if (!string.Equals(hello.AuthorityId, document.AuthorityId, StringComparison.Ordinal))
      throw new RpcException(new Status(StatusCode.PermissionDenied, "authority id does not match membership"));

    var member = document.Members.FirstOrDefault(m =>
      string.Equals(m.ServerId, hello.MemberId, StringComparison.Ordinal) &&
      string.Equals(m.MembershipId, hello.MembershipId, StringComparison.Ordinal) &&
      string.Equals(m.LinkId, hello.LinkId, StringComparison.Ordinal));
    if (member is null)
      throw new RpcException(new Status(StatusCode.PermissionDenied, "member is not in the membership fixture"));
    if (!member.Active)
      throw new RpcException(new Status(StatusCode.PermissionDenied, "member is not active"));

    if (!LinkTlsMaterial.TryValidate(cert, material.Authority, client: true, member.CertSha256, out var peerBounds) ||
        !string.Equals(
          cert.GetNameInfo(X509NameType.SimpleName, false), member.Identity, StringComparison.Ordinal))
      throw new RpcException(new Status(StatusCode.Unauthenticated, "peer certificate does not match the member"));

    if (hello.ProtocolMin == 0 || hello.ProtocolMax == 0 ||
        hello.ProtocolMin > ProtocolVersion || hello.ProtocolMax < ProtocolVersion)
    {
      var reason = $"incompatible protocol versions [{hello.ProtocolMin}, {hello.ProtocolMax}]";
      state.RecordIncompatible(member.ServerId, reason);
      throw new RpcException(new Status(StatusCode.FailedPrecondition, "incompatible protocol versions"));
    }
    var missingCapabilities = LinkRoutes.MissingCapabilities(hello.Capabilities);
    if (missingCapabilities.Count > 0)
    {
      var reason = $"missing capabilities: {string.Join(", ", missingCapabilities)}";
      state.RecordIncompatible(member.ServerId, reason);
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition, $"incompatible link capabilities: {reason}"));
    }

    var admission = LinkAdmission.Create(time, material.OwnBounds, peerBounds);
    if (admission.Check() != LinkAdmissionState.Valid)
      throw new RpcException(new Status(StatusCode.Unauthenticated, "peer admission window is not valid"));
    var binding = LinkBindings.ForSiteMember(options, document, member);

    // Read the Site's current declarative generation for this node. The value is diagnostic at
    // handshake and periodically: a failed read must not refuse the control transport.
    ulong authorityGeneration = 0;
    try
    {
      authorityGeneration = await generation.GetNodeGenerationAsync(member.ServerId, handshakeToken);
    }
    catch (OperationCanceledException) when (handshakeToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(
        ex, "Could not read config generation for '{ServerId}' at handshake", member.ServerId);
    }

    // Reserve the durable session number before publishing the session and before the welcome is
    // written: a reserved number is never reissued, even when the handshake dies before welcome.
    ulong sessionNumber;
    try
    {
      sessionNumber = await membership.NextSessionNumberAsync(
        document.AuthorityId, member.ServerId, member.MembershipId, member.LinkId, handshakeToken);
    }
    catch (OperationCanceledException) when (handshakeToken.IsCancellationRequested)
    {
      throw;
    }
    catch (RpcException ex)
    {
      throw new RpcException(new Status(
        StatusCode.Unavailable, $"link session number could not be reserved: {ex.Status.Detail}"));
    }
    catch (Exception ex)
    {
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition, $"link session number was refused: {ex.Message}"));
    }
    var sessionId = Guid.NewGuid().ToString("N");
    var session = new LinkSession(
      sessionId,
      sessionNumber,
      member.ServerId,
      member.MembershipId,
      member.LinkId,
      binding,
      admission,
      capabilities: hello.Capabilities.ToArray());
    var publication = state.TryPublish(session);
    if (!publication.Accepted)
    {
      session.Close(LinkCloseReason.Closed);
      logger.LogWarning(
        "NodeLink session {SessionNumber} for '{ServerId}' rejected: {Reason}",
        sessionNumber, member.ServerId, publication.RejectionReason);
      throw new RpcException(new Status(StatusCode.Aborted, "stale link session was superseded"));
    }
    if (publication.Previous is { } previous)
    {
      logger.LogWarning(
        "NodeLink session {PreviousSession} for '{ServerId}' replaced by {SessionNumber}",
        previous.SessionNumber, member.ServerId, sessionNumber);
      barrierCoordinator?.NotifyClosed(previous.MembershipId, previous.SessionNumber);
    }
    barrierCoordinator?.NotifyOpened(session);

    var revision = snapshot.Revision;
    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, session.Token);
    var heartbeatMs = Math.Max(1, (int)options.HeartbeatInterval.TotalMilliseconds);
    long[] lastReceivedTick = [time.GetTimestamp()];
    long[] latestAuthorityGeneration = [(long)authorityGeneration];
    long[] latestAppliedGeneration = [(long)hello.AppliedGeneration];
    state.RecordGeneration(
      member.ServerId, session, hello.AppliedGeneration, authorityGeneration);
    if (hello.NodeConfig is not null)
      await ReportNodeConfigAsync(member.ServerId, hello.NodeConfig, handshakeToken);
    if (hello.AppliedGeneration < authorityGeneration)
    {
      logger.LogWarning(
        "Node '{ServerId}' is behind the Site configuration: applied {Applied}, authority {Authority}",
        member.ServerId, hello.AppliedGeneration, authorityGeneration);
    }
    Task? readTask = null;
    Task? writeTask = null;
    Task? generationTask = null;
    Task<LinkCloseReason>? monitorTask = null;
    var closeReason = LinkCloseReason.None;

    try
    {
      await responseStream.WriteAsync(new LinkFrame
      {
        Welcome = new SessionWelcome
        {
          SessionId = sessionId,
          SessionNumber = sessionNumber,
          ProtocolVersion = ProtocolVersion,
          HeartbeatIntervalMs = (uint)heartbeatMs,
          AuthorityId = document.AuthorityId,
          MemberId = member.ServerId,
          MembershipId = member.MembershipId,
          LinkId = member.LinkId,
          Capabilities = { LinkRoutes.RequiredCapabilities },
          AuthorityGeneration = authorityGeneration,
        },
      }, handshakeToken);
      handshake.Dispose();

      logger.LogInformation(
        "NodeLink session {SessionNumber} accepted for '{ServerId}' (membership {MembershipId})",
        sessionNumber, member.ServerId, member.MembershipId);

      // Probe the reverse direction right after the welcome with a bounded typed operation; it
      // never blocks the control duplex and its result is recorded only for this session.
      _ = linkService.ProbeReverseAsync(member, session);

      readTask = Task.Run(async () =>
      {
        while (await requestStream.MoveNext(linkedCts.Token))
        {
          var frame = requestStream.Current;
          if (frame.BodyCase != LinkFrame.BodyOneofCase.Heartbeat || frame.Heartbeat is null)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "unexpected control frame"));
          Volatile.Write(ref lastReceivedTick[0], time.GetTimestamp());
          RecordClockSkew(member.ServerId, session, frame.Heartbeat);
          Volatile.Write(ref latestAppliedGeneration[0], (long)frame.Heartbeat.AppliedGeneration);
          state.RecordAppliedGeneration(
            member.ServerId, session, frame.Heartbeat.AppliedGeneration);
          if (frame.Heartbeat.NodeConfig is not null)
            await ReportNodeConfigAsync(
              member.ServerId, frame.Heartbeat.NodeConfig, linkedCts.Token);
        }
        throw new RpcException(new Status(StatusCode.Unavailable, "control stream closed"));
      });

      writeTask = Task.Run(async () =>
      {
        ulong sequence = 0;
        while (!linkedCts.IsCancellationRequested)
        {
          await Task.Delay(TimeSpan.FromMilliseconds(heartbeatMs), time, linkedCts.Token);
          await responseStream.WriteAsync(new LinkFrame
          {
            Heartbeat = new Heartbeat
            {
              Sequence = ++sequence,
              SentAtUtc = Timestamp.FromDateTime(time.GetUtcNow().UtcDateTime),
              AuthorityGeneration = (ulong)Volatile.Read(ref latestAuthorityGeneration[0]),
            },
          }, linkedCts.Token);
        }
      });

      generationTask = Task.Run(async () =>
      {
        var interval = options.GenerationCheckInterval > TimeSpan.Zero
          ? options.GenerationCheckInterval
          : TimeSpan.FromMinutes(1);
        while (!linkedCts.IsCancellationRequested)
        {
          await Task.Delay(interval, time, linkedCts.Token);
          try
          {
            var current = await generation.GetNodeGenerationAsync(member.ServerId, linkedCts.Token);
            Volatile.Write(ref latestAuthorityGeneration[0], (long)current);
            var applied = (ulong)Volatile.Read(ref latestAppliedGeneration[0]);
            state.RecordGeneration(member.ServerId, session, applied, current);
            if (applied < current)
            {
              logger.LogWarning(
                "Node '{ServerId}' is behind the Site configuration (periodic check): applied {Applied}, authority {Authority}",
                member.ServerId, applied, current);
            }
          }
          catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
          {
            break;
          }
          catch (Exception ex)
          {
            logger.LogWarning(
              ex, "Periodic config generation check failed for '{ServerId}'", member.ServerId);
          }
        }
      });

      monitorTask = MonitorSessionAsync(
        session, revision, heartbeatMs, () => Volatile.Read(ref lastReceivedTick[0]), linkedCts.Token);

      var completed = await Task.WhenAny(readTask, writeTask, monitorTask);
      if (completed == monitorTask)
      {
        closeReason = await monitorTask;
        if (closeReason == LinkCloseReason.Closed)
          closeReason = await RefineClosedReasonAsync(session);
        session.Close(closeReason);
        logger.LogWarning(
          "NodeLink session {SessionNumber} for '{ServerId}' closed: {Reason}",
          sessionNumber, member.ServerId, closeReason);
        throw LinkSession.ToRpcException(closeReason);
      }
      await completed;
    }
    catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
    {
      throw session.ClosedException();
    }
    catch (OperationCanceledException) when (handshake.Expired && !context.CancellationToken.IsCancellationRequested)
    {
      throw new RpcException(new Status(StatusCode.DeadlineExceeded, "link handshake timed out"));
    }
    catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
    {
      throw;
    }
    finally
    {
      linkedCts.Cancel();
      if (closeReason == LinkCloseReason.None)
      {
        if (session.IsClosed)
        {
          closeReason = session.CloseReason;
        }
        else
        {
          // The peer may close the stream first on the same expired admission; keep the
          // diagnostic reason accurate whichever side noticed it first.
          var admissionState = session.Admission?.Check() ?? LinkAdmissionState.Valid;
          closeReason = admissionState switch
          {
            LinkAdmissionState.Valid => LinkCloseReason.Closed,
            LinkAdmissionState.ClockRollback => LinkCloseReason.ClockRollback,
            _ => LinkCloseReason.Expired,
          };
          if (closeReason == LinkCloseReason.Closed)
            closeReason = await RefineClosedReasonAsync(session);
        }
      }
      await AwaitTasks(readTask, writeTask, generationTask, monitorTask);
      state.Remove(member.ServerId, sessionId, closeReason);
      session.Close(closeReason);
      barrierCoordinator?.NotifyClosed(session.MembershipId, session.SessionNumber);
      _preparedDescriptors.TryRemove(sessionId, out _);
    }
  }

  private ILinkNodeConfigArtifactSource RequireArtifactSource() =>
    artifactSource ?? throw new RpcException(new Status(
      StatusCode.Unavailable, "node config artifact source is not configured on this Site"));

  public override async Task<LinkNodeConfigArtifactDescriptor> PrepareNodeConfigArtifact(
    LinkNodeConfigArtifactRequest request, ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await authenticator.AuthenticateAsync(context, budget.Token);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var source = RequireArtifactSource();
    Vms.Cfg.NodeConfigArtifactDescriptor local;
    try
    {
      local = await source.PrepareAsync(admitted.Member.ServerId, lease.Token);
    }
    catch (Exception ex)
    {
      throw MapArtifactFailure(ex, admitted.Session, budget, context, "prepare");
    }
    var descriptor = NodeConfigArtifactRules.ToLink(local);
    try
    {
      NodeConfigArtifactRules.ValidateScope(
        descriptor, admitted.Document.AuthorityId, admitted.Member);
    }
    catch (NodeConfigArtifactInvalidException ex)
    {
      logger.LogWarning(
        ex, "Site VmsCfg prepared a node config artifact outside the scope of '{ServerId}'",
        admitted.Member.ServerId);
      throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
    }
    _preparedDescriptors[admitted.Session.SessionId] = descriptor;
    return descriptor;
  }

  public override async Task FetchNodeConfigArtifact(
    LinkNodeConfigArtifactFetchRequest request,
    IServerStreamWriter<LinkNodeConfigArtifactChunk> responseStream,
    ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await authenticator.AuthenticateAsync(context, budget.Token);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var descriptor = request.Artifact
      ?? throw new RpcException(new Status(StatusCode.InvalidArgument, "artifact descriptor is required"));
    if (!_preparedDescriptors.TryGetValue(admitted.Session.SessionId, out var prepared))
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition, "node config artifact must be prepared in this session first"));
    if (!NodeConfigArtifactRules.SameDescriptor(prepared, descriptor))
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition, "node config artifact descriptor does not match the prepared artifact"));
    var source = RequireArtifactSource();
    ulong transferred = 0;
    try
    {
      await using var stream = source.FetchAsync(
          prepared.AuthorityId, prepared.MembershipId, admitted.Member.ServerId,
          prepared.Generation, lease.Token)
        .GetAsyncEnumerator(lease.Token);
      while (await stream.MoveNextAsync())
      {
        var chunk = stream.Current;
        var part = new LinkNodeConfigArtifactChunk
        {
          Data = chunk.Data,
          Offset = chunk.Offset,
          TotalLength = chunk.TotalLength,
        };
        NodeConfigArtifactRules.ValidateChunk(part, transferred, prepared.CiphertextLength);
        await responseStream.WriteAsync(part, lease.Token);
        transferred += (ulong)part.Data.Length;
      }
      if (transferred != prepared.CiphertextLength)
        throw new RpcException(new Status(
          StatusCode.Aborted, "node config artifact stream ended before its declared length"));
    }
    catch (Exception ex)
    {
      throw MapArtifactFailure(ex, admitted.Session, budget, context, "fetch");
    }
  }

  public override async Task<LinkOutboundBatchResponse> DeliverOutboundBatch(
    LinkOutboundBatchRequest request, ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await authenticator.AuthenticateAsync(context, budget.Token);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var gateway = journalGateway ?? throw new RpcException(new Status(
      StatusCode.FailedPrecondition, "journal transfer is not configured on this Site"));
    try
    {
      var ack = await gateway.DeliverAsync(
        admitted, request.Batch.ToByteArray(), deadline, lease.Token);
      return new LinkOutboundBatchResponse { Ack = Google.Protobuf.ByteString.CopyFrom(ack) };
    }
    catch (Exception ex)
    {
      throw MapJournalFailure(ex, admitted.Session, budget, context, "deliver");
    }
  }

  public override async Task<LinkOutboundStreamStateResponse> GetOutboundStreamState(
    LinkOutboundStreamStateRequest request, ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await authenticator.AuthenticateAsync(context, budget.Token);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var gateway = journalGateway ?? throw new RpcException(new Status(
      StatusCode.FailedPrecondition, "journal transfer is not configured on this Site"));
    if (request.Stream is null)
      throw new RpcException(new Status(StatusCode.InvalidArgument, "stream reference is required"));
    try
    {
      return await gateway.GetStreamStateAsync(
        admitted, request.Stream, deadline, lease.Token);
    }
    catch (Exception ex)
    {
      throw MapJournalFailure(ex, admitted.Session, budget, context, "stream state");
    }
  }

  public override async Task<LinkStateResponse> DeliverState(
    LinkStateRequest request, ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await authenticator.AuthenticateAsync(context, budget.Token);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var gateway = stateGateway ?? throw new RpcException(new Status(
      StatusCode.FailedPrecondition, "state transfer is not configured on this Site"));
    try
    {
      var status = await gateway.DeliverAsync(
        admitted, request.Transfer.ToByteArray(), deadline, lease.Token);
      return new LinkStateResponse { Status = Google.Protobuf.ByteString.CopyFrom(status) };
    }
    catch (Exception ex)
    {
      throw MapJournalFailure(ex, admitted.Session, budget, context, "state");
    }
  }

  public override async Task<LinkOperationStatus> ReportIntegrationObservations(
    LinkIntegrationObservationBatch request, ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await authenticator.AuthenticateAsync(context, budget.Token);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var sink = integrationObservations ?? throw new RpcException(new Status(
      StatusCode.FailedPrecondition, "integration observations are not configured on this Site"));
    try
    {
      await sink.ReportAsync(
        admitted.Member.ServerId, request.Observations.ToList(), lease.Token);
      return new LinkOperationStatus { Success = true, Message = "recorded" };
    }
    catch (Exception ex)
    {
      throw MapJournalFailure(
        ex, admitted.Session, budget, context, "integration observations");
    }
  }

  private RpcException MapJournalFailure(
    Exception ex, LinkSession session, LinkCallBudget budget, ServerCallContext context, string operation)
  {
    if (ex is RpcException rpc)
      return new RpcException(new Status(rpc.StatusCode, rpc.Status.Detail));
    if (ex is OperationCanceledException)
    {
      if (session.IsClosed)
        return session.ClosedException();
      if (budget.Expired)
        return new RpcException(new Status(StatusCode.DeadlineExceeded, "link call deadline exceeded"));
      return new RpcException(new Status(
        StatusCode.Cancelled,
        context.CancellationToken.IsCancellationRequested ? "call cancelled" : "link session closed"));
    }
    logger.LogWarning(
      ex, "Site outbound journal {Operation} for '{ServerId}' failed", operation, session.ServerId);
    return new RpcException(new Status(StatusCode.Unavailable, $"outbound journal {operation} failed"));
  }

  private RpcException MapArtifactFailure(
    Exception ex, LinkSession session, LinkCallBudget budget, ServerCallContext context, string operation)
  {
    if (ex is RpcException rpc)
      return new RpcException(new Status(rpc.StatusCode, rpc.Status.Detail), LinkCallHelper.FilterTrailers(rpc.Trailers));
    if (ex is NodeConfigArtifactInvalidException or NodeConfigArtifactStagingLimitException)
      return new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
    if (ex is OperationCanceledException)
    {
      if (session.IsClosed)
        return session.ClosedException();
      if (budget.Expired)
        return new RpcException(new Status(StatusCode.DeadlineExceeded, "link call deadline exceeded"));
      return new RpcException(new Status(
        StatusCode.Cancelled, context.CancellationToken.IsCancellationRequested ? "call cancelled" : "link session closed"));
    }
    logger.LogWarning(
      ex, "Site node config artifact {Operation} for '{ServerId}' failed", operation, session.ServerId);
    return new RpcException(new Status(StatusCode.Unavailable, $"node config artifact {operation} failed"));
  }

  private async Task ReportNodeConfigAsync(
    string serverId, Vms.Link.NodeConfigExecutionState state, CancellationToken ct)
  {
    if (reportSink is null)
      return;
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeout.CancelAfter(TimeSpan.FromSeconds(5));
    try
    {
      await reportSink.ReportAsync(
        serverId, NodeConfigExecutionReport.FromProto(state), timeout.Token);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      // The link session must not break because the Site's UI observation could not be stored;
      // the next heartbeat sends the whole snapshot again.
      logger.LogWarning(
        ex, "Recording node configuration state for '{ServerId}' failed", serverId);
    }
  }

  private async Task<LinkCloseReason> MonitorSessionAsync(
    LinkSession session,
    string revision,
    int heartbeatMs,
    Func<long> readLastReceivedTick,
    CancellationToken token)
  {
    Task<LinkMembershipSnapshot>? changeTask = null;
    try
    {
      while (!token.IsCancellationRequested)
      {
        var admissionState = session.Admission!.Check();
        if (admissionState != LinkAdmissionState.Valid)
          return admissionState == LinkAdmissionState.ClockRollback
            ? LinkCloseReason.ClockRollback
            : LinkCloseReason.Expired;

        var staleAfter = TimeSpan.FromMilliseconds(3L * heartbeatMs);
        if (time.GetElapsedTime(readLastReceivedTick()) > staleAfter)
          return LinkCloseReason.HeartbeatStale;

        var delay = TimeSpan.FromMilliseconds(heartbeatMs);
        var remaining = session.Admission.Remaining();
        if (remaining < delay)
          delay = remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1);

        changeTask ??= membership.WaitForChangeAsync(revision, token);
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var delayTask = Task.Delay(delay, time, waitCts.Token);
        var completed = await Task.WhenAny(delayTask, changeTask);
        if (completed == changeTask)
        {
          LinkMembershipSnapshot snapshot;
          try
          {
            snapshot = await changeTask;
          }
          catch (OperationCanceledException) when (token.IsCancellationRequested)
          {
            return LinkCloseReason.Closed;
          }
          catch (Exception ex)
          {
            logger.LogError(ex, "Link membership snapshot could not be read; closing session");
            return LinkCloseReason.MembershipInvalid;
          }
          changeTask = null;
          revision = snapshot.Revision;
          var reason = ValidateMembershipChange(snapshot.Document, session);
          if (reason != LinkCloseReason.None)
            return reason;
        }
        else
        {
          waitCts.Cancel();
          try { await delayTask; }
          catch (OperationCanceledException) when (waitCts.IsCancellationRequested && !token.IsCancellationRequested)
          {
          }
        }
      }
      return LinkCloseReason.Closed;
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested)
    {
      return LinkCloseReason.Closed;
    }
  }

  /// <summary>
  /// The peer may close the stream right after the membership changed or was revoked, before
  /// this side's monitor notices. Re-read the validated snapshot so the recorded reason is the
  /// membership change rather than a generic Closed.
  /// </summary>
  private async Task<LinkCloseReason> RefineClosedReasonAsync(LinkSession session)
  {
    try
    {
      var finalSnapshot = await membership.LoadSnapshotAsync(CancellationToken.None);
      var membershipReason = ValidateMembershipChange(finalSnapshot.Document, session);
      return membershipReason != LinkCloseReason.None ? membershipReason : LinkCloseReason.Closed;
    }
    catch (Exception)
    {
      return LinkCloseReason.MembershipInvalid;
    }
  }

  private LinkCloseReason ValidateMembershipChange(LinkMembershipDocument document, LinkSession session)
  {
    if (!string.Equals(document.Site.Identity, options.Identity, StringComparison.Ordinal))
      return LinkCloseReason.MembershipInvalid;
    var member = document.FindByServerId(session.ServerId);
    if (member is null || !member.Active)
      return LinkCloseReason.Revoked;
    var binding = LinkBindings.ForSiteMember(options, document, member);
    if (!string.Equals(binding, session.Binding, StringComparison.Ordinal))
      return LinkCloseReason.BindingChanged;
    return LinkCloseReason.None;
  }

  private void RecordClockSkew(string serverId, LinkSession session, Heartbeat heartbeat)
  {
    if (heartbeat.SentAtUtc is null)
      return;
    var skew = time.GetUtcNow() - heartbeat.SentAtUtc.ToDateTimeOffset();
    state.RecordClockSkew(serverId, session, skew);
  }

  private static async Task AwaitTasks(
    Task? readTask, Task? writeTask, Task? generationTask, Task<LinkCloseReason>? monitorTask)
  {
    var tasks = new List<Task>();
    if (readTask is not null) tasks.Add(readTask);
    if (writeTask is not null) tasks.Add(writeTask);
    if (generationTask is not null) tasks.Add(generationTask);
    if (monitorTask is not null) tasks.Add(monitorTask);
    if (tasks.Count == 0)
      return;
    try
    {
      await Task.WhenAll(tasks);
    }
    catch (Exception)
    {
      // The reason is carried by the completed task that exited Task.WhenAny.
    }
  }
}
