using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Vms.Cfg;
using VmsLog;

namespace VmsCfg;

/// <summary>
/// Durable owner-side WHEP session leases in a Node's local ta_cfg (plan 47g §4). The Node's
/// VmsSingleton is the only caller. Begin re-derives the camera owner, stream, assignment revision,
/// effective MediaMTX destination and physical path from the local slice so a caller cannot name
/// an arbitrary server or path. Complete records the verified same-origin Location before SDP is
/// returned to the browser; Renew only extends an unchanged assignment; Close records the real
/// outcome of a targeted close attempt, including an unconfirmed retry state.
/// </summary>
public sealed partial class LiveSessionStorage(
  IDbContextFactory<VmsCfgDbContext> dbFactory,
  TimeProvider? time = null)
{
  public const string StatePending = "pending";
  public const string StateOpen = "open";
  public const string StateClosing = "closing";
  public const string StateClosed = "closed";
  public const string StateCloseUnconfirmed = "close_unconfirmed";

  public const uint DefaultPendingLeaseSeconds = 30;
  public const uint DefaultOpenLeaseSeconds = 60;
  private const uint MinLeaseSeconds = 5;
  private const uint MaxLeaseSeconds = 300;
  private const int MaxDetailLength = 500;
  private const int MaxSessionIdLength = 128;

  private readonly IDbContextFactory<VmsCfgDbContext> _dbFactory = dbFactory;
  private readonly TimeProvider _time = time ?? TimeProvider.System;

  [GeneratedRegex(@"^[A-Za-z0-9_-]{8,128}$")]
  private static partial Regex SessionIdPattern();

  private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

  public async Task<LiveSessionRecord> BeginAsync(BeginLiveSessionRequest request, CancellationToken ct)
  {
    var sessionId = request.SessionId?.Trim() ?? string.Empty;
    if (!SessionIdPattern().IsMatch(sessionId) || sessionId.Length > MaxSessionIdLength)
      throw new InvalidOperationException("live session id must be 8-128 safe characters");
    if (!Guid.TryParse(request.CameraId, out var cameraGuid))
      throw new InvalidOperationException("camera id must be a UUID");
    var cameraId = cameraGuid.ToString("D");
    var streamName = request.StreamName?.Trim() ?? string.Empty;
    if (streamName.Length == 0)
      throw new InvalidOperationException("stream name must not be empty");
    MediaMtxPaths.EnsureSegment(streamName, "stream name");
    var ownerServerId = request.OwnerServerId?.Trim() ?? string.Empty;
    if (ownerServerId.Length == 0)
      throw new InvalidOperationException("owner server id must not be empty");
    if (request.ExpectedAssignmentRevision == 0)
      throw new InvalidOperationException("expected assignment revision must be positive");

    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    var camera = await db.CameraSetups.AsNoTracking()
      .SingleOrDefaultAsync(c => c.CameraId == cameraId, ct)
      ?? throw new InvalidOperationException("camera not found");
    if (!string.Equals(camera.ServerId, ownerServerId, StringComparison.OrdinalIgnoreCase))
      throw new InvalidOperationException("camera is not owned by this node");
    if ((ulong)Math.Max(0, camera.AssignmentRevision) != request.ExpectedAssignmentRevision)
      throw new InvalidOperationException("camera assignment revision does not match");
    var stream = await db.CameraStreams.AsNoTracking()
      .SingleOrDefaultAsync(s => s.CameraId == cameraId && s.StreamName == streamName, ct)
      ?? throw new InvalidOperationException("stream not found");
    if (!stream.WebRtc || stream.Disabled == true)
      throw new InvalidOperationException("stream is not WebRTC-enabled");

    var node = await db.MediaServerNodes.AsNoTracking()
      .SingleOrDefaultAsync(n => n.ServerId == camera.ServerId, ct);
    var explicitMtx = MediaMtxDestination.NonEmpty(camera.MediaMtxServerId);
    var nodeDefaultMtx = MediaMtxDestination.NonEmpty(node?.MediaMtxServerId);
    var effectiveId = MediaMtxDestination.ResolveEffectiveServerId(explicitMtx, nodeDefaultMtx);
    if (effectiveId is null)
      throw new InvalidOperationException("camera has no MediaMTX assignment");
    if (!Guid.TryParse(effectiveId, out var mtxGuid))
      throw new InvalidOperationException("assigned MediaMTX server id is malformed");
    if (!string.Equals(effectiveId, request.ExpectedMediaMtxServerId, StringComparison.OrdinalIgnoreCase))
      throw new InvalidOperationException("camera MediaMTX assignment changed");
    var mtx = await db.MediaMtxServers.AsNoTracking()
      .SingleOrDefaultAsync(s => s.Id == effectiveId, ct)
      ?? throw new InvalidOperationException("assigned MediaMTX server is not in the local slice");
    if (!MediaMtxDestination.IsAllowedForNode(mtx.ServerId, camera.ServerId))
      throw new InvalidOperationException("MediaMTX server is not allowed for this node");
    if (string.IsNullOrWhiteSpace(mtx.Host) || mtx.WebrtcPort <= 0)
      throw new InvalidOperationException("assigned MediaMTX server has no WebRTC host or port");
    MediaMtxPaths.EnsurePrefix(mtx.SitePrefix);
    var physicalPath = MediaMtxPaths.PhysicalPath(mtx.SitePrefix, cameraId, streamName);
    var origin = $"http://{mtx.Host.Trim()}:{mtx.WebrtcPort}";
    if (origin.Any(char.IsControl) || origin.Any(char.IsWhiteSpace))
      throw new InvalidOperationException("MediaMTX host is malformed");

    var now = UtcNow;
    var record = new DbLiveSession
    {
      SessionId = sessionId,
      OwnerServerId = ownerServerId,
      CameraId = cameraId,
      StreamName = streamName,
      Owner = request.Owner ?? string.Empty,
      MediaMtxServerId = mtxGuid.ToString("D"),
      PhysicalPath = physicalPath,
      AssignmentRevision = camera.AssignmentRevision,
      ServerOrigin = origin,
      LocationPath = string.Empty,
      State = StatePending,
      CloseDetail = string.Empty,
      ExpiresAt = now.AddSeconds(ClampLease(request.LeaseSeconds, DefaultPendingLeaseSeconds)),
      CreatedAt = now,
      UpdatedAt = now,
    };
    db.LiveSessions.Add(record);
    await db.SaveChangesAsync(ct);
    return ToProto(record);
  }

  public async Task<LiveSessionRecord> CompleteAsync(CompleteLiveSessionRequest request, CancellationToken ct)
  {
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    var record = await FindOwnedAsync(db, request.SessionId, request.OwnerServerId, ct);
    if (record is null)
      return new LiveSessionRecord { Found = false };
    if (record.State == StateClosed || record.State == StateCloseUnconfirmed)
      return ToProto(record);
    var location = ValidateLocationPath(record.PhysicalPath, request.LocationPath);
    if (record.State != StatePending && record.State != StateOpen)
      throw new InvalidOperationException($"cannot complete a live session in state '{record.State}'");
    var mismatch = await CurrentMismatchAsync(
      db, record, (ulong)record.AssignmentRevision, record.MediaMtxServerId, ct);
    if (mismatch is not null)
      throw new InvalidOperationException(mismatch);
    var now = UtcNow;
    record.LocationPath = location;
    record.State = StateOpen;
    record.CloseDetail = string.Empty;
    record.ExpiresAt = now.AddSeconds(ClampLease(request.LeaseSeconds, DefaultOpenLeaseSeconds));
    record.UpdatedAt = now;
    await db.SaveChangesAsync(ct);
    return ToProto(record);
  }

  public async Task<RenewLiveSessionResponse> RenewAsync(RenewLiveSessionRequest request, CancellationToken ct)
  {
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    var record = await FindOwnedAsync(db, request.SessionId, request.OwnerServerId, ct);
    if (record is null)
      return new RenewLiveSessionResponse
      {
        Session = new LiveSessionRecord { Found = false },
        StillCurrent = false,
        Detail = "live session not found",
      };
    if (record.State != StateOpen)
      return new RenewLiveSessionResponse
      {
        Session = ToProto(record),
        StillCurrent = false,
        Detail = $"live session is {record.State}",
      };

    if (request.ExpectedAssignmentRevision != (ulong)record.AssignmentRevision)
      return new RenewLiveSessionResponse
      {
        Session = ToProto(record),
        StillCurrent = false,
        Detail = "camera assignment revision changed",
      };
    var mismatch = await CurrentMismatchAsync(
      db, record, request.ExpectedAssignmentRevision, request.ExpectedMediaMtxServerId, ct);
    if (mismatch is not null)
      return new RenewLiveSessionResponse
      {
        Session = ToProto(record),
        StillCurrent = false,
        Detail = mismatch,
      };

    var now = UtcNow;
    record.ExpiresAt = now.AddSeconds(ClampLease(request.LeaseSeconds, DefaultOpenLeaseSeconds));
    record.UpdatedAt = now;
    await db.SaveChangesAsync(ct);
    return new RenewLiveSessionResponse { Session = ToProto(record), StillCurrent = true };
  }

  public async Task<LiveSessionRecord> CloseAsync(CloseLiveSessionRequest request, CancellationToken ct)
  {
    var state = request.State?.Trim() ?? string.Empty;
    if (state is not (StateClosing or StateClosed or StateCloseUnconfirmed))
      throw new InvalidOperationException(
        "close state must be closing, closed or close_unconfirmed");
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    var record = await FindOwnedAsync(db, request.SessionId, request.OwnerServerId, ct);
    if (record is null)
      return new LiveSessionRecord { Found = false };
    record.State = state;
    record.CloseDetail = Truncate(request.Detail);
    record.UpdatedAt = UtcNow;
    await db.SaveChangesAsync(ct);
    return ToProto(record);
  }

  public async Task<LiveSessionRecord> GetAsync(string sessionId, string ownerServerId, CancellationToken ct)
  {
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    var record = await FindOwnedAsync(db, sessionId, ownerServerId, ct);
    return record is null ? new LiveSessionRecord { Found = false } : ToProto(record);
  }

  public async Task<ListLiveSessionsResponse> ListAsync(ListLiveSessionsRequest request, CancellationToken ct)
  {
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    var query = db.LiveSessions.AsNoTracking().AsQueryable();
    if (!string.IsNullOrWhiteSpace(request.State))
      query = query.Where(s => s.State == request.State.Trim());
    if (!string.IsNullOrWhiteSpace(request.OwnerServerId))
      query = query.Where(s => s.OwnerServerId == request.OwnerServerId.Trim());
    if (request.ExpiredOnly)
    {
      var now = UtcNow;
      query = query.Where(s => s.ExpiresAt <= now);
    }
    var rows = await query.OrderBy(s => s.CreatedAt).ThenBy(s => s.SessionId).ToListAsync(ct);
    var response = new ListLiveSessionsResponse();
    response.Sessions.AddRange(rows.Select(ToProto));
    return response;
  }

  /// <summary>
  /// The local camera, assignment revision, effective MediaMTX destination and WebRTC stream must
  /// still be the ones the lease was opened for. Returns null when current, otherwise the reason.
  /// </summary>
  private static async Task<string?> CurrentMismatchAsync(
    VmsCfgDbContext db, DbLiveSession record, ulong expectedRevision, string expectedMediaMtxId,
    CancellationToken ct)
  {
    var camera = await db.CameraSetups.AsNoTracking()
      .SingleOrDefaultAsync(c => c.CameraId == record.CameraId, ct);
    if (camera is null)
      return "camera no longer exists";
    if (!string.Equals(camera.ServerId, record.OwnerServerId, StringComparison.OrdinalIgnoreCase))
      return "camera moved to another node";
    if ((ulong)Math.Max(0, camera.AssignmentRevision) != expectedRevision ||
        (ulong)Math.Max(0, camera.AssignmentRevision) != (ulong)record.AssignmentRevision)
      return "camera assignment revision changed";
    if (!string.Equals(expectedMediaMtxId, record.MediaMtxServerId, StringComparison.OrdinalIgnoreCase))
      return "expected MediaMTX assignment changed";
    var node = await db.MediaServerNodes.AsNoTracking()
      .SingleOrDefaultAsync(n => n.ServerId == camera.ServerId, ct);
    var effective = MediaMtxDestination.ResolveEffectiveServerId(
      MediaMtxDestination.NonEmpty(camera.MediaMtxServerId),
      MediaMtxDestination.NonEmpty(node?.MediaMtxServerId));
    if (!string.Equals(effective, record.MediaMtxServerId, StringComparison.OrdinalIgnoreCase))
      return "effective MediaMTX assignment changed";
    var stream = await db.CameraStreams.AsNoTracking()
      .SingleOrDefaultAsync(s => s.CameraId == record.CameraId && s.StreamName == record.StreamName, ct);
    if (stream is null || !stream.WebRtc || stream.Disabled == true)
      return "stream is no longer WebRTC-enabled";
    return null;
  }

  private static async Task<DbLiveSession?> FindOwnedAsync(
    VmsCfgDbContext db, string? sessionId, string? ownerServerId, CancellationToken ct)
  {
    var id = sessionId?.Trim() ?? string.Empty;
    var owner = ownerServerId?.Trim() ?? string.Empty;
    if (id.Length == 0 || owner.Length == 0)
      return null;
    return await db.LiveSessions.SingleOrDefaultAsync(
      s => s.SessionId == id && s.OwnerServerId == owner, ct);
  }

  private static string ValidateLocationPath(string physicalPath, string? raw)
  {
    var path = raw?.Trim() ?? string.Empty;
    if (path.Length == 0 || !path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
      throw new InvalidOperationException("verified Location path must be an absolute path");
    if (path.Any(c => char.IsControl(c) || c == ' ' || c == '\\'))
      throw new InvalidOperationException("Location path contains invalid characters");
    var withoutQuery = path.Split('?', 2)[0];
    var segments = withoutQuery.Split('/');
    if (segments.Any(s => s is "." or ".."))
      throw new InvalidOperationException("Location path must not traverse directories");
    var expectedPrefix = "/" + physicalPath.Trim('/') + "/";
    if (!withoutQuery.StartsWith(expectedPrefix, StringComparison.Ordinal))
      throw new InvalidOperationException("Location path is outside the assigned camera path");
    return path;
  }

  private static uint ClampLease(uint requested, uint fallback)
  {
    var value = requested == 0 ? fallback : requested;
    return Math.Clamp(value, MinLeaseSeconds, MaxLeaseSeconds);
  }

  private static string Truncate(string? detail)
  {
    if (string.IsNullOrEmpty(detail))
      return string.Empty;
    return detail.Length <= MaxDetailLength ? detail : detail[..MaxDetailLength];
  }

  public static LiveSessionRecord ToProto(DbLiveSession s)
  {
    var record = new LiveSessionRecord
    {
      Found = true,
      SessionId = s.SessionId,
      OwnerServerId = s.OwnerServerId,
      CameraId = s.CameraId,
      StreamName = s.StreamName,
      Owner = s.Owner,
      MediaMtxServerId = s.MediaMtxServerId,
      PhysicalPath = s.PhysicalPath,
      AssignmentRevision = (ulong)Math.Max(0, s.AssignmentRevision),
      ServerOrigin = s.ServerOrigin,
      LocationPath = s.LocationPath,
      State = s.State,
      CloseDetail = s.CloseDetail,
      ExpiresAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
        DateTime.SpecifyKind(s.ExpiresAt, DateTimeKind.Utc)),
      UpdatedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
        DateTime.SpecifyKind(s.UpdatedAt, DateTimeKind.Utc)),
    };
    return record;
  }
}
