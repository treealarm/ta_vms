using Google.Protobuf;
using Grpc.Core;
using VmsJournal;
using ProtoJournal = Vms.Journal;

namespace VmsSingleton.Tests;

internal sealed class StaticInvokerFactory(CallInvoker invoker) : VmsLog.IServiceInvokerFactory
{
  public CallInvoker Get(string appId) => invoker;
}

internal sealed class DictionaryInvokerFactory(IReadOnlyDictionary<string, CallInvoker> invokers)
  : VmsLog.IServiceInvokerFactory
{
  public CallInvoker Get(string appId) => invokers[appId];
}

internal sealed class RecordingLiveSessionRecorder : VmsSingleton.Link.ILinkSessionLiveRecorder
{
  private readonly object _gate = new();
  private readonly List<(string Member, string Membership, ulong Session)> _marks = [];
  private readonly List<(string Member, string Membership, ulong Session)> _clears = [];

  public IReadOnlyList<(string Member, string Membership, ulong Session)> Marks
  {
    get { lock (_gate) return _marks.ToList(); }
  }

  public IReadOnlyList<(string Member, string Membership, ulong Session)> Clears
  {
    get { lock (_gate) return _clears.ToList(); }
  }

  public Task MarkLiveAsync(
    string memberId, string membershipId, ulong sessionNumber, CancellationToken ct)
  {
    lock (_gate) _marks.Add((memberId, membershipId, sessionNumber));
    return Task.CompletedTask;
  }

  public Task ClearLiveAsync(
    string memberId, string membershipId, ulong sessionNumber, CancellationToken ct)
  {
    lock (_gate) _clears.Add((memberId, membershipId, sessionNumber));
    return Task.CompletedTask;
  }
}

/// <summary>In-memory receiving owner used by the link tests as the Site's VmsMap ingress.</summary>
internal sealed class FakeJournalIngressInvoker : CallInvoker
{
  private sealed class StreamState
  {
    public ulong Checkpoint;
  }

  private readonly object _gate = new();
  public bool Unavailable { get; set; }
  public bool Unimplemented { get; set; }
  private ulong _barrierSession;
  private bool _barrierAllowed;
  private bool _hasBarrier;
  private string? _barrierMembership;
  private readonly Dictionary<string, StreamState> _streams = new(StringComparer.Ordinal);
  private readonly List<ProtoJournal.OutboundJournalBatch> _batches = [];
  private readonly List<(ulong DeliverySession, int Entries)> _delivered = [];
  private readonly List<(string Membership, ulong Session, bool Allowed, bool Success)> _barrierInstalls = [];

  public IReadOnlyList<ProtoJournal.OutboundJournalBatch> Batches
  {
    get { lock (_gate) return _batches.ToList(); }
  }

  public IReadOnlyList<(ulong DeliverySession, int Entries)> Delivered
  {
    get { lock (_gate) return _delivered.ToList(); }
  }

  public IReadOnlyList<(string Membership, ulong Session, bool Allowed, bool Success)> BarrierInstalls
  {
    get { lock (_gate) return _barrierInstalls.ToList(); }
  }

  public (ulong Session, bool Allowed, bool HasBarrier) BarrierFor(string membershipId)
  {
    lock (_gate)
      return string.Equals(_barrierMembership, membershipId, StringComparison.Ordinal)
        ? (_barrierSession, _barrierAllowed, _hasBarrier)
        : (0, false, false);
  }

  public ulong Checkpoint(string membershipId, string producer, string receiver, string partition)
  {
    lock (_gate)
      return _streams.TryGetValue(Key(membershipId, producer, receiver, partition), out var s)
        ? s.Checkpoint
        : 0;
  }

  public StaticInvokerFactory AsFactory() => new(this);

  private static string Key(string membership, string producer, string receiver, string partition) =>
    $"{membership}\n{producer}\n{receiver}\n{partition}";

