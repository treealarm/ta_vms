using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vms.Cfg;

namespace VmsSingleton.Link;

/// <summary>Canonical comparison of link identifiers: GUIDs compare in one textual form and other
/// ids compare case-insensitively after trimming.</summary>
public static class LinkIdentifier
{
  public static string Normalize(string? value)
  {
    if (string.IsNullOrWhiteSpace(value))
      return string.Empty;
    var trimmed = value.Trim();
    return Guid.TryParse(trimmed, out var guid) ? guid.ToString("D") : trimmed;
  }

  public static bool Matches(string? left, string? right) =>
    string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);
}

/// <summary>The object filter a link member's scope applies in both directions. Both axes are
/// intersected: an object must satisfy the camera restriction and the clip restriction.</summary>
public sealed record LinkMembershipScope
{
  private const int DefaultMaxLimit = 1_000;

  public IReadOnlyList<string> CameraIds { get; init; } = [];
  public IReadOnlyList<string> ClipUids { get; init; } = [];
  public uint MaxLimit { get; init; }

  public bool AllowsCamera(string? cameraId) =>
    CameraIds.Count == 0 ||
    (!string.IsNullOrWhiteSpace(cameraId) && CameraIds.Any(id => LinkIdentifier.Matches(id, cameraId)));

  public bool AllowsClip(string? clipUid) =>
    ClipUids.Count == 0 ||
    (!string.IsNullOrWhiteSpace(clipUid) && ClipUids.Any(id => LinkIdentifier.Matches(id, clipUid)));

  public bool AllowsCameraAndClip(string? cameraId, string? clipUid) =>
    AllowsCamera(cameraId) && AllowsClip(clipUid);

  public uint EffectiveLimit(uint requested)
  {
    var max = MaxLimit == 0 ? DefaultMaxLimit : MaxLimit;
    return Math.Min(requested == 0 ? 100u : requested, max);
  }
}

public sealed record LinkSitePeer
{
  public string Identity { get; init; } = "";
  public string CertSha256 { get; init; } = "";
  // The Site link entry the Node opens its outbound control session to.
  public string LinkAddress { get; init; } = "";
}

public sealed record LinkMember
{
  public string ServerId { get; init; } = "";
  public string MembershipId { get; init; } = "";
  public string LinkId { get; init; } = "";
  public string Identity { get; init; } = "";
  public string CertSha256 { get; init; } = "";
  // The Node link entry the Site calls over the reverse path in the LAN.
  public string ReverseAddress { get; init; } = "";
  public bool Active { get; init; }
  // Service kind ("fs", "onvif", ...) -> this member's local Dapr app id.
  public IReadOnlyDictionary<string, string> Services { get; init; } =
    new Dictionary<string, string>(StringComparer.Ordinal);
  public LinkMembershipScope Scope { get; init; } = new();
}

public sealed record LinkMembershipDocument
{
  public string AuthorityId { get; init; } = "";
  public LinkSitePeer Site { get; init; } = new();
  public IReadOnlyList<LinkMember> Members { get; init; } = [];

  /// <summary>All members that declare <paramref name="serviceKind"/> with exactly
  /// <paramref name="appId"/>; route resolution requires exactly one active match.</summary>
  public IReadOnlyList<LinkMember> FindByServiceRoute(string serviceKind, string appId) =>
    Members.Where(m =>
        m.Services.TryGetValue(serviceKind, out var configured) &&
        string.Equals(configured?.Trim(), appId.Trim(), StringComparison.OrdinalIgnoreCase))
      .ToList();

  public bool HasServiceAppIdUnderOtherKind(string serviceKind, string appId) =>
    Members.Any(m => m.Services.Any(kv =>
      !string.Equals(kv.Key, serviceKind, StringComparison.Ordinal) &&
      string.Equals(kv.Value?.Trim(), appId.Trim(), StringComparison.OrdinalIgnoreCase)));

  public LinkMember? FindByServerId(string serverId) =>
    Members.FirstOrDefault(m => string.Equals(m.ServerId, serverId, StringComparison.OrdinalIgnoreCase));

  public LinkMember? FindByIdentity(string identity) =>
    Members.FirstOrDefault(m => string.Equals(m.Identity, identity, StringComparison.Ordinal));
}

/// <summary>One validated membership snapshot plus a revision token that changes whenever the
/// fixture content changes; session monitors wait on this single notification instead of reading
/// the file per chunk.</summary>
public sealed record LinkMembershipSnapshot(LinkMembershipDocument Document, string Revision);

/// <summary>
/// Membership and session state belong to VmsCfg's API: the Site reserves a strictly higher
/// session number before it publishes a session and sends its welcome, and the Node records the
/// accepted maximum before installing a welcome. Plan 47h adds the real join; until then the
/// membership document still comes from the test fixture named by VMS_LINK_MEMBERSHIP_FILE,
/// while production reads and writes the durable session records through
/// <see cref="CfgLinkMembership"/>. The in-memory <see cref="FileLinkMembership"/> implementation
/// remains for in-process transport tests.
/// </summary>
public interface ILinkMembership
{
  Task<LinkMembershipDocument> LoadAsync(CancellationToken ct);

