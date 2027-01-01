using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Vms.Live;
using VmsLog;
using web_srv.Types.Dto;

namespace web_srv;

public enum WhepProxyOutcome
{
  Success,
  InvalidPath,
  CameraNotFound,
  StreamNotFound,
  NoAssignment,
  StaleAssignment,
  BindingRejected,
  MediaMtxUnavailable,
  // The stream is not carrying video yet. Two ways of arriving at the same state: MediaMTX held
  // the offer waiting for a publisher until we gave up, or it answered 404 because the path is not
  // published at all. Neither is a fault — a stream stopped as idle only starts when a viewer asks
  // — and the honest answer to the browser is "not yet, ask again".
  MediaMtxStreamNotReady,
  InvalidToken,
  CloseUnconfirmed,
}

public enum WhepRenewOutcome
{
  Renewed,
  AssignmentChanged,
  Closed,
  Unavailable,
}

public sealed record WhepOfferResult(
  WhepProxyOutcome Outcome,
  int StatusCode = 0,
  string? ContentType = null,
  byte[]? Body = null,
  string? SessionToken = null,
  string? Detail = null);

public sealed record WhepDeleteResult(WhepProxyOutcome Outcome, int StatusCode = 0, string? Detail = null);

public sealed record WhepRenewResult(WhepRenewOutcome Outcome, uint LeaseSeconds = 0, string? Detail = null);

