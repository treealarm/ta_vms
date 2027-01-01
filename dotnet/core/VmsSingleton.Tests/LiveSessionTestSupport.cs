using System.Net;
using System.Text;
using Vms.Cfg;
using VmsSingleton.Live;
using CfgMediaMtxServer = Vms.Cfg.MediaMtxServer;

namespace VmsSingleton.Tests;

/// <summary>In-memory stand-in for the Node's local VmsCfg live-session API used by link tests.</summary>
internal sealed class InMemoryLiveSessionBackend : ILiveSessionBackend
{
  private readonly object _gate = new();
  private readonly Dictionary<string, LiveSessionRecord> _sessions = new(StringComparer.Ordinal);

  public CfgMediaMtxServer? Server { get; set; } = new()
  {
    Id = "33333333-3333-3333-3333-333333333333",
    Name = "media",
    Host = "127.0.0.1",
    WebrtcPort = 8889,
    ReadUser = "vms_read",
    ReadPass = "read-secret",
  };

  public bool RenewStillCurrent { get; set; } = true;
  public string RenewDetail { get; set; } = string.Empty;
  public Exception? BeginException { get; set; }
  public Exception? CompleteException { get; set; }
  public Exception? ServerLookupException { get; set; }
  public Func<LiveSessionRecord, bool>? CurrentCheck { get; set; }
  public TimeProvider Time { get; set; } = TimeProvider.System;

  public IReadOnlyCollection<LiveSessionRecord> Sessions
  {
    get { lock (_gate) return _sessions.Values.Select(s => new LiveSessionRecord(s)).ToList(); }
  }

  public Task<LiveSessionRecord> BeginAsync(BeginLiveSessionRequest request, CancellationToken ct)
  {
    if (BeginException is not null)
      throw BeginException;
    var server = Server ?? throw new InvalidOperationException("MediaMTX server not configured");
    var prefix = server.SitePrefix;
    var physical = string.IsNullOrEmpty(prefix)
      ? $"{request.CameraId}/{request.StreamName}"
      : $"{prefix}/{request.CameraId}/{request.StreamName}";
    var now = Time.GetUtcNow().UtcDateTime;
    var lease = Math.Clamp((int)request.LeaseSeconds, 5, 300);
    var record = new LiveSessionRecord
    {
      Found = true,
      SessionId = request.SessionId,
      OwnerServerId = request.OwnerServerId,
      CameraId = request.CameraId,
      StreamName = request.StreamName,
      Owner = request.Owner,
      MediaMtxServerId = server.Id,
      PhysicalPath = physical,
      AssignmentRevision = request.ExpectedAssignmentRevision,
      ServerOrigin = $"http://{server.Host}:{server.WebrtcPort}",
      LocationPath = string.Empty,
      State = "pending",
      ExpiresAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(now.AddSeconds(lease)),
      UpdatedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(now),
    };
    lock (_gate) _sessions[record.SessionId] = record;
    return Task.FromResult(new LiveSessionRecord(record));
  }

