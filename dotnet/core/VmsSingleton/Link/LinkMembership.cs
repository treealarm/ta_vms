using System.Text.Json;

namespace VmsSingleton.Link;

/// <summary>The object filter a link member's scope applies in both directions.</summary>
public sealed record LinkMembershipScope
{
  private const int DefaultMaxLimit = 1_000;

  public IReadOnlyList<string> CameraIds { get; init; } = [];
  public IReadOnlyList<string> ClipUids { get; init; } = [];
  public uint MaxLimit { get; init; }

  public bool AllowsCamera(string? cameraId) =>
    CameraIds.Count == 0 || (!string.IsNullOrEmpty(cameraId) && CameraIds.Contains(cameraId, StringComparer.OrdinalIgnoreCase));

  public bool AllowsClip(string? clipUid) =>
    ClipUids.Count == 0 || (!string.IsNullOrEmpty(clipUid) && ClipUids.Contains(clipUid, StringComparer.OrdinalIgnoreCase));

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

  public LinkMember? FindActiveByServiceAppId(string appId) =>
    Members.FirstOrDefault(m => m.Active &&
      m.Services.Values.Any(id => string.Equals(id, appId, StringComparison.OrdinalIgnoreCase)));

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