  public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
  {
    Task<TResponse> task;
    try
    {
      task = Handle<TRequest, TResponse>(method.Name, request!, options);
    }
    catch (Exception ex)
    {
      task = Task.FromException<TResponse>(ex);
    }
    return new AsyncUnaryCall<TResponse>(
      task, Task.FromResult(new Metadata()), () => Status.DefaultSuccess,
      () => new Metadata(), () => { });
  }

  private Task<TResponse> Handle<TRequest, TResponse>(string name, TRequest request, CallOptions options)
  {
    if (request is ProtoJournal.InstallJournalBarrierRequest barrier)
      return (Task<TResponse>)(object)Task.FromResult(InstallBarrier(barrier));
    if (request is ProtoJournal.OutboundJournalBatch batch)
      return (Task<TResponse>)(object)Task.FromResult(DeliverBatch(batch));
    if (request is ProtoJournal.GetJournalStreamStateRequest state)
      return (Task<TResponse>)(object)Task.FromResult(GetStreamState(state));
    if (request is ProtoJournal.GetJournalIngressStatusRequest status)
      return (Task<TResponse>)(object)Task.FromResult(GetIngressStatus(status));
    throw new NotSupportedException(name);
  }

  private ProtoJournal.JournalOperationStatus InstallBarrier(
    ProtoJournal.InstallJournalBarrierRequest request)
  {
    if (Unavailable)
      throw new RpcException(new Status(StatusCode.Unavailable, "receiver is unavailable"));
    if (Unimplemented)
      throw new RpcException(new Status(StatusCode.Unimplemented, "method not implemented"));
    lock (_gate)
    {
      var same = string.Equals(_barrierMembership, request.MembershipId, StringComparison.Ordinal);
      var decision = JournalBarrierRules.Evaluate(
        same ? _barrierSession : 0,
        same && _barrierAllowed,
        same && _hasBarrier,
        request.SessionNumber,
        request.Allowed);
      if (decision is JournalBarrierDecision.RejectedStale or JournalBarrierDecision.RejectedReopen)
      {
        _barrierInstalls.Add((request.MembershipId, request.SessionNumber, request.Allowed, false));
        return new ProtoJournal.JournalOperationStatus
        {
          Success = false,
          Detail = decision == JournalBarrierDecision.RejectedStale
            ? $"older than {_barrierSession}"
            : $"session {request.SessionNumber} cannot be re-opened",
        };
      }
      _barrierMembership = request.MembershipId;
      _barrierSession = request.SessionNumber;
      _barrierAllowed = request.Allowed;
      _hasBarrier = true;
      _barrierInstalls.Add((request.MembershipId, request.SessionNumber, request.Allowed, true));
      return new ProtoJournal.JournalOperationStatus { Success = true };
    }
  }

  private ProtoJournal.OutboundJournalAck DeliverBatch(ProtoJournal.OutboundJournalBatch batch)
  {
    lock (_gate)
    {
      if (!_hasBarrier ||
          !string.Equals(_barrierMembership, batch.Stream.MembershipId, StringComparison.Ordinal) ||
          !JournalBarrierRules.IsAllowed(_barrierSession, _barrierAllowed, batch.DeliverySessionNumber))
        throw new RpcException(new Status(StatusCode.FailedPrecondition,
          $"session barrier does not allow delivery session {batch.DeliverySessionNumber}"));

      var key = Key(batch.Stream.MembershipId, batch.Stream.Producer,
        batch.Stream.Receiver, batch.Stream.Partition);
      if (!_streams.TryGetValue(key, out var state))
      {
        state = new StreamState();
        _streams[key] = state;
      }
      var expected = state.Checkpoint + 1;
      var gap = false;
      var quarantined = false;
      var detail = "";
      foreach (var entry in batch.Entries)
      {
        if (entry.Seq < expected)
          continue;
        if (entry.Seq > expected)
        {
          gap = true;
          detail = $"gap: expected {expected}, received {entry.Seq}";
          break;
        }
        state.Checkpoint = entry.Seq;
        expected = entry.Seq + 1;
      }
      _batches.Add(batch.Clone());
      _delivered.Add((batch.DeliverySessionNumber, batch.Entries.Count));
      return new ProtoJournal.OutboundJournalAck
      {
        Stream = batch.Stream.Clone(),
        AckSeq = state.Checkpoint,
        ExpectedSeq = state.Checkpoint + 1,
        Gap = gap,
        Quarantined = quarantined,
        Detail = detail,
      };
    }
  }

