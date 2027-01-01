using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Grpc.Core;
using Vms.Cfg;
using Vms.Live;
using VmsLog;
using CfgMediaMtxServer = Vms.Cfg.MediaMtxServer;

namespace VmsSingleton.Live;

public interface ILiveSessionExecutor
{
  Task<LiveOpenResponse> OpenAsync(LiveOpenRequest request, CancellationToken ct);
  Task<LiveSessionStatus> RenewAsync(LiveSessionRef request, CancellationToken ct);
  Task<LiveSessionStatus> CloseAsync(LiveSessionRef request, CancellationToken ct);
  Task SweepAsync(CancellationToken ct);
}

/// <summary>
/// Owner-side WHEP execution on a Node (plan 47g §4). The lease is recorded pending before the
/// MediaMTX POST and completed with the verified same-origin Location before SDP leaves the Node.
/// The read account and source URL never leave this process: the Site works with an opaque session
/// id. Revocation and expiry close the exact stored Location with DELETE — no Control API and no
/// shared server listing are needed; when that fails the lease stays close_unconfirmed and the
/// janitor retries. A session whose Location cannot be verified is never bound and never receives
/// SDP, and no DELETE is sent to an unverified address.
/// </summary>
public sealed class LiveSessionExecutor(
  ILiveSessionBackend backend,
  HttpClient http,
  LiveNodeIdentity identity,
  TimeProvider? time = null,
  ILogger<LiveSessionExecutor>? logger = null) : ILiveSessionExecutor
{
  // Slightly under the 60 s revocation bound so the 5 s janitor sweep lands inside 60 s after
  // the last successful check (renewal heartbeat is every 30 s).
  public const uint OpenLeaseSeconds = 55;
  public const uint PendingLeaseSeconds = 30;
  public static readonly TimeSpan MediaMtxOfferTimeout = TimeSpan.FromSeconds(6);
  public const int MaxOfferBytes = 256 * 1024;

  public const string OutcomeOk = "ok";
  public const string OutcomeInvalidRequest = "invalid_request";
  public const string OutcomeCameraNotFound = "camera_not_found";
  public const string OutcomeStreamNotFound = "stream_not_found";
  public const string OutcomeStaleAssignment = "stale_assignment";
  public const string OutcomeNoAssignment = "no_assignment";
  public const string OutcomeStaleStream = "stale_stream";
  public const string OutcomeStreamNotReady = "stream_not_ready";
  public const string OutcomeMediaMtxUnavailable = "media_mtx_unavailable";
  public const string OutcomeBindingFailed = "binding_failed";
  public const string OutcomeSessionStoreUnavailable = "session_store_unavailable";
  public const string OutcomeNotFound = "not_found";
  public const string OutcomeForbidden = "forbidden";
  public const string OutcomeClosed = "closed";
  public const string OutcomeCloseUnconfirmed = "close_unconfirmed";

  private readonly ILiveSessionBackend _backend = backend;
  private readonly HttpClient _http = http;
  private readonly LiveNodeIdentity _identity = identity;
  private readonly TimeProvider _time = time ?? TimeProvider.System;
  private readonly ILogger<LiveSessionExecutor>? _logger = logger;

  private string OwnServerId => _identity.ServerId;

  public async Task<LiveOpenResponse> OpenAsync(LiveOpenRequest request, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(request.CameraId) ||
        !Guid.TryParse(request.CameraId, out var cameraGuid))
      return OpenFail(OutcomeInvalidRequest, "camera id must be a UUID");
    if (string.IsNullOrWhiteSpace(request.StreamName))
      return OpenFail(OutcomeInvalidRequest, "stream name is required");
    if (request.OfferSdp.Length == 0)
      return OpenFail(OutcomeInvalidRequest, "offer SDP is required");
    if (request.OfferSdp.Length > MaxOfferBytes)
      return OpenFail(OutcomeInvalidRequest, "offer SDP exceeds the size limit");
    if (request.AssignmentRevision == 0)
      return OpenFail(OutcomeInvalidRequest, "assignment revision is required");
    if (string.IsNullOrWhiteSpace(request.ExpectedMediaMtxServerId))
      return OpenFail(OutcomeInvalidRequest, "expected MediaMTX server id is required");

    var sessionId = Guid.NewGuid().ToString("N");
    LiveSessionRecord pending;
    try
    {
      pending = await _backend.BeginAsync(new BeginLiveSessionRequest
      {
        SessionId = sessionId,
        OwnerServerId = OwnServerId,
        CameraId = cameraGuid.ToString("D"),
        StreamName = request.StreamName.Trim(),
        Owner = request.Owner ?? string.Empty,
        ExpectedMediaMtxServerId = request.ExpectedMediaMtxServerId.Trim(),
        ExpectedAssignmentRevision = request.AssignmentRevision,
        LeaseSeconds = PendingLeaseSeconds,
      }, ct);
    }
    catch (RpcException ex)
    {
      return MapBeginFailure(ex);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      _logger?.LogWarning(ex, "Live session begin failed for camera '{CameraId}'", request.CameraId);
      return OpenFail(OutcomeSessionStoreUnavailable, "local VmsCfg live session store is unavailable");
    }
    if (!pending.Found || !string.Equals(pending.State, "pending", StringComparison.Ordinal))
      return OpenFail(OutcomeSessionStoreUnavailable, "pending live session was not recorded");

    CfgMediaMtxServer? server;
    try
    {
      server = await _backend.GetMediaMtxServerAsync(pending.MediaMtxServerId, ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      _logger?.LogWarning(ex, "Reading MediaMTX server '{ServerId}' failed before WHEP open", pending.MediaMtxServerId);
      await TryClosePendingAsync(pending, "closed", "local configuration was unavailable before the MediaMTX call", ct);
      return OpenFail(OutcomeSessionStoreUnavailable, "local VmsCfg is unavailable");
    }
    if (server is null || string.IsNullOrWhiteSpace(server.Host) || server.WebrtcPort <= 0)
    {
      await TryClosePendingAsync(pending, "closed", "assigned MediaMTX server is missing before POST", ct);
      return OpenFail(OutcomeNoAssignment, "assigned MediaMTX server is not in local configuration");
    }
    if (!string.Equals(pending.ServerOrigin, $"http://{server.Host.Trim()}:{server.WebrtcPort}",
          StringComparison.OrdinalIgnoreCase))
    {
      await TryClosePendingAsync(pending, "closed", "assigned MediaMTX origin changed before POST", ct);
      return OpenFail(OutcomeNoAssignment, "MediaMTX origin changed before open");
    }

    Uri targetUri;
    try
    {
      targetUri = BuildWhepUri(pending);
    }
    catch (Exception ex) when (ex is UriFormatException or ArgumentException)
    {
      await TryClosePendingAsync(pending, "closed", "physical path or origin is invalid", ct);
      return OpenFail(OutcomeInvalidRequest, "camera path cannot be addressed on MediaMTX");
    }

    using var offerContent = new StreamContent(new MemoryStream(request.OfferSdp.ToByteArray()));
    offerContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/sdp");
    using var httpRequest = new HttpRequestMessage(HttpMethod.Post, targetUri) { Content = offerContent };
    ApplyAuthorization(httpRequest, server);

    HttpResponseMessage response;
    try
    {
      response = await _http.SendAsync(httpRequest, ct);
    }
    catch (HttpRequestException ex)
    {
      _logger?.LogWarning(ex, "MediaMTX WHEP POST failed for '{Path}'", pending.PhysicalPath);
      await TryClosePendingAsync(pending, "closed", "MediaMTX WHEP POST could not be sent", ct);
      return OpenFail(OutcomeMediaMtxUnavailable, "MediaMTX is unavailable");
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
      await TryClosePendingAsync(pending, "closed", "MediaMTX WHEP POST timed out waiting for publisher", ct);
      return OpenFail(OutcomeStreamNotReady, "MediaMTX did not answer the offer in time");
    }

    using (response)
    {
      if (response.StatusCode == HttpStatusCode.NotFound)
      {
        await TryClosePendingAsync(pending, "closed", "path is not published", ct);
        return OpenFail(OutcomeStreamNotReady, "stream is not published yet");
      }
      if (!response.IsSuccessStatusCode)
      {
        var detail = $"MediaMTX answered HTTP {(int)response.StatusCode}";
        await TryClosePendingAsync(pending, "closed", detail, ct);
        var outcome = (int)response.StatusCode >= 500
          ? OutcomeMediaMtxUnavailable
          : OutcomeBindingFailed;
        return OpenFail(outcome, detail);
      }

      var rawLocation = response.Headers.TryGetValues("Location", out var locationValues)
        ? locationValues.FirstOrDefault()
        : null;
      if (!MediaMtxPaths.TryVerifyLocation(targetUri, rawLocation, pending.PhysicalPath,
            out var verifiedLocation, out var locationError))
      {
        // No verified binding: never return SDP and never send DELETE to an unverified address.
        await TryClosePendingAsync(pending, "close_unconfirmed",
          "unverified Location: " + locationError, ct);
        return OpenFail(OutcomeBindingFailed, "MediaMTX returned no verified session Location");
      }

      byte[] body;
      try
      {
        body = await response.Content.ReadAsByteArrayAsync(ct);
      }
      catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
      {
        await CloseVerifiedAsync(pending, server, verifiedLocation,
          "SDP answer could not be read after POST", CancellationToken.None);
        if (ct.IsCancellationRequested)
          throw;
        return OpenFail(OutcomeMediaMtxUnavailable, "MediaMTX answer was interrupted");
      }
      if (body.Length == 0)
      {
        await CloseVerifiedAsync(pending, server, verifiedLocation,
          "MediaMTX returned an empty SDP answer", ct);
        return OpenFail(OutcomeBindingFailed, "MediaMTX returned an empty SDP answer");
      }

      LiveSessionRecord completed;
      try
      {
        completed = await _backend.CompleteAsync(new CompleteLiveSessionRequest
        {
          SessionId = pending.SessionId,
          OwnerServerId = OwnServerId,
          LocationPath = verifiedLocation.PathAndQuery,
          LeaseSeconds = OpenLeaseSeconds,
        }, ct);
      }
      catch (Exception ex)
      {
        // The POST created a session; its result could not be durably bound. Close that exact
        // session before returning anything, and never return SDP.
        _logger?.LogWarning(ex, "Recording verified live session binding failed for '{Path}'",
          pending.PhysicalPath);
        var closed = await CloseVerifiedAsync(pending, server, verifiedLocation,
          "verified binding could not be recorded", CancellationToken.None);
        if (ex is OperationCanceledException)
          throw;
        return OpenFail(closed
            ? OutcomeBindingFailed
            : OutcomeSessionStoreUnavailable,
          closed
            ? "session binding could not be recorded; source session was closed"
            : "session binding could not be recorded and source close is unconfirmed");
      }
      if (!completed.Found || !string.Equals(completed.State, "open", StringComparison.Ordinal))
      {
        await CloseVerifiedAsync(pending, server, verifiedLocation,
          "live session binding was not saved as open", ct);
        return OpenFail(OutcomeBindingFailed, "live session binding was not saved");
      }

      return new LiveOpenResponse
      {
        Outcome = OutcomeOk,
        SessionId = completed.SessionId,
        OwnerServerId = OwnServerId,
        CameraId = completed.CameraId,
        MediaMtxServerId = completed.MediaMtxServerId,
        PhysicalPath = completed.PhysicalPath,
        AssignmentRevision = completed.AssignmentRevision,
        HttpStatus = (int)response.StatusCode,
        ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/sdp",
        Sdp = Google.Protobuf.ByteString.CopyFrom(body),
        CloseState = completed.State,
        LeaseSeconds = OpenLeaseSeconds,
      };
    }
  }

  public async Task<LiveSessionStatus> RenewAsync(LiveSessionRef request, CancellationToken ct)
  {
    var (lease, error) = await LoadOwnedAsync(request, ct);
    if (error is not null)
      return error;
    if (!string.Equals(lease!.State, "open", StringComparison.Ordinal))
      return StatusFromRecord(lease, lease.State == "closed" ? OutcomeClosed : OutcomeCloseUnconfirmed,
        "live session is " + lease.State);

    RenewLiveSessionResponse renewed;
    try
    {
      renewed = await _backend.RenewAsync(new RenewLiveSessionRequest
      {
        SessionId = lease.SessionId,
        OwnerServerId = OwnServerId,
        ExpectedMediaMtxServerId = lease.MediaMtxServerId,
        ExpectedAssignmentRevision = lease.AssignmentRevision,
        LeaseSeconds = OpenLeaseSeconds,
      }, ct);
    }
    catch (RpcException ex)
    {
      return new LiveSessionStatus
      {
        Outcome = OutcomeSessionStoreUnavailable,
        Detail = ex.Status.Detail,
        SessionId = lease.SessionId,
        OwnerServerId = OwnServerId,
        CameraId = lease.CameraId,
        State = lease.State,
      };
    }
    if (!renewed.StillCurrent || !renewed.Session.Found)
    {
      // The camera was reassigned or its stream is no longer WebRTC-enabled: close this exact
      // session at its stored source Location.
      var closed = await CloseAtSourceAsync(lease, renewed.Detail, ct);
      return StatusFromRecord(
        closed.Record,
        closed.Closed ? OutcomeStaleAssignment : OutcomeCloseUnconfirmed,
        renewed.Detail);
    }
    return StatusFromRecord(renewed.Session, OutcomeOk, string.Empty);
  }

  public async Task<LiveSessionStatus> CloseAsync(LiveSessionRef request, CancellationToken ct)
  {
    var (lease, error) = await LoadOwnedAsync(request, ct);
    if (error is not null)
      return error;
    if (string.Equals(lease!.State, "closed", StringComparison.Ordinal))
      return StatusFromRecord(lease, OutcomeOk, "live session is already closed");
    if (string.Equals(lease.State, "pending", StringComparison.Ordinal) &&
        string.IsNullOrEmpty(lease.LocationPath))
    {
      var unconfirmed = await UpdateCloseStateAsync(
        lease, "close_unconfirmed",
        "pending session has no verified Location; targeted close is impossible", ct);
      return StatusFromRecord(unconfirmed, OutcomeCloseUnconfirmed,
        "pending session has no verified Location");
    }
    var closed = await CloseAtSourceAsync(lease, "client requested close", ct);
    return StatusFromRecord(
      closed.Record,
      closed.Closed ? OutcomeOk : OutcomeCloseUnconfirmed,
      closed.Detail);
  }

  public async Task SweepAsync(CancellationToken ct)
  {
    // Expired open/pending leases must be closed; closing/close_unconfirmed retry regardless of
    // their original expiry so recovery of MediaMTX or local config converges without waiting.
    var due = new List<LiveSessionRecord>();
    foreach (var request in new[]
             {
               new ListLiveSessionsRequest { State = "pending", ExpiredOnly = true, OwnerServerId = OwnServerId },
               new ListLiveSessionsRequest { State = "open", ExpiredOnly = true, OwnerServerId = OwnServerId },
               new ListLiveSessionsRequest { State = "closing", OwnerServerId = OwnServerId },
               new ListLiveSessionsRequest { State = "close_unconfirmed", OwnerServerId = OwnServerId },
             })
    {
      try
      {
        var page = await _backend.ListAsync(request, ct);
        due.AddRange(page.Sessions);
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        _logger?.LogWarning(ex, "Listing live sessions in state '{State}' failed", request.State);
      }
    }

    foreach (var lease in due)
    {
      if (ct.IsCancellationRequested)
        return;
      try
      {
        if (string.Equals(lease.State, "pending", StringComparison.Ordinal) &&
            string.IsNullOrEmpty(lease.LocationPath))
        {
          await UpdateCloseStateAsync(
            lease, "close_unconfirmed",
            "pending lease expired without a verified Location; targeted close is impossible", ct);
          continue;
        }
        await CloseAtSourceAsync(lease, "lease expired or close retry", ct);
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        _logger?.LogWarning(ex, "Closing expired live session '{SessionId}' failed", lease.SessionId);
      }
    }
  }

  private async Task<(LiveSessionRecord Record, bool Closed, string Detail)> CloseAtSourceAsync(
    LiveSessionRecord lease, string reason, CancellationToken ct)
  {
    if (string.IsNullOrEmpty(lease.LocationPath))
    {
      var detail = "no verified Location recorded; targeted close is impossible";
      var record = await UpdateCloseStateAsync(lease, "close_unconfirmed", detail, ct);
      return (record, false, detail);
    }
    if (!TryParseStoredLocation(lease, out var locationUri, out var locationError))
    {
      var record = await UpdateCloseStateAsync(lease, "close_unconfirmed",
        "stored Location failed verification: " + locationError, ct);
      return (record, false, "stored Location failed verification: " + locationError);
    }

    var closing = await UpdateCloseStateAsync(lease, "closing", reason, ct);
    CfgMediaMtxServer? server;
    try
    {
      server = await _backend.GetMediaMtxServerAsync(closing.MediaMtxServerId, ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      var detail = "local configuration is unavailable while closing";
      _logger?.LogWarning(ex, "Reading MediaMTX server for close failed");
      var record = await UpdateCloseStateAsync(closing, "close_unconfirmed", detail, ct);
      return (record, false, detail);
    }
    if (server is null || string.IsNullOrWhiteSpace(server.Host))
    {
      var detail = "assigned MediaMTX server is not in local configuration";
      var record = await UpdateCloseStateAsync(closing, "close_unconfirmed", detail, ct);
      return (record, false, detail);
    }

    using var request = new HttpRequestMessage(HttpMethod.Delete, locationUri);
    ApplyAuthorization(request, server);
    try
    {
      using var response = await _http.SendAsync(request, ct);
      if (response.StatusCode == HttpStatusCode.NotFound || response.IsSuccessStatusCode)
      {
        var detail = response.StatusCode == HttpStatusCode.NotFound
          ? "session already absent at source"
          : "closed at source";
        var record = await UpdateCloseStateAsync(closing, "closed", detail, ct);
        return (record, true, detail);
      }
      var failed = $"MediaMTX DELETE answered HTTP {(int)response.StatusCode}";
      _logger?.LogWarning("Live session '{SessionId}' close is unconfirmed: {Detail}", lease.SessionId, failed);
      var unconfirmed = await UpdateCloseStateAsync(closing, "close_unconfirmed", failed, ct);
      return (unconfirmed, false, failed);
    }
    catch (HttpRequestException ex)
    {
      var detail = "MediaMTX is unavailable: " + ex.Message;
      _logger?.LogWarning(ex, "Live session '{SessionId}' close is unconfirmed", lease.SessionId);
      var record = await UpdateCloseStateAsync(closing, "close_unconfirmed", detail, ct);
      return (record, false, detail);
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
      var detail = "MediaMTX DELETE timed out";
      _logger?.LogWarning("Live session '{SessionId}' close is unconfirmed: {Detail}", lease.SessionId, detail);
      var record = await UpdateCloseStateAsync(closing, "close_unconfirmed", detail, ct);
      return (record, false, detail);
    }
  }

  private async Task<bool> CloseVerifiedAsync(
    LiveSessionRecord pending, CfgMediaMtxServer server, Uri verifiedLocation, string reason,
    CancellationToken ct)
  {
    var lease = new LiveSessionRecord(pending)
    {
      LocationPath = verifiedLocation.PathAndQuery,
      ServerOrigin = pending.ServerOrigin,
    };
    var closed = await CloseVerifiedWithServerAsync(lease, server, reason, ct);
    return closed;
  }

  private async Task<bool> CloseVerifiedWithServerAsync(
    LiveSessionRecord lease, CfgMediaMtxServer server, string reason, CancellationToken ct)
  {
    var closing = await UpdateCloseStateAsync(lease, "closing", reason, ct);
    var uri = new Uri(new Uri(closing.ServerOrigin), closing.LocationPath);
    using var request = new HttpRequestMessage(HttpMethod.Delete, uri);
    ApplyAuthorization(request, server);
    try
    {
      using var response = await _http.SendAsync(request, ct);
      if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
      {
        await UpdateCloseStateAsync(closing, "closed", "closed after failed bind", ct);
        return true;
      }
      await UpdateCloseStateAsync(closing, "close_unconfirmed",
        $"MediaMTX DELETE answered HTTP {(int)response.StatusCode}", ct);
      return false;
    }
    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
    {
      if (ex is OperationCanceledException && ct.IsCancellationRequested)
        throw;
      await UpdateCloseStateAsync(closing, "close_unconfirmed",
        "MediaMTX DELETE failed: " + ex.Message, ct);
      return false;
    }
  }

  private async Task TryClosePendingAsync(
    LiveSessionRecord pending, string state, string detail, CancellationToken ct)
  {
    try
    {
      await _backend.CloseAsync(new CloseLiveSessionRequest
      {
        SessionId = pending.SessionId,
        OwnerServerId = OwnServerId,
        State = state,
        Detail = detail,
      }, ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      _logger?.LogWarning(ex, "Recording pending live session outcome failed");
    }
  }

  private async Task<LiveSessionRecord> UpdateCloseStateAsync(
    LiveSessionRecord lease, string state, string detail, CancellationToken ct)
  {
    try
    {
      var updated = await _backend.CloseAsync(new CloseLiveSessionRequest
      {
        SessionId = lease.SessionId,
        OwnerServerId = OwnServerId,
        State = state,
        Detail = detail,
      }, ct);
      if (updated.Found)
      {
        // A pending row in local storage does not know the just-verified Location yet when a
        // failed bind is being closed; keep that in-memory binding for the DELETE target.
        if (string.IsNullOrEmpty(updated.LocationPath) && !string.IsNullOrEmpty(lease.LocationPath))
          updated.LocationPath = lease.LocationPath;
        if (string.IsNullOrEmpty(updated.ServerOrigin) && !string.IsNullOrEmpty(lease.ServerOrigin))
          updated.ServerOrigin = lease.ServerOrigin;
        return updated;
      }
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      _logger?.LogWarning(ex, "Recording live session state '{State}' failed", state);
    }
    return new LiveSessionRecord(lease) { State = state, CloseDetail = detail };
  }

  private async Task<(LiveSessionRecord? Lease, LiveSessionStatus? Error)> LoadOwnedAsync(
    LiveSessionRef request, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(request.SessionId))
      return (null, new LiveSessionStatus { Outcome = OutcomeInvalidRequest, Detail = "session id is required" });
    if (!string.Equals(request.OwnerServerId, OwnServerId, StringComparison.Ordinal))
      return (null, new LiveSessionStatus
      {
        Outcome = OutcomeForbidden,
        Detail = "session belongs to another owner node",
        SessionId = request.SessionId,
      });
    LiveSessionRecord lease;
    try
    {
      lease = await _backend.GetAsync(request.SessionId, OwnServerId, ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      return (null, new LiveSessionStatus
      {
        Outcome = OutcomeSessionStoreUnavailable,
        Detail = ex.Message,
        SessionId = request.SessionId,
      });
    }
    if (!lease.Found)
      return (null, new LiveSessionStatus
      {
        Outcome = OutcomeNotFound,
        Detail = "live session not found",
        SessionId = request.SessionId,
      });
    if (!string.IsNullOrWhiteSpace(request.CameraId) &&
        !string.Equals(request.CameraId, lease.CameraId, StringComparison.OrdinalIgnoreCase))
      return (null, new LiveSessionStatus
      {
        Outcome = OutcomeForbidden,
        Detail = "session does not belong to this camera",
        SessionId = request.SessionId,
        OwnerServerId = OwnServerId,
      });
    return (lease, null);
  }

  private static LiveOpenResponse OpenFail(string outcome, string detail) => new()
  {
    Outcome = outcome,
    Detail = detail,
    HttpStatus = outcome switch
    {
      OutcomeStreamNotReady => StatusCodes.Status503ServiceUnavailable,
      OutcomeMediaMtxUnavailable => StatusCodes.Status502BadGateway,
      OutcomeCameraNotFound or OutcomeStreamNotFound or OutcomeNoAssignment => StatusCodes.Status404NotFound,
      OutcomeStaleAssignment or OutcomeStaleStream => StatusCodes.Status409Conflict,
      OutcomeSessionStoreUnavailable => StatusCodes.Status503ServiceUnavailable,
      OutcomeBindingFailed => StatusCodes.Status502BadGateway,
      _ => StatusCodes.Status400BadRequest,
    },
  };

  private static LiveSessionStatus StatusFromRecord(
    LiveSessionRecord record, string outcome, string detail) => new()
  {
    Outcome = outcome,
    Detail = detail,
    SessionId = record.SessionId,
    OwnerServerId = record.OwnerServerId,
    CameraId = record.CameraId,
    MediaMtxServerId = record.MediaMtxServerId,
    AssignmentRevision = record.AssignmentRevision,
    State = record.State,
    CloseDetail = record.CloseDetail,
    LeaseSeconds = OpenLeaseSeconds,
  };

  private static LiveOpenResponse MapBeginFailure(RpcException ex) => ex.StatusCode switch
  {
    StatusCode.InvalidArgument => OpenFail(OutcomeInvalidRequest, ex.Status.Detail),
    StatusCode.NotFound => MapNotFoundException(ex.Status.Detail),
    StatusCode.FailedPrecondition => MapPreconditionFailure(ex.Status.Detail),
    _ => OpenFail(OutcomeSessionStoreUnavailable, ex.Status.Detail),
  };

  private static LiveOpenResponse MapNotFoundException(string detail)
  {
    if (detail.Contains("stream", StringComparison.OrdinalIgnoreCase))
      return OpenFail(OutcomeStreamNotFound, detail);
    return OpenFail(OutcomeCameraNotFound, detail);
  }

  private static LiveOpenResponse MapPreconditionFailure(string detail)
  {
    if (detail.Contains("assignment revision", StringComparison.OrdinalIgnoreCase) ||
        detail.Contains("MediaMTX assignment changed", StringComparison.OrdinalIgnoreCase))
      return OpenFail(OutcomeStaleAssignment, detail);
    if (detail.Contains("MediaMTX assignment", StringComparison.OrdinalIgnoreCase) ||
        detail.Contains("MediaMTX server", StringComparison.OrdinalIgnoreCase))
      return OpenFail(OutcomeNoAssignment, detail);
    if (detail.Contains("WebRTC", StringComparison.OrdinalIgnoreCase))
      return OpenFail(OutcomeStaleStream, detail);
    if (detail.Contains("owned", StringComparison.OrdinalIgnoreCase))
      return OpenFail(OutcomeCameraNotFound, detail);
    return OpenFail(OutcomeNoAssignment, detail);
  }

  private static Uri BuildWhepUri(LiveSessionRecord lease)
  {
    var segments = lease.PhysicalPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
      .Select(Uri.EscapeDataString);
    var origin = lease.ServerOrigin.TrimEnd('/');
    return new Uri($"{origin}/{string.Join('/', segments)}/whep");
  }

  private static void ApplyAuthorization(HttpRequestMessage request, CfgMediaMtxServer server)
  {
    if (string.IsNullOrWhiteSpace(server.ReadUser))
      return;
    var credentials = Convert.ToBase64String(
      Encoding.UTF8.GetBytes($"{server.ReadUser.Trim()}:{server.ReadPass}"));
    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
  }

  private static bool TryParseStoredLocation(
    LiveSessionRecord lease, out Uri absolute, out string error)
  {
    absolute = null!;
    error = string.Empty;
    if (string.IsNullOrEmpty(lease.LocationPath) ||
        !lease.LocationPath.StartsWith('/') ||
        lease.LocationPath.StartsWith("//", StringComparison.Ordinal))
    {
      error = "Location path is not absolute";
      return false;
    }
    if (lease.LocationPath.Any(c => char.IsControl(c) || c == ' ' || c == '\\'))
    {
      error = "Location path contains invalid characters";
      return false;
    }
    if (!Uri.TryCreate(lease.ServerOrigin, UriKind.Absolute, out var origin) ||
        !string.Equals(origin.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
    {
      error = "stored server origin is invalid";
      return false;
    }
    try
    {
      absolute = new Uri(origin, lease.LocationPath);
    }
    catch (UriFormatException)
    {
      error = "stored Location cannot be parsed";
      return false;
    }
    if (!string.Equals(absolute.Scheme, origin.Scheme, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(absolute.Host, origin.Host, StringComparison.OrdinalIgnoreCase) ||
        absolute.Port != origin.Port ||
        !MediaMtxPaths.LocationPathMatches(absolute.AbsolutePath, lease.PhysicalPath))
    {
      error = "stored Location is outside the assigned server or camera path";
      return false;
    }
    return true;
  }

}