  /// <summary>Site: reserve the next session number for an active membership.</summary>
  Task<ulong> NextSessionNumberAsync(
    string authorityId, string memberId, string membershipId, string linkId, CancellationToken ct);

  /// <summary>
  /// Node: record a welcome's session number as the accepted maximum for an active membership.
  /// Throws when the membership is not current and active or the number is not newer than the
  /// persisted maximum.
  /// </summary>
  Task AcceptSessionNumberAsync(
    string authorityId, string memberId, string membershipId, string linkId,
    ulong sessionNumber, CancellationToken ct);

  async Task<LinkMembershipSnapshot> LoadSnapshotAsync(CancellationToken ct)
  {
    var document = await LoadAsync(ct);
    return new LinkMembershipSnapshot(document, LinkMembershipRevision.FromDocument(document));
  }

  async Task<LinkMembershipSnapshot> WaitForChangeAsync(string knownRevision, CancellationToken ct)
  {
    while (true)
    {
      ct.ThrowIfCancellationRequested();
      await Task.Delay(50, ct);
      var snapshot = await LoadSnapshotAsync(ct);
      if (!string.Equals(snapshot.Revision, knownRevision, StringComparison.Ordinal))
        return snapshot;
    }
  }
}

public static class LinkMembershipRevision
{
  public static string FromDocument(LinkMembershipDocument document) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
      JsonSerializer.Serialize(document, FileLinkMembership.JsonOptions))));
}

public sealed class FileLinkMembership : ILinkMembership, IDisposable
{
  public static readonly JsonSerializerOptions JsonOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true,
  };

  private readonly string _path;
  private readonly TimeSpan _pollInterval;
  private readonly object _gate = new();
  private readonly Dictionary<string, ulong> _sessionNumbers = new(StringComparer.Ordinal);
  private readonly Dictionary<string, ulong> _acceptedSessionNumbers = new(StringComparer.Ordinal);
  private readonly CancellationTokenSource _disposeCts = new();
  private readonly Task _watcher;
  private LinkMembershipSnapshot? _lastSnapshot;
  private Exception? _lastError;
  private TaskCompletionSource _change = new(TaskCreationOptions.RunContinuationsAsynchronously);

  public FileLinkMembership(string path, TimeSpan? pollInterval = null)
  {
    _path = path;
    _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(50);
    _watcher = Task.Run(WatchLoopAsync);
  }

  public async Task<LinkMembershipDocument> LoadAsync(CancellationToken ct) =>
    (await LoadSnapshotAsync(ct)).Document;

  public async Task<LinkMembershipSnapshot> LoadSnapshotAsync(CancellationToken ct)
  {
    string json;
    try
    {
      json = await File.ReadAllTextAsync(_path, ct);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      var error = new InvalidOperationException(
        $"Cannot read link membership fixture '{_path}': {ex.Message}", ex);
      PublishError(error);
      throw error;
    }
    LinkMembershipSnapshot snapshot;
    try
    {
      snapshot = Parse(json);
    }
    catch (InvalidOperationException ex)
    {
      PublishError(ex);
      throw;
    }
    Publish(snapshot);
    return snapshot;
  }

  public async Task<LinkMembershipSnapshot> WaitForChangeAsync(string knownRevision, CancellationToken ct)
  {
    while (true)
    {
      Task waitTask;
      lock (_gate)
      {
        if (_lastError is not null)
          throw new InvalidOperationException(_lastError.Message, _lastError);
        if (_lastSnapshot is not null &&
            !string.Equals(_lastSnapshot.Revision, knownRevision, StringComparison.Ordinal))
          return _lastSnapshot;
        waitTask = _change.Task;
      }
      await waitTask.WaitAsync(ct);
    }
  }

  public Task<ulong> NextSessionNumberAsync(
    string authorityId, string memberId, string membershipId, string linkId, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    lock (_gate)
    {
      var key = $"{membershipId}\n{memberId}";
      _sessionNumbers.TryGetValue(key, out var current);
      var next = current + 1;
      _sessionNumbers[key] = next;
      return Task.FromResult(next);
    }
  }

  public Task AcceptSessionNumberAsync(
    string authorityId, string memberId, string membershipId, string linkId,
    ulong sessionNumber, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    lock (_gate)
    {
      var key = $"{membershipId}\n{memberId}";
      _acceptedSessionNumbers.TryGetValue(key, out var accepted);
      if (sessionNumber == 0 || sessionNumber <= accepted)
        throw new InvalidOperationException(
          $"session number {sessionNumber} is not newer than the accepted maximum {accepted}");
      _acceptedSessionNumbers[key] = sessionNumber;
      return Task.CompletedTask;
    }
  }

  private LinkMembershipSnapshot Parse(string json)
  {
    LinkMembershipDocument? document;
    try
    {
      document = JsonSerializer.Deserialize<LinkMembershipDocument>(json, JsonOptions);
    }
    catch (JsonException ex)
    {
      throw new InvalidOperationException(
        $"Invalid link membership fixture '{_path}': {ex.Message}", ex);
    }
    if (document is null)
      throw new InvalidOperationException($"Invalid link membership fixture '{_path}': empty document");
    if (string.IsNullOrWhiteSpace(document.AuthorityId) ||
        string.IsNullOrWhiteSpace(document.Site.Identity) ||
        string.IsNullOrWhiteSpace(document.Site.CertSha256) ||
        string.IsNullOrWhiteSpace(document.Site.LinkAddress))
      throw new InvalidOperationException(
        $"Invalid link membership fixture '{_path}': authorityId and site identity/certSha256/linkAddress are required");
    foreach (var member in document.Members)
    {
      if (string.IsNullOrWhiteSpace(member.ServerId) ||
          string.IsNullOrWhiteSpace(member.MembershipId) ||
          string.IsNullOrWhiteSpace(member.LinkId) ||
          string.IsNullOrWhiteSpace(member.Identity) ||
          string.IsNullOrWhiteSpace(member.CertSha256) ||
          string.IsNullOrWhiteSpace(member.ReverseAddress))
        throw new InvalidOperationException(
          $"Invalid link membership fixture '{_path}': member '{member.ServerId}' is missing identity, membership, link or address fields");
    }
    var revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    return new LinkMembershipSnapshot(document, revision);
  }

  private void Publish(LinkMembershipSnapshot snapshot)
  {
    TaskCompletionSource? signal = null;
    lock (_gate)
    {
      var changed = _lastSnapshot is null ||
        !string.Equals(_lastSnapshot.Revision, snapshot.Revision, StringComparison.Ordinal) ||
        _lastError is not null;
      _lastSnapshot = snapshot;
      _lastError = null;
      if (changed)
      {
        signal = _change;
        _change = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      }
    }
    signal?.TrySetResult();
  }

  private void PublishError(Exception error)
  {
    TaskCompletionSource? signal = null;
    lock (_gate)
    {
      var changed = _lastError is null || !string.Equals(_lastError.Message, error.Message, StringComparison.Ordinal);
      _lastError = error;
      if (changed)
      {
        signal = _change;
        _change = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      }
    }
    signal?.TrySetResult();
  }

  private async Task WatchLoopAsync()
  {
    var token = _disposeCts.Token;
    while (!token.IsCancellationRequested)
    {
      try
      {
        await Task.Delay(_pollInterval, token);
        var json = await File.ReadAllTextAsync(_path, token);
        Publish(Parse(json));
      }
      catch (OperationCanceledException) when (token.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        PublishError(new InvalidOperationException(
          $"Cannot read link membership fixture '{_path}': {ex.Message}", ex));
      }
      catch (Exception ex)
      {
        PublishError(ex);
      }
    }
  }

  public void Dispose()
  {
    _disposeCts.Cancel();
    try { _watcher.Wait(TimeSpan.FromMilliseconds(200)); } catch (Exception) { }
    _disposeCts.Dispose();
  }
}