  private ProtoJournal.JournalStreamState GetStreamState(
    ProtoJournal.GetJournalStreamStateRequest request)
  {
    lock (_gate)
    {
      var stream = request.Stream;
      var key = Key(stream.MembershipId, stream.Producer, stream.Receiver, stream.Partition);
      var checkpoint = _streams.TryGetValue(key, out var state) ? state.Checkpoint : 0;
      var same = string.Equals(_barrierMembership, stream.MembershipId, StringComparison.Ordinal);
      return new ProtoJournal.JournalStreamState
      {
        Stream = stream.Clone(),
        CheckpointSeq = checkpoint,
        BarrierSession = same ? _barrierSession : 0,
        BarrierAllowed = same && _barrierAllowed,
        SchemaError = false,
        RecoveryRequired = false,
      };
    }
  }

  private ProtoJournal.JournalIngressStatus GetIngressStatus(
    ProtoJournal.GetJournalIngressStatusRequest request)
  {
    lock (_gate)
    {
      var response = new ProtoJournal.JournalIngressStatus();
      foreach (var (key, state) in _streams)
      {
        var parts = key.Split('\n');
        response.Streams.Add(new ProtoJournal.JournalStreamState
        {
          Stream = new ProtoJournal.JournalStream
          {
            MembershipId = parts[0],
            Producer = parts[1],
            Receiver = parts[2],
            Partition = parts[3],
          },
          CheckpointSeq = state.Checkpoint,
          BarrierSession = _barrierSession,
          BarrierAllowed = _barrierAllowed,
        });
      }
      return response;
    }
  }

  public override TResponse BlockingUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
    throw new NotSupportedException();
  public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
    throw new NotSupportedException();
  public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options) =>
    throw new NotSupportedException();
  public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options) =>
    throw new NotSupportedException();
}

/// <summary>In-memory producer owner used by the link tests as the Node's VmsFs source API.</summary>
internal sealed class FakeJournalSourceInvoker : CallInvoker
{
  private sealed class StreamState
  {
    public List<JournalEntry> Pending { get; } = [];
    public ulong NextSeq;
    public ulong Acked;
    public ulong SentThrough;
    public bool RecoveryRequired;
    public string RecoveryDetail = "";
  }

  private readonly object _gate = new();
  private readonly Dictionary<string, (ulong Session, bool Allowed)> _barriers = new(StringComparer.Ordinal);
  private readonly Dictionary<string, StreamState> _streams = new(StringComparer.Ordinal);
  private readonly Dictionary<string, JournalStreamKey> _keys = new(StringComparer.Ordinal);

  private static string StreamKey(JournalStreamKey stream) =>
    $"{stream.MembershipId}\n{stream.Producer}\n{stream.Receiver}\n{stream.Partition}";

  private static string BarrierKey(string producer, string membership) =>
    $"{producer}\n{membership}";