/// <summary>
/// WHEP gateway for live video. The browser never addresses MediaMTX directly and never supplies
/// a physical path: the external boundary is only `(camera_id, stream_name)`, rights are checked
/// by the caller first, and the physical path is built from the camera's assigned MediaMTX row
/// using the same prefix rule as video_srv and VmsUtils (plan 47g §4).
///
/// In the linked Site profile the signaling executes on the camera owner's Node through the
/// authenticated 47c link: the Node holds the read password and the source Location, records the
/// lease in its local VmsCfg and is the only party that can close the exact session. The token
/// handed to the browser carries the opaque session id and binding, never a source URL. The
/// direct local proxy remains only for the dev/legacy contours with no linked owner Node.
/// </summary>
public sealed class WhepProxyService(
  ICameraManager _manager,
  IHttpClientFactory _httpClientFactory,
  WhepSessionToken _tokens,
  ServerPairRegistry _registry)
{
  public const string MediaMtxHttpClientName = "mediamtx-whep";
  public const int MaxOfferBytes = 256 * 1024;
  public static readonly TimeSpan MediaMtxOfferTimeout = TimeSpan.FromSeconds(6);
  private static readonly TimeSpan LinkedCallTimeout = TimeSpan.FromSeconds(10);
  private static readonly TimeSpan SessionTtl = TimeSpan.FromDays(30);

  public bool TryOpenOwnedSession(string token, string owner, out WhepSession session)
  {
    if (_tokens.TryOpen(token, out session) &&
        string.Equals(session.Owner, owner, StringComparison.Ordinal))
      return true;
    session = null!;
    return false;
  }

  public async Task<WhepOfferResult> CreateOfferAsync(
    string cameraId, string streamName, Stream offerSdpBody, string owner, CancellationToken ct)
  {
    if (!IsSafeSegment(cameraId) || !IsSafeSegment(streamName))
      return new WhepOfferResult(WhepProxyOutcome.InvalidPath, Detail: "camera and stream must be single path segments");

    byte[] offer;
    try
    {
      offer = await ReadLimitedAsync(offerSdpBody, MaxOfferBytes, ct);
    }
    catch (InvalidDataException ex)
    {
      return new WhepOfferResult(WhepProxyOutcome.InvalidPath, Detail: ex.Message);
    }
    if (offer.Length == 0)
      return new WhepOfferResult(WhepProxyOutcome.InvalidPath, Detail: "offer SDP is required");

    CameraSetupDto? camera;
    try
    {
      camera = await _manager.Get(cameraId, ct);
    }
    catch (RpcException)
    {
      return new WhepOfferResult(WhepProxyOutcome.MediaMtxUnavailable, Detail: "camera configuration is unavailable");
    }
    if (camera is null)
      return new WhepOfferResult(WhepProxyOutcome.CameraNotFound);
    var stream = camera.Streams.FirstOrDefault(s =>
      string.Equals(s.StreamName, streamName, StringComparison.Ordinal));
    if (stream is null)
      return new WhepOfferResult(WhepProxyOutcome.StreamNotFound);
    if (!stream.WebRtc || stream.Disabled == true)
      return new WhepOfferResult(WhepProxyOutcome.StreamNotFound, Detail: "stream is not WebRTC-enabled");

    if (!string.IsNullOrWhiteSpace(camera.ServerId) && _registry.IsLiveForwarded(camera.ServerId))
      return await CreateLinkedOfferAsync(camera, streamName, offer, owner, ct);

    return await CreateLocalOfferAsync(camera, streamName, offer, owner, ct);
  }

  private async Task<WhepOfferResult> CreateLinkedOfferAsync(
    CameraSetupDto camera, string streamName, byte[] offer, string owner, CancellationToken ct)
  {
    var ownerServerId = camera.ServerId!;
    if (string.IsNullOrWhiteSpace(camera.EffectiveMediaMtxServerId))
      return new WhepOfferResult(WhepProxyOutcome.NoAssignment, Detail: "camera has no MediaMTX destination");
    if (camera.AssignmentRevision == 0)
      return new WhepOfferResult(WhepProxyOutcome.StaleAssignment, Detail: "camera assignment revision is missing");

    LiveOpenResponse response;
    try
    {
      var client = _registry.GetLiveClient(ownerServerId);
      response = await client.OpenSessionAsync(new LiveOpenRequest
      {
        CameraId = camera.CameraId,
        StreamName = streamName,
        Owner = owner,
        OfferSdp = ByteString.CopyFrom(offer),
        AssignmentRevision = camera.AssignmentRevision,
        ExpectedMediaMtxServerId = camera.EffectiveMediaMtxServerId,
      }, new CallOptions(deadline: DateTime.UtcNow.Add(LinkedCallTimeout), cancellationToken: ct)).ResponseAsync;
    }
    catch (RpcException ex)
    {
      return ex.StatusCode switch
      {
        StatusCode.InvalidArgument => new WhepOfferResult(WhepProxyOutcome.InvalidPath, Detail: ex.Status.Detail),
        StatusCode.NotFound => new WhepOfferResult(WhepProxyOutcome.CameraNotFound, Detail: ex.Status.Detail),
        _ => new WhepOfferResult(WhepProxyOutcome.MediaMtxUnavailable,
          Detail: $"owner node live session service is unavailable: {ex.Status.Detail}"),
      };
    }

    switch (response.Outcome)
    {
      case "ok":
        if (string.IsNullOrEmpty(response.SessionId) ||
            response.Sdp.IsEmpty ||
            !string.Equals(response.CloseState, "open", StringComparison.Ordinal) ||
            !string.Equals(response.OwnerServerId, ownerServerId, StringComparison.Ordinal) ||
            !string.Equals(response.CameraId, camera.CameraId, StringComparison.Ordinal) ||
            !string.Equals(response.MediaMtxServerId, camera.EffectiveMediaMtxServerId, StringComparison.OrdinalIgnoreCase) ||
            response.AssignmentRevision != camera.AssignmentRevision)
          return new WhepOfferResult(WhepProxyOutcome.BindingRejected,
            Detail: "owner node returned no verified session binding");
        break;
      case "invalid_request":
        return new WhepOfferResult(WhepProxyOutcome.InvalidPath, Detail: response.Detail);
      case "camera_not_found":
        return new WhepOfferResult(WhepProxyOutcome.CameraNotFound, Detail: response.Detail);
      case "stream_not_found":
      case "stale_stream":
        return new WhepOfferResult(WhepProxyOutcome.StreamNotFound, Detail: response.Detail);
      case "stale_assignment":
        return new WhepOfferResult(WhepProxyOutcome.StaleAssignment, Detail: response.Detail);
      case "no_assignment":
        return new WhepOfferResult(WhepProxyOutcome.NoAssignment, Detail: response.Detail);
      case "stream_not_ready":
        return new WhepOfferResult(WhepProxyOutcome.MediaMtxStreamNotReady, Detail: response.Detail);
      case "media_mtx_unavailable":
      case "session_store_unavailable":
        return new WhepOfferResult(WhepProxyOutcome.MediaMtxUnavailable, Detail: response.Detail);
      case "binding_failed":
        return new WhepOfferResult(WhepProxyOutcome.BindingRejected, Detail: response.Detail);
      default:
        return new WhepOfferResult(WhepProxyOutcome.BindingRejected,
          Detail: $"unexpected owner node outcome '{response.Outcome}'");
    }

    var sessionId = response.SessionId;
    var token = _tokens.Seal(new WhepSession(
      camera.CameraId,
      streamName,
      response.OwnerServerId,
      response.MediaMtxServerId,
      response.AssignmentRevision,
      owner,
      sessionId,
      ManagedByNode: true,
      LegacySessionPath: string.Empty), DateTime.UtcNow + SessionTtl);
    return new WhepOfferResult(
      WhepProxyOutcome.Success,
      response.HttpStatus,
      string.IsNullOrWhiteSpace(response.ContentType) ? "application/sdp" : response.ContentType,
      response.Sdp.ToByteArray(),
      token);
  }

  private async Task<WhepOfferResult> CreateLocalOfferAsync(
    CameraSetupDto camera, string streamName, byte[] offer, string owner, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(camera.EffectiveMediaMtxServerId))
      return new WhepOfferResult(WhepProxyOutcome.NoAssignment, Detail: "camera has no MediaMTX destination");
    Types.Dto.MediaMtxServerDto? server;
    try
    {
      server = await _manager.GetCameraMediaMtxServer(camera.CameraId, ct);
    }
    catch (RpcException)
    {
      return new WhepOfferResult(WhepProxyOutcome.MediaMtxUnavailable, Detail: "camera configuration is unavailable");
    }
    if (server is null || string.IsNullOrWhiteSpace(server.Host))
      return new WhepOfferResult(WhepProxyOutcome.NoAssignment);
    if (!string.Equals(server.Id, camera.EffectiveMediaMtxServerId, StringComparison.OrdinalIgnoreCase))
      return new WhepOfferResult(WhepProxyOutcome.StaleAssignment, Detail: "MediaMTX assignment changed");

    string physicalPath;
    try
    {
      physicalPath = MediaMtxPaths.PhysicalPath(server.SitePrefix, camera.CameraId, streamName);
    }
    catch (ArgumentException ex)
    {
      return new WhepOfferResult(WhepProxyOutcome.InvalidPath, Detail: ex.Message);
    }

    Uri targetUri;
    try
    {
      targetUri = BuildWhepUri(server, physicalPath);
    }
    catch (UriFormatException)
    {
      return new WhepOfferResult(WhepProxyOutcome.NoAssignment, Detail: "MediaMTX address is invalid");
    }

    using var offerContent = new StreamContent(new MemoryStream(offer));
    offerContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/sdp");
    using var request = new HttpRequestMessage(HttpMethod.Post, targetUri) { Content = offerContent };
    ApplyReadAuthorization(request, server);

    var client = _httpClientFactory.CreateClient(MediaMtxHttpClientName);
    HttpResponseMessage mtxResponse;
    try
    {
      mtxResponse = await client.SendAsync(request, ct);
    }
    catch (HttpRequestException)
    {
      return new WhepOfferResult(WhepProxyOutcome.MediaMtxUnavailable);
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
      return new WhepOfferResult(WhepProxyOutcome.MediaMtxStreamNotReady);
    }

    using (mtxResponse)
    {
      if (mtxResponse.StatusCode == HttpStatusCode.NotFound)
        return new WhepOfferResult(WhepProxyOutcome.MediaMtxStreamNotReady);
      if (!mtxResponse.IsSuccessStatusCode)
        return new WhepOfferResult(
          (int)mtxResponse.StatusCode >= 500
            ? WhepProxyOutcome.MediaMtxUnavailable
            : WhepProxyOutcome.BindingRejected,
          Detail: $"MediaMTX answered HTTP {(int)mtxResponse.StatusCode}");

      var rawLocation = mtxResponse.Headers.TryGetValues("Location", out var locationValues)
        ? locationValues.FirstOrDefault()
        : null;
      if (!MediaMtxPaths.TryVerifyLocation(
            targetUri, rawLocation, physicalPath, out var verified, out var error))
        return new WhepOfferResult(WhepProxyOutcome.BindingRejected,
          Detail: "MediaMTX returned no verified session Location: " + error);

      byte[] body;
      try
      {
        body = await mtxResponse.Content.ReadAsByteArrayAsync(ct);
      }
      catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
      {
        if (ct.IsCancellationRequested)
          throw;
        await TryDeleteLocalAsync(client, server, verified, ct);
        return new WhepOfferResult(WhepProxyOutcome.MediaMtxUnavailable);
      }
      if (body.Length == 0)
      {
        await TryDeleteLocalAsync(client, server, verified, ct);
        return new WhepOfferResult(WhepProxyOutcome.BindingRejected, Detail: "MediaMTX returned an empty SDP answer");
      }

      var token = _tokens.Seal(new WhepSession(
        camera.CameraId,
        streamName,
        camera.ServerId ?? string.Empty,
        server.Id,
        camera.AssignmentRevision,
        owner,
        Guid.NewGuid().ToString("N"),
        ManagedByNode: false,
        LegacySessionPath: verified.PathAndQuery), DateTime.UtcNow + SessionTtl);
      return new WhepOfferResult(
        WhepProxyOutcome.Success,
        (int)mtxResponse.StatusCode,
        mtxResponse.Content.Headers.ContentType?.ToString() ?? "application/sdp",
        body,
        token);
    }
  }

  public async Task<WhepDeleteResult> DeleteSessionAsync(string token, string owner, CancellationToken ct)
  {
    if (!TryOpenOwnedSession(token, owner, out var session))
      return new WhepDeleteResult(WhepProxyOutcome.InvalidToken);
    return await CloseOpenedSessionAsync(session, ct);
  }

  public async Task<WhepDeleteResult> CloseOpenedSessionAsync(WhepSession session, CancellationToken ct)
  {
    if (session.ManagedByNode)
    {
      if (string.IsNullOrWhiteSpace(session.OwnerServerId))
        return new WhepDeleteResult(WhepProxyOutcome.InvalidToken);
      try
      {
        var client = _registry.GetLiveClient(session.OwnerServerId);
        var status = await client.CloseSessionAsync(new LiveSessionRef
        {
          SessionId = session.SessionId,
          OwnerServerId = session.OwnerServerId,
          CameraId = session.CameraId,
        }, new CallOptions(deadline: DateTime.UtcNow.Add(LinkedCallTimeout), cancellationToken: ct)).ResponseAsync;
        return status.Outcome switch
        {
          "ok" when status.State == "closed" =>
            new WhepDeleteResult(WhepProxyOutcome.Success, StatusCodes.Status204NoContent),
          "not_found" =>
            new WhepDeleteResult(WhepProxyOutcome.Success, StatusCodes.Status204NoContent),
          "forbidden" => new WhepDeleteResult(WhepProxyOutcome.InvalidToken),
          "close_unconfirmed" or "closed" =>
            new WhepDeleteResult(WhepProxyOutcome.CloseUnconfirmed,
              StatusCodes.Status502BadGateway, status.CloseDetail),
          _ => new WhepDeleteResult(WhepProxyOutcome.CloseUnconfirmed,
            StatusCodes.Status502BadGateway,
            string.IsNullOrWhiteSpace(status.CloseDetail) ? status.Detail : status.CloseDetail),
        };
      }
      catch (RpcException ex)
      {
        return new WhepDeleteResult(WhepProxyOutcome.CloseUnconfirmed,
          StatusCodes.Status502BadGateway,
          $"owner node is unavailable; close is unconfirmed and will expire: {ex.Status.Detail}");
      }
    }

    return await DeleteLocalSessionAsync(session, ct);
  }

  private async Task<WhepDeleteResult> DeleteLocalSessionAsync(WhepSession session, CancellationToken ct)
  {
    IReadOnlyList<Types.Dto.MediaMtxServerDto> servers;
    try
    {
      servers = await _manager.ListMediaMtxServers(ct);
    }
    catch (RpcException)
    {
      return new WhepDeleteResult(WhepProxyOutcome.CloseUnconfirmed,
        StatusCodes.Status502BadGateway, "configuration is unavailable; close is unconfirmed");
    }
    var server = servers.FirstOrDefault(s =>
      string.Equals(s.Id, session.MediaMtxServerId, StringComparison.Ordinal));
    if (server is null || string.IsNullOrWhiteSpace(server.Host))
      return new WhepDeleteResult(WhepProxyOutcome.CloseUnconfirmed,
        StatusCodes.Status502BadGateway, "assigned MediaMTX server is no longer configured");

    string physicalPath;
    try
    {
      physicalPath = MediaMtxPaths.PhysicalPath(server.SitePrefix, session.CameraId, session.StreamName);
    }
    catch (ArgumentException)
    {
      return new WhepDeleteResult(WhepProxyOutcome.InvalidToken);
    }
    Uri origin = new($"http://{server.Host}:{server.WebrtcPort}");
    if (!Uri.TryCreate(origin, session.LegacySessionPath, out var sessionUri) ||
        !string.Equals(sessionUri.Scheme, origin.Scheme, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(sessionUri.Host, origin.Host, StringComparison.OrdinalIgnoreCase) ||
        sessionUri.Port != origin.Port ||
        !MediaMtxPaths.LocationPathMatches(sessionUri.AbsolutePath, physicalPath))
      return new WhepDeleteResult(WhepProxyOutcome.InvalidToken);

    var client = _httpClientFactory.CreateClient(MediaMtxHttpClientName);
    using var request = new HttpRequestMessage(HttpMethod.Delete, sessionUri);
    ApplyReadAuthorization(request, server);
    try
    {
      using var mtxResponse = await client.SendAsync(request, ct);
      if (mtxResponse.StatusCode == HttpStatusCode.NotFound || mtxResponse.IsSuccessStatusCode)
        return new WhepDeleteResult(WhepProxyOutcome.Success, StatusCodes.Status204NoContent);
      return new WhepDeleteResult(WhepProxyOutcome.CloseUnconfirmed,
        StatusCodes.Status502BadGateway, $"MediaMTX DELETE answered HTTP {(int)mtxResponse.StatusCode}");
    }
    catch (HttpRequestException ex)
    {
      return new WhepDeleteResult(WhepProxyOutcome.CloseUnconfirmed,
        StatusCodes.Status502BadGateway, "MediaMTX is unavailable: " + ex.Message);
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
      return new WhepDeleteResult(WhepProxyOutcome.CloseUnconfirmed,
        StatusCodes.Status502BadGateway, "MediaMTX DELETE timed out");
    }
  }

  public async Task<WhepRenewResult> RenewSessionAsync(WhepSession session, CancellationToken ct)
  {
    if (!session.ManagedByNode)
      return new WhepRenewResult(WhepRenewOutcome.Renewed, 60);
    try
    {
      var client = _registry.GetLiveClient(session.OwnerServerId);
      var status = await client.RenewSessionAsync(new LiveSessionRef
      {
        SessionId = session.SessionId,
        OwnerServerId = session.OwnerServerId,
        CameraId = session.CameraId,
      }, new CallOptions(deadline: DateTime.UtcNow.Add(LinkedCallTimeout), cancellationToken: ct)).ResponseAsync;
      return status.Outcome switch
      {
        "ok" when status.State == "open" =>
          new WhepRenewResult(WhepRenewOutcome.Renewed,
            status.LeaseSeconds > 0 ? status.LeaseSeconds : 60),
        "stale_assignment" =>
          new WhepRenewResult(WhepRenewOutcome.AssignmentChanged, Detail: status.Detail),
        "not_found" or "forbidden" or "closed" or "close_unconfirmed" =>
          new WhepRenewResult(WhepRenewOutcome.Closed, Detail: status.Detail),
        _ => new WhepRenewResult(WhepRenewOutcome.Unavailable, Detail: status.Detail),
      };
    }
    catch (RpcException ex)
    {
      return new WhepRenewResult(WhepRenewOutcome.Unavailable,
        Detail: $"owner node live session service is unavailable: {ex.Status.Detail}");
    }
  }

  private async Task TryDeleteLocalAsync(
    HttpClient client, Types.Dto.MediaMtxServerDto server, Uri verifiedLocation, CancellationToken ct)
  {
    try
    {
      using var request = new HttpRequestMessage(HttpMethod.Delete, verifiedLocation);
      ApplyReadAuthorization(request, server);
      using var _ = await client.SendAsync(request, ct);
    }
    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
    {
      // Best-effort cleanup of a session whose answer could not be used; the close result is
      // already reported as a failed open.
    }
  }

  private static Uri BuildWhepUri(Types.Dto.MediaMtxServerDto server, string physicalPath)
  {
    var escaped = string.Join('/', physicalPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
      .Select(Uri.EscapeDataString));
    return new Uri($"http://{server.Host}:{server.WebrtcPort}/{escaped}/whep");
  }

  private static bool IsSafeSegment(string? value) =>
    !string.IsNullOrWhiteSpace(value) &&
    value is not ("." or "..") &&
    !value.Any(c => c is '/' or '\\' || char.IsControl(c) || char.IsWhiteSpace(c));

  private static async Task<byte[]> ReadLimitedAsync(Stream body, int limit, CancellationToken ct)
  {
    using var buffer = new MemoryStream();
    var chunk = new byte[8192];
    while (true)
    {
      var read = await body.ReadAsync(chunk, ct);
      if (read == 0)
        break;
      if (buffer.Length + read > limit)
        throw new InvalidDataException("offer SDP exceeds the size limit");
      buffer.Write(chunk, 0, read);
    }
    return buffer.ToArray();
  }

  private static void ApplyReadAuthorization(
    HttpRequestMessage request, Types.Dto.MediaMtxServerDto server)
  {
    if (string.IsNullOrWhiteSpace(server.ReadUser))
      return;
    var credentials = Convert.ToBase64String(
      Encoding.UTF8.GetBytes($"{server.ReadUser.Trim()}:{server.ReadPass}"));
    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
  }
}