/// <summary>
/// Membership document from the test fixture, session numbering from the local VmsCfg API. The
/// Site calls ReserveLinkSession before publishing a session; the Node calls RecordLinkSession
/// before installing a welcome. Both RPCs verify the durable membership record belongs to an
/// active membership matching the authority, member, membership and link ids.
/// </summary>
public sealed class CfgLinkMembership(
  ILinkMembership documents,
  CfgService.CfgServiceClient cfgClient) : ILinkMembership
{
  public Task<LinkMembershipDocument> LoadAsync(CancellationToken ct) => documents.LoadAsync(ct);

  public Task<LinkMembershipSnapshot> LoadSnapshotAsync(CancellationToken ct) =>
    documents.LoadSnapshotAsync(ct);

  public Task<LinkMembershipSnapshot> WaitForChangeAsync(string knownRevision, CancellationToken ct) =>
    documents.WaitForChangeAsync(knownRevision, ct);

  public async Task<ulong> NextSessionNumberAsync(
    string authorityId, string memberId, string membershipId, string linkId, CancellationToken ct)
  {
    var response = await cfgClient.ReserveLinkSessionAsync(
      new LinkSessionReservationRequest
      {
        AuthorityId = authorityId,
        MemberId = memberId,
        MembershipId = membershipId,
        LinkId = linkId,
      },
      cancellationToken: ct);
    if (!response.Success || response.SessionNumber == 0)
      throw new InvalidOperationException(
        $"link session number was not reserved: {response.Message}");
    return response.SessionNumber;
  }

  public async Task AcceptSessionNumberAsync(
    string authorityId, string memberId, string membershipId, string linkId,
    ulong sessionNumber, CancellationToken ct)
  {
    var response = await cfgClient.RecordLinkSessionAsync(
      new RecordLinkSessionRequest
      {
        AuthorityId = authorityId,
        MemberId = memberId,
        MembershipId = membershipId,
        LinkId = linkId,
        SessionNumber = sessionNumber,
      },
      cancellationToken: ct);
    if (!response.Success)
      throw new InvalidOperationException(
        $"link session number {sessionNumber} was not accepted: {response.Message}");
  }
}