  public IReadOnlyList<JournalEntry> Enqueue(JournalStreamKey stream, JournalFactMetadata metadata, byte[] payload)
  {
    lock (_gate)
    {
      var key = StreamKey(stream);
      if (!_streams.TryGetValue(key, out var state))
      {
        state = new StreamState();
        _streams[key] = state;
        _keys[key] = stream;
      }
      var parts = JournalFactParts.Split(metadata, payload);
      var entries = new List<JournalEntry>();
      foreach (var part in parts)
      {
        state.NextSeq++;
        entries.Add(new JournalEntry(
          state.NextSeq, part.ChangeUid, metadata.FactKind, metadata.FactUuid,
          metadata.FactRevision, part.Payload, part.PartSha256, part.PayloadSha256,
          part.TotalLength, part.PartIndex, part.PartCount, metadata.OccurredAtUtc,
          metadata.SourceSessionNumber, metadata.AssignmentRevision, metadata.ConfigGeneration,
          metadata.TargetParent, metadata.Epoch, metadata.Origin));
      }
      state.Pending.AddRange(entries);
      return entries;
    }
  }

  public ulong Acked(JournalStreamKey stream)
  {
    lock (_gate)
      return _streams.TryGetValue(StreamKey(stream), out var state) ? state.Acked : 0;
  }

  public (ulong Session, bool Allowed)? Barrier(string producer, string membership)
  {
    lock (_gate)
      return _barriers.TryGetValue(BarrierKey(producer, membership), out var b) ? b : null;
  }

  public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
  {
    Task<TResponse> task;
    try
    {
      task = Handle<TRequest, TResponse>(method.Name, request!, options);
    }
    catch (Exception ex)
    {
      task = Task.FromException<TResponse>(ex);
    }
    return new AsyncUnaryCall<TResponse>(
      task, Task.FromResult(new Metadata()), () => Status.DefaultSuccess,
      () => new Metadata(), () => { });
  }

  private Task<TResponse> Handle<TRequest, TResponse>(string name, TRequest request, CallOptions options)
  {
    if (request is ProtoJournal.ListOutboundStreamsRequest list)
      return (Task<TResponse>)(object)Task.FromResult(ListStreams(list));
    if (request is ProtoJournal.PullOutboundBatchRequest pull)
      return (Task<TResponse>)(object)Task.FromResult(Pull(pull));
    if (request is ProtoJournal.AckOutboundChangesRequest ack)
      return (Task<TResponse>)(object)Task.FromResult(Ack(ack));
    if (request is ProtoJournal.InstallJournalBarrierRequest barrier)
      return (Task<TResponse>)(object)Task.FromResult(InstallBarrier(barrier));
    if (request is ProtoJournal.GetJournalSourceStatusRequest status)
      return (Task<TResponse>)(object)Task.FromResult(GetStatus(status));
    throw new NotSupportedException(name);
  }

  private static JournalStreamKey KeyOf(ProtoJournal.JournalStream stream) =>
    new(stream.MembershipId, stream.Producer, stream.Receiver, stream.Partition, stream.TargetParent);

  private ProtoJournal.ListOutboundStreamsResponse ListStreams(
    ProtoJournal.ListOutboundStreamsRequest request)
  {
    lock (_gate)
    {
      var response = new ProtoJournal.ListOutboundStreamsResponse();
      foreach (var stream in _keys.Values
                 .Where(k => string.IsNullOrEmpty(request.MembershipId) ||
                             string.Equals(k.MembershipId, request.MembershipId, StringComparison.Ordinal)))
        response.Streams.Add(JournalProto.ToProto(stream));
      return response;
    }
  }

  private ProtoJournal.JournalOperationStatus InstallBarrier(
    ProtoJournal.InstallJournalBarrierRequest request)
  {
    lock (_gate)
    {
      var key = BarrierKey(request.Producer, request.MembershipId);
      var has = _barriers.TryGetValue(key, out var current);
      var decision = JournalBarrierRules.Evaluate(
        has ? current.Session : 0, has && current.Allowed, has,
        request.SessionNumber, request.Allowed);
      if (decision is JournalBarrierDecision.RejectedStale or JournalBarrierDecision.RejectedReopen)
        return new ProtoJournal.JournalOperationStatus
        {
          Success = false,
          Detail = decision == JournalBarrierDecision.RejectedStale
            ? $"older than {current.Session}"
            : $"session {request.SessionNumber} cannot be re-opened",
        };
      _barriers[key] = (request.SessionNumber, request.Allowed);
      return new ProtoJournal.JournalOperationStatus { Success = true };
    }
  }

