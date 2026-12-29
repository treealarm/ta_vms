using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using Vms.Link;

namespace VmsSingleton.Link;

/// <summary>
/// Node side outbound control session: opens one duplex stream to the Site link entry, follows
/// heartbeats, reconnects with bounded jittered backoff and never lets an unavailable Site stop
/// the local host or its timers.
/// </summary>
public sealed class NodeLinkSessionWorker(
  LinkOptions options,
  LinkTlsMaterial material,
  ILinkMembership membership,
  NodeLinkState state,
  ILogger<NodeLinkSessionWorker> logger) : BackgroundService
{
  private uint _connectionNumber;

  public override async Task StartAsync(CancellationToken cancellationToken)
  {
    // Local configuration/membership absence is a mandatory startup error naming the problem.
    var document = await membership.LoadAsync(cancellationToken);
    var self = document.FindByIdentity(options.Identity)
      ?? throw new InvalidOperationException(
        $"Link identity '{options.Identity}' is not present in membership fixture '{options.MembershipPath}'");
    if (!self.Active)
      throw new InvalidOperationException(
        $"Link member '{self.ServerId}' is not active in membership fixture '{options.MembershipPath}'");
    await base.StartAsync(cancellationToken);
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    var attempt = 0;
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        var document = await membership.LoadAsync(stoppingToken);
        var self = document.FindByIdentity(options.Identity)
          ?? throw new InvalidOperationException("link identity is absent from the membership fixture");
        if (!self.Active)
          throw new InvalidOperationException("link membership is not active");

        var http = LinkTlsMaterial.CreateHttpClient(
          document.Site.LinkAddress, document.Site.CertSha256, material.Certificate, material.Authority);
        using var channel = GrpcChannel.ForAddress(document.Site.LinkAddress, new GrpcChannelOptions
        {
          HttpClient = http,
          DisposeHttpClient = true,
        });
        var client = new LinkControl.LinkControlClient(channel);
        using var call = client.OpenSession(cancellationToken: stoppingToken);

        await call.RequestStream.WriteAsync(new LinkFrame
        {
          Hello = new SessionHello
          {
            AuthorityId = document.AuthorityId,
            MemberId = self.ServerId,
            MembershipId = self.MembershipId,
            LinkId = self.LinkId,
            ProtocolMin = SiteLinkControlService.ProtocolVersion,
            ProtocolMax = SiteLinkControlService.ProtocolVersion,
            Capabilities = { "fs" },
            AppliedGeneration = 0,
            AppliedHash = "",
            ConnectionNumber = ++_connectionNumber,
          },
        }, stoppingToken);

        using var welcomeCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        welcomeCts.CancelAfter(options.CallTimeout);
        if (!await call.ResponseStream.MoveNext(welcomeCts.Token))
          throw new RpcException(new Status(StatusCode.Unavailable, "site closed control stream before welcome"));
        var first = call.ResponseStream.Current;
        if (first.BodyCase != LinkFrame.BodyOneofCase.Welcome || first.Welcome is null)
          throw new InvalidOperationException("site did not send a session welcome");
        var welcome = first.Welcome;
        if (welcome.ProtocolVersion != SiteLinkControlService.ProtocolVersion ||
            !string.Equals(welcome.AuthorityId, document.AuthorityId, StringComparison.Ordinal) ||
            !string.Equals(welcome.MemberId, self.ServerId, StringComparison.Ordinal) ||
            !string.Equals(welcome.MembershipId, self.MembershipId, StringComparison.Ordinal) ||
            !string.Equals(welcome.LinkId, self.LinkId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(welcome.SessionId) || welcome.SessionNumber == 0)
          throw new InvalidOperationException("site sent an invalid session welcome");

        var session = new LinkSession(
          welcome.SessionId, welcome.SessionNumber, self.ServerId, self.MembershipId, self.LinkId);
        state.Set(session);
        attempt = 0;
        logger.LogInformation(
          "NodeLink session {SessionNumber} established with Site {AuthorityId}",
          welcome.SessionNumber, document.AuthorityId);

        var heartbeatMs = welcome.HeartbeatIntervalMs > 0
          ? (int)welcome.HeartbeatIntervalMs
          : Math.Max(1, (int)options.HeartbeatInterval.TotalMilliseconds);
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, session.Token);
        long lastReceivedTick = Environment.TickCount64;
        ulong sequence = 0;

        var readTask = Task.Run(async () =>
        {
          while (await call.ResponseStream.MoveNext(sessionCts.Token))
          {
            var frame = call.ResponseStream.Current;
            if (frame.BodyCase != LinkFrame.BodyOneofCase.Heartbeat || frame.Heartbeat is null)
              throw new InvalidOperationException("unexpected control frame after welcome");
            Volatile.Write(ref lastReceivedTick, Environment.TickCount64);
          }
          throw new RpcException(new Status(StatusCode.Unavailable, "site control stream closed"));
        });

        var writeTask = Task.Run(async () =>
        {
          while (!sessionCts.IsCancellationRequested)
          {
            await Task.Delay(heartbeatMs, sessionCts.Token);
            if (Environment.TickCount64 - Volatile.Read(ref lastReceivedTick) > 3L * heartbeatMs)
              throw new RpcException(new Status(StatusCode.DeadlineExceeded, "site heartbeats are stale"));
            await call.RequestStream.WriteAsync(new LinkFrame
            {
              Heartbeat = new Heartbeat
              {
                Sequence = ++sequence,
                SentAtUtc = Timestamp.FromDateTime(DateTime.UtcNow),
              },
            }, sessionCts.Token);
          }
        });

        try
        {
          var completed = await Task.WhenAny(readTask, writeTask);
          await completed;
        }
        finally
        {
          sessionCts.Cancel();
          try { await Task.WhenAll(readTask, writeTask); } catch (Exception) { }
          state.Clear(session.SessionId);
          session.Cancel();
        }
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex)
      {
        var delay = Backoff(attempt++, options.ReconnectMin, options.ReconnectMax);
        logger.LogWarning(ex,
          "NodeLink control session failed; reconnecting in {DelayMs} ms",
          (int)delay.TotalMilliseconds);
        try
        {
          await Task.Delay(delay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
          break;
        }
      }
    }
  }

  internal static TimeSpan Backoff(int attempt, TimeSpan min, TimeSpan max)
  {
    var exponent = Math.Min(Math.Max(attempt, 0), 20);
    var raw = Math.Min(max.TotalMilliseconds, min.TotalMilliseconds * Math.Pow(2, exponent));
    var jittered = raw * (0.5 + Random.Shared.NextDouble() * 0.5);
    return TimeSpan.FromMilliseconds(Math.Max(1, jittered));
  }
}
