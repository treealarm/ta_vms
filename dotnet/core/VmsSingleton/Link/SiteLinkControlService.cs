using System.Security.Cryptography.X509Certificates;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Vms.Link;

namespace VmsSingleton.Link;

/// <summary>
/// Site side of the outbound control session. The Node opens a duplex OpenSession stream over
/// mTLS; every connection is checked against the active membership and pinned certificate, gets a
/// strictly higher session number and replaces the previous stream. A closed/replaced session
/// cancels its in-flight bound calls immediately.
/// </summary>
public sealed class SiteLinkControlService(
  LinkOptions options,
  LinkTlsMaterial material,
  ILinkMembership membership,
  SiteLinkState state,
  ILogger<SiteLinkControlService> logger) : LinkControl.LinkControlBase
{
  public const uint ProtocolVersion = 1;

  public override async Task OpenSession(
    IAsyncStreamReader<LinkFrame> requestStream,
    IServerStreamWriter<LinkFrame> responseStream,
    ServerCallContext context)
  {
    var cert = await context.GetHttpContext().Connection.GetClientCertificateAsync(context.CancellationToken)
      ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "client certificate is required"));

    SessionHello hello;
    using (var headCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken))
    {
      headCts.CancelAfter(options.CallTimeout);
      if (!await requestStream.MoveNext(headCts.Token))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "control stream closed before hello"));
      var first = requestStream.Current;
      if (first.BodyCase != LinkFrame.BodyOneofCase.Hello || first.Hello is null)
        throw new RpcException(new Status(StatusCode.InvalidArgument, "first control frame must be a hello"));
      hello = first.Hello;
    }

    if (hello.ProtocolMin == 0 || hello.ProtocolMax == 0 ||
        hello.ProtocolMin > ProtocolVersion || hello.ProtocolMax < ProtocolVersion)
      throw new RpcException(new Status(StatusCode.FailedPrecondition, "incompatible protocol versions"));
    if (string.IsNullOrWhiteSpace(hello.AuthorityId) ||
        string.IsNullOrWhiteSpace(hello.MemberId) ||
        string.IsNullOrWhiteSpace(hello.MembershipId) ||
        string.IsNullOrWhiteSpace(hello.LinkId))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "hello identifiers are incomplete"));

    var document = await membership.LoadAsync(context.CancellationToken);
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

    if (!LinkTlsMaterial.Validate(cert, material.Authority, client: true, member.CertSha256) ||
        !string.Equals(
          cert.GetNameInfo(X509NameType.SimpleName, false), member.Identity, StringComparison.Ordinal))
      throw new RpcException(new Status(StatusCode.Unauthenticated, "peer certificate does not match the member"));

    var sessionNumber = await membership.NextSessionNumberAsync(member.ServerId, member.MembershipId, context.CancellationToken);
    var sessionId = Guid.NewGuid().ToString("N");
    var session = new LinkSession(sessionId, sessionNumber, member.ServerId, member.MembershipId, member.LinkId);
    var previous = state.Replace(session);
    if (previous is not null)
      logger.LogWarning(
        "NodeLink session {PreviousSession} for '{ServerId}' replaced by {SessionNumber}",
        previous.SessionNumber, member.ServerId, sessionNumber);

    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, session.Token);
    var heartbeatMs = Math.Max(1, (int)options.HeartbeatInterval.TotalMilliseconds);
    long lastReceivedTick = Environment.TickCount64;
    Task? readTask = null;
    Task? writeTask = null;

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
        },
      }, linkedCts.Token);

      logger.LogInformation(
        "NodeLink session {SessionNumber} accepted for '{ServerId}' (membership {MembershipId})",
        sessionNumber, member.ServerId, member.MembershipId);

      readTask = Task.Run(async () =>
      {
        while (await requestStream.MoveNext(linkedCts.Token))
        {
          var frame = requestStream.Current;
          if (frame.BodyCase != LinkFrame.BodyOneofCase.Heartbeat || frame.Heartbeat is null)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "unexpected control frame"));
          Volatile.Write(ref lastReceivedTick, Environment.TickCount64);
        }
        throw new RpcException(new Status(StatusCode.Unavailable, "control stream closed"));
      });

      writeTask = Task.Run(async () =>
      {
        ulong sequence = 0;
        while (!linkedCts.IsCancellationRequested)
        {
          await Task.Delay(heartbeatMs, linkedCts.Token);
          if (Environment.TickCount64 - Volatile.Read(ref lastReceivedTick) > 3L * heartbeatMs)
            throw new RpcException(new Status(StatusCode.DeadlineExceeded, "node heartbeats are stale"));
          await responseStream.WriteAsync(new LinkFrame
          {
            Heartbeat = new Heartbeat
            {
              Sequence = ++sequence,
              SentAtUtc = Timestamp.FromDateTime(DateTime.UtcNow),
            },
          }, linkedCts.Token);
        }
      });

      var completed = await Task.WhenAny(readTask, writeTask);
      await completed;
    }
    catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
    {
      throw new RpcException(new Status(StatusCode.Aborted, "session replaced or closed"));
    }
    catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
    {
      throw;
    }
    finally
    {
      linkedCts.Cancel();
      if (readTask is not null || writeTask is not null)
      {
        try
        {
          await Task.WhenAll(readTask ?? Task.CompletedTask, writeTask ?? Task.CompletedTask);
        }
        catch (Exception)
        {
          // The reason is carried by the completed task that exited Task.WhenAny.
        }
      }
      state.Remove(member.ServerId, sessionId);
      session.Cancel();
    }
  }
}