  private void RequireBarrier(string producer, string membership, ulong deliverySession)
  {
    var allowed = _barriers.TryGetValue(BarrierKey(producer, membership), out var b) &&
                  JournalBarrierRules.IsAllowed(b.Session, b.Allowed, deliverySession);
    if (!allowed)
      throw new RpcException(new Status(StatusCode.FailedPrecondition,
        $"session barrier does not allow delivery session {deliverySession}"));
  }

  private ProtoJournal.OutboundJournalBatch Pull(ProtoJournal.PullOutboundBatchRequest request)
  {
    lock (_gate)
    {
      RequireBarrier(request.Stream.Producer, request.Stream.MembershipId, request.DeliverySessionNumber);
      var key = StreamKey(KeyOf(request.Stream));
      if (!_streams.TryGetValue(key, out var state))
      {
        return new ProtoJournal.OutboundJournalBatch
        {
          Stream = request.Stream.Clone(),
          DeliverySessionNumber = request.DeliverySessionNumber,
          FromSeq = request.AfterSeq,
          NextSeq = request.AfterSeq,
          HasMore = false,
        };
      }
      if (state.RecoveryRequired)
        throw new RpcException(new Status(StatusCode.FailedPrecondition,
          $"recovery_required: {state.RecoveryDetail}"));
      if (request.AfterSeq < state.Acked)
      {
        state.RecoveryRequired = true;
        state.RecoveryDetail = $"receiver cursor {request.AfterSeq} is behind acknowledged watermark {state.Acked}";
        throw new RpcException(new Status(StatusCode.FailedPrecondition,
          $"recovery_required: {state.RecoveryDetail}"));
      }
      if (request.AfterSeq > state.NextSeq)
      {
        state.RecoveryRequired = true;
        state.RecoveryDetail = $"receiver cursor {request.AfterSeq} is ahead of allocated sequence {state.NextSeq}";
        throw new RpcException(new Status(StatusCode.FailedPrecondition,
          $"recovery_required: {state.RecoveryDetail}"));
      }

      var maxFacts = JournalLimits.EffectiveMaxFacts(request.MaxFacts);
      var maxBytes = JournalLimits.EffectiveMaxBytes(request.MaxBytes);
      var entries = new List<JournalEntry>();
      long bytes = 0;
      var hasMore = false;
      foreach (var entry in state.Pending.Where(e => e.Seq > request.AfterSeq).OrderBy(e => e.Seq))
      {
        var cost = entry.Payload.Length + JournalLimits.MaxEntryOverheadBytes;
        if (entries.Count >= maxFacts || (entries.Count > 0 && bytes + cost > maxBytes))
        {
          hasMore = true;
          break;
        }
        entries.Add(entry);
        bytes += cost;
      }
      var next = entries.Count > 0 ? entries[^1].Seq : request.AfterSeq;
      if (entries.Count > 0)
        state.SentThrough = Math.Max(state.SentThrough, next);
      var batch = new ProtoJournal.OutboundJournalBatch
      {
        Stream = request.Stream.Clone(),
        DeliverySessionNumber = request.DeliverySessionNumber,
        FromSeq = request.AfterSeq,
        NextSeq = next,
        HasMore = hasMore,
      };
      foreach (var entry in entries)
        batch.Entries.Add(JournalProto.ToProto(entry));
      return batch;
    }
  }

