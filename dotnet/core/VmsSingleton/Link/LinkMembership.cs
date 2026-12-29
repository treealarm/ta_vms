using System.Text.Json;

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

/// <summary>
/// Membership and session state belong to VmsCfg's API in the final layout. Plan 47h adds the
/// real join; in 47c this fixture reads a JSON file explicitly named by VMS_LINK_MEMBERSHIP_FILE
/// and keeps session counters in memory. It is not a transport database and is never used unless
/// the link is configured.
/// </summary>
public interface ILinkMembership
{
  Task<LinkMembershipDocument> LoadAsync(CancellationToken ct);
  Task<ulong> NextSessionNumberAsync(string memberId, string membershipId, CancellationToken ct);
}

public sealed class FileLinkMembership(string path) : ILinkMembership
{
  public static readonly JsonSerializerOptions JsonOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true,
  };

  private readonly object _gate = new();
  private readonly Dictionary<string, ulong> _sessionNumbers = new(StringComparer.Ordinal);

  public async Task<LinkMembershipDocument> LoadAsync(CancellationToken ct)
  {
    string json;
    try
    {
      json = await File.ReadAllTextAsync(path, ct);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      throw new InvalidOperationException(
        $"Cannot read link membership fixture '{path}': {ex.Message}", ex);
    }
    LinkMembershipDocument? document;
    try
    {
      document = JsonSerializer.Deserialize<LinkMembershipDocument>(json, JsonOptions);
    }
    catch (JsonException ex)
    {
      throw new InvalidOperationException(
        $"Invalid link membership fixture '{path}': {ex.Message}", ex);
    }
    if (document is null)
      throw new InvalidOperationException($"Invalid link membership fixture '{path}': empty document");
    if (string.IsNullOrWhiteSpace(document.AuthorityId) ||
        string.IsNullOrWhiteSpace(document.Site.Identity) ||
        string.IsNullOrWhiteSpace(document.Site.CertSha256) ||
        string.IsNullOrWhiteSpace(document.Site.LinkAddress))
      throw new InvalidOperationException(
        $"Invalid link membership fixture '{path}': authorityId and site identity/certSha256/linkAddress are required");
    foreach (var member in document.Members)
    {
      if (string.IsNullOrWhiteSpace(member.ServerId) ||
          string.IsNullOrWhiteSpace(member.MembershipId) ||
          string.IsNullOrWhiteSpace(member.LinkId) ||
          string.IsNullOrWhiteSpace(member.Identity) ||
          string.IsNullOrWhiteSpace(member.CertSha256) ||
          string.IsNullOrWhiteSpace(member.ReverseAddress))
        throw new InvalidOperationException(
          $"Invalid link membership fixture '{path}': member '{member.ServerId}' is missing identity, membership, link or address fields");
    }
    return document;
  }

  public Task<ulong> NextSessionNumberAsync(string memberId, string membershipId, CancellationToken ct)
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
}
