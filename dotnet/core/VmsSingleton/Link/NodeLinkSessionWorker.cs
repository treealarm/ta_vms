using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using Vms.Link;

namespace VmsSingleton.Link;

/// <summary>Captures the validated Site certificate bounds observed during the TLS handshake.</summary>
internal sealed class PeerCertificateCapture
{
  private readonly object _gate = new();
  private LinkCertificateBounds? _bounds;

  public void Record(LinkCertificateBounds bounds)
  {
    lock (_gate) _bounds = bounds;
  }

  public LinkCertificateBounds? Bounds
  {
    get { lock (_gate) return _bounds; }
  }
}

/// <summary>
/// Node side outbound control session: opens one duplex stream to the Site link entry, follows
/// heartbeats, reconnects with bounded jittered backoff and never lets an unavailable Site or an
/// inactive membership stop the local host or its timers.
/// </summary>
public sealed class NodeLinkSessionWorker(
  LinkOptions options,
  LinkTlsMaterial material,
  ILinkMembership membership,
  ILinkConfigGeneration generation,
  NodeLinkState state,
  TimeProvider time,
  ILogger<NodeLinkSessionWorker> logger,
  ILinkNodeConfigReportSource? reportSource = null,
  NodeConfigArtifactReceiver? artifactReceiver = null,
  ILinkNodeConfigApplier? artifactApplier = null,
  NodeOutboundJournalLink? outboundJournal = null,
  ILinkSessionLiveRecorder? liveRecorder = null,
  NodeOutboundStateLink? outboundState = null,
  NodeIntegrationObservationLink? integrationObservations = null) : BackgroundService
{
  private uint _connectionNumber;

  public override async Task StartAsync(CancellationToken cancellationToken)
  {
    // Only corrupted configuration is a startup error. Membership that is simply not active is a
    // normal state: local services keep running and the exchange starts once it becomes active.
    var snapshot = await membership.LoadSnapshotAsync(cancellationToken);
    var self = snapshot.Document.FindByIdentity(options.Identity)
      ?? throw new InvalidOperationException(
        $"Link identity '{options.Identity}' is not present in membership fixture '{options.MembershipPath}'");
    state.RecordMembership(self.ServerId, self.MembershipId, self.LinkId);
    await base.StartAsync(cancellationToken);
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    var attempt = 0;
    while (!stoppingToken.IsCancellationRequested)
    {
      LinkMembershipSnapshot snapshot;
      try
      {
        snapshot = await membership.LoadSnapshotAsync(stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex)
      {
        logger.LogError(
          ex, "NodeLink membership fixture '{Path}' is invalid or unreadable", options.MembershipPath);
        state.RecordError($"membership fixture is invalid: {ex.Message}");
        if (!await DelayAsync(Backoff(attempt++, options.ReconnectMin, options.ReconnectMax), stoppingToken))
          break;
        continue;
      }

      var document = snapshot.Document;
      var self = document.FindByIdentity(options.Identity);
      if (self is null)
      {
        const string message = "link identity is absent from the membership fixture";
        logger.LogError("NodeLink configuration error: {Message}", message);
        state.RecordError(message);
        if (!await DelayAsync(Backoff(attempt++, options.ReconnectMin, options.ReconnectMax), stoppingToken))
          break;
        continue;
      }
      state.RecordMembership(self.ServerId, self.MembershipId, self.LinkId);

      if (!self.Active)
      {
        // No active membership: do not open the exchange and do not stop local services; wait for
        // the membership snapshot to change instead of busy-reconnecting.
        state.RecordInactive("link membership is not active");
        attempt = 0;
        try
        {
          await membership.WaitForChangeAsync(snapshot.Revision, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
          break;
        }
        catch (Exception ex)
        {
          logger.LogError(
            ex, "NodeLink membership fixture '{Path}' is invalid or unreadable", options.MembershipPath);
          state.RecordError($"membership fixture is invalid: {ex.Message}");
          if (!await DelayAsync(Backoff(attempt++, options.ReconnectMin, options.ReconnectMax), stoppingToken))
            break;
        }
        continue;
      }

      try
      {
        await RunOneSessionAsync(snapshot, self, () => attempt = 0, stoppingToken);
        attempt = 0;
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
        var status = state.GetStatus();
        if (status.ControlState is not (LinkControlState.Incompatible or LinkControlState.Inactive) &&
            state.Current is null or { IsClosed: true })
          state.RecordError(ex.Message);
        if (!await DelayAsync(delay, stoppingToken))
          break;
      }
    }
  }

  private async Task RunOneSessionAsync(
    LinkMembershipSnapshot snapshot, LinkMember self, Action onEstablished, CancellationToken stoppingToken)
  {
    var document = snapshot.Document;
    var capture = new PeerCertificateCapture();
    var http = LinkTlsMaterial.CreateHttpClient(
      document.Site.LinkAddress, document.Site.CertSha256, material.Certificate, material.Authority,
      bounds => capture.Record(bounds));
    using var channel = GrpcChannel.ForAddress(document.Site.LinkAddress, new GrpcChannelOptions
    {
      HttpClient = http,
      DisposeHttpClient = true,
    });
    var client = new LinkControl.LinkControlClient(channel);
    using var call = client.OpenSession(cancellationToken: stoppingToken);

    SessionWelcome welcome;
    ulong appliedGeneration = 0;
    // The handshake timeout starts before hello is written and covers waiting for the welcome.
    using (var handshake = LinkCallBudget.Create(
             time.GetUtcNow().UtcDateTime + options.CallTimeout, time, stoppingToken))
    {
      var handshakeToken = handshake.Token;
      try
      {
        appliedGeneration = await generation.GetNodeGenerationAsync(self.ServerId, handshakeToken);
      }
      catch (OperationCanceledException) when (handshakeToken.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        logger.LogWarning(
          ex, "Could not read applied config generation for '{ServerId}' at handshake", self.ServerId);
      }
      var helloNodeConfig = await ReadNodeConfigReportAsync(self.ServerId, handshakeToken);
      var hello = new SessionHello
      {
        AuthorityId = document.AuthorityId,
        MemberId = self.ServerId,
        MembershipId = self.MembershipId,
        LinkId = self.LinkId,
        ProtocolMin = SiteLinkControlService.ProtocolVersion,
        ProtocolMax = SiteLinkControlService.ProtocolVersion,
        Capabilities = { LinkRoutes.RequiredCapabilities },
        AppliedGeneration = appliedGeneration,
        AppliedHash = "",
        ConnectionNumber = ++_connectionNumber,
      };
      if (helloNodeConfig is not null)
        hello.NodeConfig = helloNodeConfig;
      await call.RequestStream.WriteAsync(new LinkFrame { Hello = hello }, handshakeToken);

      if (!await call.ResponseStream.MoveNext(handshakeToken))
        throw new RpcException(new Status(StatusCode.Unavailable, "site closed control stream before welcome"));
      var first = call.ResponseStream.Current;
      if (first.BodyCase != LinkFrame.BodyOneofCase.Welcome || first.Welcome is null)
        throw new InvalidOperationException("site did not send a session welcome");
      welcome = first.Welcome;
      if (!string.Equals(welcome.AuthorityId, document.AuthorityId, StringComparison.Ordinal) ||
          !string.Equals(welcome.MemberId, self.ServerId, StringComparison.Ordinal) ||
          !string.Equals(welcome.MembershipId, self.MembershipId, StringComparison.Ordinal) ||
          !string.Equals(welcome.LinkId, self.LinkId, StringComparison.Ordinal) ||
          string.IsNullOrWhiteSpace(welcome.SessionId) || welcome.SessionNumber == 0)
        throw new InvalidOperationException("site sent an invalid session welcome");
      if (welcome.ProtocolVersion != SiteLinkControlService.ProtocolVersion)
      {
        var reason = $"incompatible protocol version {welcome.ProtocolVersion}";
        state.RecordIncompatible(reason);
        throw new InvalidOperationException(reason);
      }
    }

    var missingCapabilities = LinkRoutes.MissingCapabilities(welcome.Capabilities);
    if (missingCapabilities.Count > 0)
    {
      var reason = $"incompatible link capabilities: missing {string.Join(", ", missingCapabilities)}";
      state.RecordIncompatible(reason);
      throw new InvalidOperationException(reason);
    }
    if (capture.Bounds is not { } peerBounds)
      throw new InvalidOperationException("site certificate bounds were not observed during the TLS handshake");
    var admission = LinkAdmission.Create(time, material.OwnBounds, peerBounds);
    if (admission.Check() != LinkAdmissionState.Valid)
      throw new InvalidOperationException("link admission window is not valid");

    var binding = LinkBindings.ForNodeMember(options, document, self);
    // Record the accepted maximum durably before the welcome replaces the current session. A
    // stale welcome (equal or lower than the persisted maximum) is refused here and leaves the
    // current session untouched.
    try
    {
      await membership.AcceptSessionNumberAsync(
        document.AuthorityId, self.ServerId, self.MembershipId, self.LinkId,
        welcome.SessionNumber, stoppingToken);
    }
    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      throw new InvalidOperationException(
        $"stale link session welcome ignored: {ex.Message}", ex);
    }
    var session = new LinkSession(
      welcome.SessionId,
      welcome.SessionNumber,
      self.ServerId,
      self.MembershipId,
      self.LinkId,
      binding,
      admission,
      capabilities: welcome.Capabilities.ToArray());
    if (!state.TrySet(session, out var rejection))
    {
      session.Close(LinkCloseReason.Closed);
      throw new InvalidOperationException($"stale link session welcome ignored: {rejection}");
    }
    onEstablished();
    state.RecordGeneration(session, appliedGeneration, welcome.AuthorityGeneration);
    if (liveRecorder is not null)
    {
      try
      {
        using var liveTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        liveTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        await liveRecorder.MarkLiveAsync(
          self.ServerId, self.MembershipId, session.SessionNumber, liveTimeout.Token);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex,
          "Could not record the live link session for '{ServerId}'", self.ServerId);
      }
    }
    if (appliedGeneration < welcome.AuthorityGeneration)
    {
      logger.LogWarning(
        "Node is behind the Site configuration: applied {Applied}, authority {Authority}",
        appliedGeneration, welcome.AuthorityGeneration);
    }
    logger.LogInformation(
      "NodeLink session {SessionNumber} established with Site {AuthorityId}",
      welcome.SessionNumber, document.AuthorityId);

    var heartbeatMs = welcome.HeartbeatIntervalMs > 0
      ? (int)welcome.HeartbeatIntervalMs
      : Math.Max(1, (int)options.HeartbeatInterval.TotalMilliseconds);
    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, session.Token);
    long[] lastReceivedTick = [time.GetTimestamp()];
    long[] latestApplied = [(long)appliedGeneration];
    long[] latestAuthority = [(long)welcome.AuthorityGeneration];
    using var artifactWake = new SemaphoreSlim(0, 1);
    var revision = snapshot.Revision;
    Task? readTask = null;
    Task? writeTask = null;
    Task? artifactTask = null;
    Task? outboundTask = null;
    Task? outboundStateTask = null;
    Task? integrationObservationTask = null;
    Task<LinkCloseReason>? monitorTask = null;
    var closeReason = LinkCloseReason.None;

    void WakeArtifact(ulong authorityGeneration)
    {
      if (authorityGeneration > 0)
        Volatile.Write(ref latestAuthority[0], (long)authorityGeneration);
      if (artifactReceiver is null || linkedCts.IsCancellationRequested)
        return;
      try
      {
        artifactWake.Release();
      }
      catch (SemaphoreFullException)
      {
        // Signals coalesce: the loop re-reads the latest generation when it wakes.
      }
    }

    try
    {
      if (outboundJournal is not null)
      {
        outboundTask = Task.Run(
          () => outboundJournal.RunAsync(client, self, document.AuthorityId, session, linkedCts.Token));
      }
      if (outboundState is not null)
      {
        // State reconciliation and delivery start independently after the handshake and never
        // occupy the journal's packet budget; control heartbeats stay on their own stream.
        outboundStateTask = Task.Run(
          () => outboundState.RunAsync(client, self, document.AuthorityId, session, linkedCts.Token));
      }
      if (integrationObservations is not null)
      {
        integrationObservationTask = Task.Run(
          () => integrationObservations.RunAsync(client, self, session, linkedCts.Token));
      }
      if (artifactReceiver is not null)
      {
        artifactTask = Task.Run(async () =>
        {
          var checkInterval = options.GenerationCheckInterval > TimeSpan.Zero
            ? options.GenerationCheckInterval
            : TimeSpan.FromMinutes(1);
          var retryAttempt = 0;
          var immediate = true;
          while (!linkedCts.IsCancellationRequested)
          {
            if (immediate)
            {
              immediate = false;
            }
            else
            {
              try
              {
                await artifactWake.WaitAsync(checkInterval, linkedCts.Token);
              }
              catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
              {
                break;
              }
            }
            if (linkedCts.IsCancellationRequested)
              break;
            var authority = (ulong)Volatile.Read(ref latestAuthority[0]);
            if (authority == 0)
              continue;
            var applied = (ulong)Volatile.Read(ref latestApplied[0]);
            if (authority <= applied)
            {
              retryAttempt = 0;
              continue;
            }
            try
            {
              applied = await generation.GetNodeGenerationAsync(self.ServerId, linkedCts.Token);
              Volatile.Write(ref latestApplied[0], (long)applied);
              if (authority <= applied)
              {
                retryAttempt = 0;
                continue;
              }
              var staged = artifactReceiver.Staging.Latest;
              var stagedGeneration = staged?.Descriptor.Generation ?? 0;
              if (staged is null || stagedGeneration <= applied || authority > stagedGeneration)
              {
                await artifactReceiver.TryDownloadAsync(
                  client, self, document.AuthorityId, session, linkedCts.Token);
                staged = artifactReceiver.Staging.Latest;
                stagedGeneration = staged?.Descriptor.Generation ?? 0;
                if (staged is null || stagedGeneration <= applied)
                {
                  retryAttempt++;
                  var retryDelay = Backoff(retryAttempt, options.ReconnectMin, options.ReconnectMax);
                  logger.LogWarning(
                    "Node config artifact download for '{ServerId}' did not produce a newer assembly; retrying in {DelayMs} ms",
                    self.ServerId, (int)retryDelay.TotalMilliseconds);
                  if (!await DelayAsync(retryDelay, linkedCts.Token))
                    break;
                  continue;
                }
              }
              if (artifactApplier is null)
              {
                // Transport-only configuration: the bytes stay staged and nothing claims they
                // were applied.
                retryAttempt = 0;
                continue;
              }
              Exception? applyFailure = null;
              try
              {
                await artifactApplier.ApplyAsync(staged, session.SessionNumber, linkedCts.Token);
              }
              catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
              {
                break;
              }
              catch (Exception ex)
              {
                applyFailure = ex;
              }
              // The apply response may be lost after the local commit. Only the durable local
              // generation proves application, and the heartbeat report reads that same value.
              ulong refreshed;
              try
              {
                refreshed = await generation.GetNodeGenerationAsync(self.ServerId, linkedCts.Token);
              }
              catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
              {
                break;
              }
              catch (Exception)
              {
                refreshed = applied;
              }
              Volatile.Write(ref latestApplied[0], (long)refreshed);
              state.RecordGeneration(session, refreshed, null);
              if (refreshed >= stagedGeneration)
              {
                retryAttempt = 0;
                if (applyFailure is not null)
                {
                  logger.LogInformation(
                    applyFailure,
                    "Node config apply response was lost after the local commit for '{ServerId}' generation {Generation}",
                    self.ServerId, stagedGeneration);
                }
                if (refreshed < authority)
                  immediate = true;
                continue;
              }
              if (applyFailure is not null)
                throw applyFailure;
              throw new InvalidOperationException(
                $"local VmsCfg did not record applied generation {stagedGeneration} for '{self.ServerId}'");
            }
            catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
            {
              break;
            }
            catch (Exception ex)
            {
              if (linkedCts.IsCancellationRequested)
                break;
              retryAttempt++;
              var delay = Backoff(retryAttempt, options.ReconnectMin, options.ReconnectMax);
              logger.LogWarning(
                ex,
                "Node config download/apply for '{ServerId}' failed; retrying in {DelayMs} ms",
                self.ServerId, (int)delay.TotalMilliseconds);
              if (!await DelayAsync(delay, linkedCts.Token))
                break;
            }
          }
        });
      }

      readTask = Task.Run(async () =>
      {
        while (await call.ResponseStream.MoveNext(linkedCts.Token))
        {
          var frame = call.ResponseStream.Current;
          if (frame.BodyCase != LinkFrame.BodyOneofCase.Heartbeat || frame.Heartbeat is null)
            throw new InvalidOperationException("unexpected control frame after welcome");
          Volatile.Write(ref lastReceivedTick[0], time.GetTimestamp());
          RecordClockSkew(session, frame.Heartbeat);
          state.RecordGeneration(session, null, frame.Heartbeat.AuthorityGeneration);
          WakeArtifact(frame.Heartbeat.AuthorityGeneration);
        }
        throw new RpcException(new Status(StatusCode.Unavailable, "site control stream closed"));
      });

      writeTask = Task.Run(async () =>
      {
        ulong sequence = 0;
        var currentApplied = appliedGeneration;
        while (!linkedCts.IsCancellationRequested)
        {
          await Task.Delay(TimeSpan.FromMilliseconds(heartbeatMs), time, linkedCts.Token);
          try
          {
            currentApplied = await generation.GetNodeGenerationAsync(self.ServerId, linkedCts.Token);
            Volatile.Write(ref latestApplied[0], (long)currentApplied);
            state.RecordGeneration(session, currentApplied, null);
          }
          catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
          {
            break;
          }
          catch (Exception ex)
          {
            logger.LogWarning(
              ex, "Could not refresh applied config generation for '{ServerId}'", self.ServerId);
          }
          var heartbeat = new Heartbeat
          {
            Sequence = ++sequence,
            SentAtUtc = Timestamp.FromDateTime(time.GetUtcNow().UtcDateTime),
            AppliedGeneration = currentApplied,
          };
          var nodeConfig = await ReadNodeConfigReportAsync(self.ServerId, linkedCts.Token);
          if (nodeConfig is not null)
            heartbeat.NodeConfig = nodeConfig;
          await call.RequestStream.WriteAsync(new LinkFrame { Heartbeat = heartbeat }, linkedCts.Token);
        }
      });

      monitorTask = MonitorSessionAsync(
        session, revision, heartbeatMs, () => Volatile.Read(ref lastReceivedTick[0]), linkedCts.Token);

      var completed = await Task.WhenAny(readTask, writeTask, monitorTask);
      if (completed == monitorTask)
      {
        closeReason = await monitorTask;
        state.Clear(session.SessionId, closeReason);
        session.Close(closeReason);
        logger.LogWarning(
          "NodeLink session {SessionNumber} closed: {Reason}", welcome.SessionNumber, closeReason);
        throw LinkSession.ToRpcException(closeReason);
      }
      await completed;
    }
    catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
    {
      throw session.ClosedException();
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
          {
            try
            {
              var finalSnapshot = await membership.LoadSnapshotAsync(CancellationToken.None);
              var membershipReason = ValidateMembershipChange(finalSnapshot.Document, session);
              if (membershipReason != LinkCloseReason.None)
                closeReason = membershipReason;
            }
            catch (Exception)
            {
              closeReason = LinkCloseReason.MembershipInvalid;
            }
          }
        }
      }
      await AwaitTasks(
        readTask, writeTask, monitorTask, artifactTask, outboundTask, outboundStateTask,
        integrationObservationTask);
      if (liveRecorder is not null)
      {
        try
        {
          using var clearTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
          await liveRecorder.ClearLiveAsync(
            self.ServerId, self.MembershipId, session.SessionNumber, clearTimeout.Token);
        }
        catch (Exception ex)
        {
          logger.LogDebug(ex,
            "Could not clear the live link session marker for '{ServerId}'", self.ServerId);
        }
      }
      state.Clear(session.SessionId, closeReason);
      session.Close(closeReason);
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

  private LinkCloseReason ValidateMembershipChange(LinkMembershipDocument document, LinkSession session)
  {
    var self = document.FindByIdentity(options.Identity);
    if (self is null)
      return LinkCloseReason.MembershipInvalid;
    if (!self.Active)
      return LinkCloseReason.Revoked;
    var binding = LinkBindings.ForNodeMember(options, document, self);
    return string.Equals(binding, session.Binding, StringComparison.Ordinal)
      ? LinkCloseReason.None
      : LinkCloseReason.BindingChanged;
  }

  private async Task<NodeConfigExecutionState?> ReadNodeConfigReportAsync(
    string serverId, CancellationToken ct)
  {
    if (reportSource is null)
      return null;
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeout.CancelAfter(TimeSpan.FromSeconds(5));
    try
    {
      var report = await reportSource.GetAsync(serverId, timeout.Token);
      return report?.ToProto();
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      // Diagnostics are best effort: a failed local read must not break the control session.
      logger.LogDebug(
        ex, "Could not read node configuration state for '{ServerId}'", serverId);
      return null;
    }
  }

  private void RecordClockSkew(LinkSession session, Heartbeat heartbeat)
  {
    if (heartbeat.SentAtUtc is null)
      return;
    var skew = time.GetUtcNow() - heartbeat.SentAtUtc.ToDateTimeOffset();
    state.RecordClockSkew(session, skew);
  }

  private async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
  {
    try
    {
      await Task.Delay(delay, time, ct);
      return true;
    }
    catch (OperationCanceledException)
    {
      return false;
    }
  }

  private static async Task AwaitTasks(params Task?[] candidates)
  {
    var tasks = new List<Task>();
    foreach (var candidate in candidates)
      if (candidate is not null)
        tasks.Add(candidate);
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

  internal static TimeSpan Backoff(int attempt, TimeSpan min, TimeSpan max)
  {
    if (max <= TimeSpan.Zero)
      max = TimeSpan.FromSeconds(60);
    if (min <= TimeSpan.Zero)
      min = TimeSpan.FromSeconds(1);
    if (min > max)
      min = max;
    var exponent = Math.Min(Math.Max(attempt, 0), 20);
    var raw = Math.Min(max.TotalMilliseconds, min.TotalMilliseconds * Math.Pow(2, exponent));
    var jittered = raw * (0.5 + Random.Shared.NextDouble() * 0.5);
    var bounded = Math.Clamp(jittered, min.TotalMilliseconds, max.TotalMilliseconds);
    return TimeSpan.FromMilliseconds(Math.Max(1, bounded));
  }
}
