using Google.Protobuf;
using Grpc.Core;
using VmsJournal;
using ProtoState = Vms.State;

namespace VmsSingleton.Tests;

/// <summary>In-memory Node owner used by the link tests as the replaceable state source API.</summary>
internal sealed class FakeStateSourceInvoker : CallInvoker
{
  private readonly object _gate = new();
  private readonly Dictionary<(string SourceId, string Kind, string Key), ProtoState.StateRecord> _live = new();
  private readonly List<ProtoState.StateRecord> _changes = [];
  private readonly Dictionary<string, List<ProtoState.StateSnapshotPage>> _snapshots = new(StringComparer.Ordinal);
  private ulong _nextSeq;

  public ulong Publish(
    string membershipId, string sourceId, string kind, string stateKey, string payload)
  {
    lock (_gate)
    {
      var bytes = System.Text.Encoding.UTF8.GetBytes(payload);
      var seq = ++_nextSeq;
      var record = new ProtoState.StateRecord
      {
        MembershipId = membershipId,
        Producer = "vmscfg",
        SourceId = sourceId,
        Kind = kind,
        StateKey = stateKey,
        Seq = seq,
        SourceVersion = "test",
        SourceTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
        Payload = ByteString.CopyFrom(bytes),
        PayloadSha256 = JournalSha256.Hex(bytes),
        PairServerId = sourceId,
      };
      _live[(sourceId, kind, stateKey)] = record;
      _changes.Add(record.Clone());
      return seq;
    }
  }

  public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
  {
    Task<TResponse> task;
    try
    {
      task = Handle<TRequest, TResponse>(method.Name, request!);
    }
    catch (Exception ex)
    {
      task = Task.FromException<TResponse>(ex);
    }
    return new AsyncUnaryCall<TResponse>(
      task, Task.FromResult(new Metadata()), () => Status.DefaultSuccess,
      () => new Metadata(), () => { });
  }

  private Task<TResponse> Handle<TRequest, TResponse>(string name, TRequest request)
  {
    if (request is ProtoState.BeginStateSnapshotRequest begin)
      return (Task<TResponse>)(object)Task.FromResult(Begin(begin));
    if (request is ProtoState.PullStateSnapshotPageRequest page)
      return (Task<TResponse>)(object)Task.FromResult(PullPage(page));
    if (request is ProtoState.PullStateChangesRequest changes)
      return (Task<TResponse>)(object)Task.FromResult(PullChanges(changes));
    throw new NotSupportedException(name);
  }

  private ProtoState.StateSnapshotDescriptor Begin(ProtoState.BeginStateSnapshotRequest request)
  {
    lock (_gate)
    {
      var boundary = _nextSeq;
      var records = _live.Values
        .Where(r => r.SourceId == request.SourceId && r.MembershipId == request.MembershipId)
        .Where(r => r.Seq <= boundary)
        .OrderBy(r => r.Kind, StringComparer.Ordinal)
        .ThenBy(r => r.StateKey, StringComparer.Ordinal)
        .Select(r => r.Clone())
        .ToList();
      var digest = StateRules.SnapshotDigest(records);
      var snapshotId = Guid.NewGuid().ToString("N");
      // Keep the fake simple: pages of at most 2 records, enough to exercise the final marker.
      const int pageSize = 2;
      var pages = new List<ProtoState.StateSnapshotPage>();
      var offset = 0;
      do
      {
        var count = Math.Min(pageSize, records.Count - offset);
        var page = new ProtoState.StateSnapshotPage
        {
          SnapshotId = snapshotId,
          MembershipId = request.MembershipId,
          SourceId = request.SourceId,
          BoundarySeq = boundary,
          PageIndex = (uint)pages.Count,
          TotalEntries = (ulong)records.Count,
          DigestSha256 = digest,
        };
        for (var i = 0; i < count; i++)
          page.Records.Add(records[offset + i]);
        offset += count;
        pages.Add(page);
      } while (offset < records.Count);
      for (var i = 0; i < pages.Count; i++)
      {
        pages[i].TotalPages = (uint)pages.Count;
        pages[i].FinalPage = i == pages.Count - 1;
      }
      _snapshots[snapshotId] = pages;
      return new ProtoState.StateSnapshotDescriptor
      {
        SnapshotId = snapshotId,
        BoundarySeq = boundary,
        TotalPages = (uint)pages.Count,
        TotalEntries = (ulong)records.Count,
        DigestSha256 = digest,
        CreatedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
      };
    }
  }

  private ProtoState.StateSnapshotPage PullPage(ProtoState.PullStateSnapshotPageRequest request)
  {
    lock (_gate)
    {
      if (!_snapshots.TryGetValue(request.SnapshotId, out var pages) ||
          request.PageIndex >= pages.Count)
        throw new RpcException(new Status(StatusCode.NotFound, "snapshot page is not available"));
      return pages[(int)request.PageIndex].Clone();
    }
  }