  public Task<LiveSessionRecord> CompleteAsync(CompleteLiveSessionRequest request, CancellationToken ct)
  {
    if (CompleteException is not null)
      throw CompleteException;
    lock (_gate)
    {
      if (!_sessions.TryGetValue(request.SessionId, out var row) ||
          !string.Equals(row.OwnerServerId, request.OwnerServerId, StringComparison.Ordinal))
        return Task.FromResult(new LiveSessionRecord { Found = false });
      var prefix = "/" + row.PhysicalPath.Trim('/') + "/";
      if (string.IsNullOrEmpty(request.LocationPath) ||
          !request.LocationPath.StartsWith(prefix, StringComparison.Ordinal))
        throw new InvalidOperationException("Location path is outside the assigned camera path");
      var now = Time.GetUtcNow().UtcDateTime;
      row.LocationPath = request.LocationPath;
      row.State = "open";
      row.CloseDetail = string.Empty;
      row.ExpiresAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
        now.AddSeconds(Math.Clamp((int)request.LeaseSeconds, 5, 300)));
      row.UpdatedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(now);
      return Task.FromResult(new LiveSessionRecord(row));
    }
  }

  public Task<RenewLiveSessionResponse> RenewAsync(RenewLiveSessionRequest request, CancellationToken ct)
  {
    lock (_gate)
    {
      if (!_sessions.TryGetValue(request.SessionId, out var row) ||
          !string.Equals(row.OwnerServerId, request.OwnerServerId, StringComparison.Ordinal))
        return Task.FromResult(new RenewLiveSessionResponse
        {
          Session = new LiveSessionRecord { Found = false },
          StillCurrent = false,
          Detail = "not found",
        });
      var current = RenewStillCurrent && (CurrentCheck?.Invoke(row) ?? true);
      if (!current)
        return Task.FromResult(new RenewLiveSessionResponse
        {
          Session = new LiveSessionRecord(row),
          StillCurrent = false,
          Detail = string.IsNullOrEmpty(RenewDetail) ? "assignment changed" : RenewDetail,
        });
      var now = Time.GetUtcNow().UtcDateTime;
      row.ExpiresAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
        now.AddSeconds(Math.Clamp((int)request.LeaseSeconds, 5, 300)));
      row.UpdatedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(now);
      return Task.FromResult(new RenewLiveSessionResponse
      {
        Session = new LiveSessionRecord(row),
        StillCurrent = true,
      });
    }
  }

  public Task<LiveSessionRecord> CloseAsync(CloseLiveSessionRequest request, CancellationToken ct)
  {
    lock (_gate)
    {
      if (!_sessions.TryGetValue(request.SessionId, out var row) ||
          !string.Equals(row.OwnerServerId, request.OwnerServerId, StringComparison.Ordinal))
        return Task.FromResult(new LiveSessionRecord { Found = false });
      row.State = request.State;
      row.CloseDetail = request.Detail;
      row.UpdatedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
        Time.GetUtcNow().UtcDateTime);
      return Task.FromResult(new LiveSessionRecord(row));
    }
  }

  public Task<LiveSessionRecord> GetAsync(string sessionId, string ownerServerId, CancellationToken ct)
  {
    lock (_gate)
    {
      var row = _sessions.GetValueOrDefault(sessionId);
      if (row is null || !string.Equals(row.OwnerServerId, ownerServerId, StringComparison.Ordinal))
        return Task.FromResult(new LiveSessionRecord { Found = false });
      return Task.FromResult(new LiveSessionRecord(row));
    }
  }

  public Task<ListLiveSessionsResponse> ListAsync(ListLiveSessionsRequest request, CancellationToken ct)
  {
    var now = Time.GetUtcNow().UtcDateTime;
    var response = new ListLiveSessionsResponse();
    lock (_gate)
    {
      foreach (var row in _sessions.Values.OrderBy(s => s.UpdatedAt.ToDateTime()))
      {
        if (!string.IsNullOrEmpty(request.State) && !string.Equals(row.State, request.State, StringComparison.Ordinal))
          continue;
        if (!string.IsNullOrEmpty(request.OwnerServerId) &&
            !string.Equals(row.OwnerServerId, request.OwnerServerId, StringComparison.Ordinal))
          continue;
        if (request.ExpiredOnly && row.ExpiresAt.ToDateTime() > now)
          continue;
        response.Sessions.Add(new LiveSessionRecord(row));
      }
    }
    return Task.FromResult(response);
  }

  public Task<CfgMediaMtxServer?> GetMediaMtxServerAsync(string serverId, CancellationToken ct)
  {
    if (ServerLookupException is not null)
      throw ServerLookupException;
    var server = Server;
    return Task.FromResult(server is not null && string.Equals(server.Id, serverId, StringComparison.OrdinalIgnoreCase)
      ? server
      : null);
  }
}

/// <summary>Scriptable MediaMTX HTTP handler for the owner-side WHEP executor tests.</summary>
internal sealed class InMemoryLiveHttpHandler : HttpMessageHandler
{
  public List<(HttpMethod Method, Uri Uri, string? Authorization, string? ContentType)> Requests { get; } = [];
  public Func<HttpRequestMessage, HttpResponseMessage>? Handler { get; set; }
  public bool DeleteFails { get; set; }
  public string? SessionIdSuffix { get; set; } = "sess-1";

  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
  {
    Requests.Add((
      request.Method,
      request.RequestUri!,
      request.Headers.Authorization?.ToString(),
      request.Content?.Headers.ContentType?.ToString()));
    if (Handler is not null)
      return Task.FromResult(Handler(request));

    if (request.Method == HttpMethod.Delete)
    {
      if (DeleteFails)
        throw new HttpRequestException("media server down");
      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
    if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/whep", StringComparison.Ordinal))
    {
      var path = request.RequestUri.AbsolutePath[..^"/whep".Length];
      var response = new HttpResponseMessage(HttpStatusCode.Created)
      {
        Content = new StringContent("v=0\r\n", Encoding.UTF8, "application/sdp"),
      };
      response.Headers.Location = new Uri($"{path}/whep/{SessionIdSuffix}", UriKind.Relative);
      return Task.FromResult(response);
    }
    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
  }
}