  private ProtoJournal.JournalOperationStatus Ack(ProtoJournal.AckOutboundChangesRequest request)
  {
    lock (_gate)
    {
      RequireBarrier(request.Stream.Producer, request.Stream.MembershipId, request.DeliverySessionNumber);
      var key = StreamKey(KeyOf(request.Stream));
      if (!_streams.TryGetValue(key, out var state))
        return new ProtoJournal.JournalOperationStatus { Success = false, Detail = "unknown outbound stream" };
      if (state.RecoveryRequired)
        return new ProtoJournal.JournalOperationStatus
        {
          Success = false,
          Detail = $"recovery_required: {state.RecoveryDetail}",
          RecoveryRequired = true,
          Watermark = state.Acked,
        };
      if (request.AckSeq > state.NextSeq || request.AckSeq > state.SentThrough)
        return new ProtoJournal.JournalOperationStatus
        {
          Success = false,
          Detail = $"ack {request.AckSeq} is above sent position {state.SentThrough}",
          Watermark = state.Acked,
        };
      if (request.Reconcile && request.AckSeq < state.Acked)
        return new ProtoJournal.JournalOperationStatus
        {
          Success = false,
          Detail = $"recovery_required: receiver cursor {request.AckSeq} is behind acknowledged watermark {state.Acked}",
          RecoveryRequired = true,
          Watermark = state.Acked,
        };
      if (request.AckSeq > state.Acked)
        state.Acked = request.AckSeq;
      state.Pending.RemoveAll(e => e.Seq <= state.Acked);
      return new ProtoJournal.JournalOperationStatus { Success = true, Watermark = state.Acked };
    }
  }

  private ProtoJournal.JournalSourceStatus GetStatus(ProtoJournal.GetJournalSourceStatusRequest request)
  {
    lock (_gate)
    {
      var response = new ProtoJournal.JournalSourceStatus();
      foreach (var (key, state) in _streams)
      {
        var stream = _keys[key];
        if (!string.IsNullOrEmpty(request.MembershipId) &&
            !string.Equals(stream.MembershipId, request.MembershipId, StringComparison.Ordinal))
          continue;
        response.Streams.Add(new ProtoJournal.JournalSourceStreamStatus
        {
          Stream = JournalProto.ToProto(stream),
          NextSeq = state.NextSeq,
          AckedSeq = state.Acked,
          SentThrough = state.SentThrough,
          PendingCount = (ulong)state.Pending.Count,
          RecoveryRequired = state.RecoveryRequired,
          RecoveryDetail = state.RecoveryDetail,
        });
      }
      return response;
    }
  }

  public override TResponse BlockingUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
    throw new NotSupportedException();
  public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
    throw new NotSupportedException();
  public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options) =>
    throw new NotSupportedException();
  public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options) =>
    throw new NotSupportedException();
}


/// <summary>VmsCfg link journal stub used by the barrier recovery test.</summary>
internal sealed class StaticCfgLinkInvoker(
  IReadOnlyList<(string MembershipId, ulong LastReservedSession)> reserved) : CallInvoker
{
  public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
  {
    if (request is Vms.Cfg.ListLinkMembershipsRequest)
    {
      var response = new Vms.Cfg.ListLinkMembershipsResponse();
      foreach (var (membershipId, lastReserved) in reserved)
      {
        response.Memberships.Add(new Vms.Cfg.LinkMembershipListEntry
        {
          AuthorityId = LinkTestData.AuthorityId,
          MemberId = LinkTestData.MemberServerId,
          MembershipId = membershipId,
          LinkId = LinkTestData.LinkId,
          Active = true,
          LastReservedSessionNumber = lastReserved,
        });
      }
      var task = Task.FromResult((TResponse)(object)response);
      return new AsyncUnaryCall<TResponse>(
        task, Task.FromResult(new Metadata()), () => Status.DefaultSuccess,
        () => new Metadata(), () => { });
    }
    throw new NotSupportedException(method.Name);
  }

  public override TResponse BlockingUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
    throw new NotSupportedException();
  public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
    throw new NotSupportedException();
  public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options) =>
    throw new NotSupportedException();
  public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options) =>
    throw new NotSupportedException();
}