  private ProtoState.StateChangeBatch PullChanges(ProtoState.PullStateChangesRequest request)
  {
    lock (_gate)
    {
      var batch = new ProtoState.StateChangeBatch
      {
        MembershipId = request.MembershipId,
        SourceId = request.SourceId,
        FromSeq = request.AfterSeq,
        NextSeq = request.AfterSeq,
      };
      foreach (var record in _changes
                 .Where(r => r.SourceId == request.SourceId &&
                             r.MembershipId == request.MembershipId &&
                             r.Seq > request.AfterSeq)
                 .OrderBy(r => r.Seq))
      {
        batch.Records.Add(record.Clone());
        batch.NextSeq = record.Seq;
      }
      return batch;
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

/// <summary>In-memory Site projection receiver used by the link tests.</summary>
internal sealed class FakeStateIngressInvoker : CallInvoker
{
  private readonly object _gate = new();
  private readonly List<ProtoState.StateChangeBatch> _changes = [];
  private readonly List<ProtoState.StateSnapshotPage> _pages = [];
  private readonly Dictionary<(string SourceId, string Kind, string Key), ProtoState.StateRecord> _projection = new();
  private ulong _maxSeq;
  private int _rejectedSnapshotPages;

  public bool RejectNextSnapshotPage { get; set; }

  public int RejectedSnapshotPages
  {
    get { lock (_gate) return _rejectedSnapshotPages; }
  }

  public IReadOnlyList<ProtoState.StateChangeBatch> Changes
  {
    get { lock (_gate) return _changes.Select(c => c.Clone()).ToList(); }
  }

  public IReadOnlyList<ProtoState.StateSnapshotPage> Pages
  {
    get { lock (_gate) return _pages.Select(p => p.Clone()).ToList(); }
  }

  public ProtoState.StateRecord? Live(string sourceId, string kind, string stateKey)
  {
    lock (_gate)
      return _projection.TryGetValue((sourceId, kind, stateKey), out var r) ? r.Clone() : null;
  }

  public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
  {
    Task<TResponse> task;
    try
    {
      task = Handle<TRequest, TResponse>(request!);
    }
    catch (Exception ex)
    {
      task = Task.FromException<TResponse>(ex);
    }
    return new AsyncUnaryCall<TResponse>(
      task, Task.FromResult(new Metadata()), () => Status.DefaultSuccess,
      () => new Metadata(), () => { });
  }

  private Task<TResponse> Handle<TRequest, TResponse>(TRequest request)
  {
    if (request is ProtoState.StateChangeBatch batch)
    {
      lock (_gate)
      {
        _changes.Add(batch.Clone());
        foreach (var record in batch.Records)
        {
          var key = (record.SourceId, record.Kind, record.StateKey);
          if (!_projection.TryGetValue(key, out var existing) || record.Seq > existing.Seq)
            _projection[key] = record.Clone();
          _maxSeq = Math.Max(_maxSeq, record.Seq);
        }
      }
      return (Task<TResponse>)(object)Task.FromResult(new ProtoState.StateOperationStatus
      {
        Success = true,
        Seq = batch.NextSeq,
      });
    }
    if (request is ProtoState.StateSnapshotPage page)
    {
      lock (_gate)
      {
        if (RejectNextSnapshotPage)
        {
          RejectNextSnapshotPage = false;
          _rejectedSnapshotPages++;
          throw new RpcException(new Status(
            StatusCode.Unavailable, "simulated interruption during a full state snapshot"));
        }
        _pages.Add(page.Clone());
        if (page.FinalPage)
        {
          var snapshotPages = _pages.Where(p => p.SnapshotId == page.SnapshotId).ToList();
          var all = snapshotPages.SelectMany(p => p.Records).ToList();
          var expectedKeys = all.Select(r => (r.Kind, r.StateKey)).ToHashSet();
          foreach (var key in _projection.Keys.Where(k =>
                     k.SourceId == page.SourceId && !expectedKeys.Contains((k.Kind, k.Key))).ToList())
          {
            var existing = _projection[key];
            if (existing.Seq <= page.BoundarySeq)
              _projection.Remove(key);
          }
          foreach (var record in all)
          {
            var key = (record.SourceId, record.Kind, record.StateKey);
            if (!_projection.TryGetValue(key, out var existing) || record.Seq > existing.Seq)
              _projection[key] = record.Clone();
            _maxSeq = Math.Max(_maxSeq, record.Seq);
          }
        }
      }
      return (Task<TResponse>)(object)Task.FromResult(new ProtoState.StateOperationStatus
      {
        Success = true,
        Seq = page.BoundarySeq,
      });
    }
    throw new NotSupportedException(request?.GetType().Name);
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
