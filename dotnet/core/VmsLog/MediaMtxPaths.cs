namespace VmsLog;

/// <summary>
/// The one physical-path rule for MediaMTX (plan 47g §4): a dedicated server keeps
/// <c>&lt;camera_id&gt;/&lt;stream_name&gt;</c>, while a server explicitly shared between Sites prefixes
/// every path with the Site's durable id: <c>&lt;site_id&gt;/&lt;camera_id&gt;/&lt;stream_name&gt;</c>.
/// Every producer and consumer uses this rule: video_srv publish, VmsUtils reader counts, WHEP on
/// the owner Node. An empty stream name omits the trailing segment.
/// </summary>
public static class MediaMtxPaths
{
  public static string PhysicalPath(string? sitePrefix, string cameraId, string? streamName)
  {
    if (string.IsNullOrWhiteSpace(cameraId))
      throw new ArgumentException("camera id must not be empty", nameof(cameraId));
    EnsureSegment(cameraId, "camera id");
    var stream = streamName?.Trim() ?? string.Empty;
    if (stream.Length > 0)
      EnsureSegment(stream, "stream name");
    var prefix = sitePrefix?.Trim().Trim('/') ?? string.Empty;
    if (prefix.Length > 0)
    {
      EnsureSegment(prefix, "site prefix");
      return stream.Length == 0
        ? $"{prefix}/{cameraId}"
        : $"{prefix}/{cameraId}/{stream}";
    }
    return stream.Length == 0 ? cameraId : $"{cameraId}/{stream}";
  }

  public static void EnsurePrefix(string? sitePrefix)
  {
    var prefix = sitePrefix?.Trim() ?? string.Empty;
    if (prefix.Length == 0)
      return;
    if (prefix.Contains('/') || prefix.Contains('\\') ||
        prefix.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(s => s is "." or ".."))
      throw new InvalidOperationException("MediaMTX site prefix must be a single path segment");
    EnsureSegment(prefix, "site prefix");
  }

  public static void EnsureSegment(string value, string what)
  {
    if (string.IsNullOrWhiteSpace(value) ||
        value is "." or ".." ||
        value.Any(c => c is '/' or '\\' || char.IsControl(c) || char.IsWhiteSpace(c)))
      throw new ArgumentException($"{what} must be a single non-empty path segment");
  }

  /// <summary>
  /// Verifies the Location header MediaMTX returned for a WHEP offer (plan 47g §4): it must be
  /// present, same-origin with the assigned WebRTC endpoint (relative Locations are resolved
  /// against the offer URI), carry no userinfo and stay inside the physical path assigned to the
  /// camera and stream. Without this binding neither SDP is returned nor DELETE sent.
  /// </summary>
  public static bool TryVerifyLocation(
    Uri targetUri, Uri? location, string physicalPath, out Uri absolute, out string error) =>
    TryVerifyLocation(targetUri, location?.OriginalString, physicalPath, out absolute, out error);

  public static bool TryVerifyLocation(
    Uri targetUri, string? rawLocation, string physicalPath, out Uri absolute, out string error)
  {
    absolute = null!;
    error = string.Empty;
    if (string.IsNullOrWhiteSpace(rawLocation))
    {
      error = "Location header is missing";
      return false;
    }
    if (rawLocation.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
    {
      error = "Location contains control or whitespace characters";
      return false;
    }
    // Reject dot segments in the raw Location path before Uri normalizes them away.
    var rawPath = rawLocation.Split('?', 2)[0].Split('#', 2)[0];
    if (rawPath.Split('/').Any(segment => segment is "." or ".."))
    {
      error = "Location path contains traversal segments";
      return false;
    }
    if (!Uri.TryCreate(rawLocation, UriKind.RelativeOrAbsolute, out var location))
    {
      error = "Location is not a valid URL";
      return false;
    }
    try
    {
      absolute = location.IsAbsoluteUri ? location : new Uri(targetUri, location);
    }
    catch (UriFormatException)
    {
      error = "Location is not a valid URL";
      return false;
    }
    if (!string.Equals(absolute.Scheme, targetUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(absolute.Host, targetUri.Host, StringComparison.OrdinalIgnoreCase) ||
        absolute.Port != targetUri.Port ||
        !string.IsNullOrEmpty(absolute.UserInfo))
    {
      error = "Location origin does not match the assigned MediaMTX endpoint";
      return false;
    }
    if (!LocationPathMatches(absolute.AbsolutePath, physicalPath))
    {
      error = "Location path is outside the assigned camera path";
      return false;
    }
    return true;
  }

  /// <summary>True when an absolute URL path names this camera's assigned physical path prefix.</summary>
  public static bool LocationPathMatches(string absolutePath, string physicalPath)
  {
    if (string.IsNullOrEmpty(absolutePath) || !absolutePath.StartsWith('/') ||
        absolutePath.StartsWith("//", StringComparison.Ordinal))
      return false;
    var decoded = Uri.UnescapeDataString(absolutePath);
    var segments = decoded.Split('/');
    if (segments.Any(s => s is "." or ".."))
      return false;
    var expected = "/" + physicalPath.Trim('/') + "/";
    var escapedExpected = "/" + string.Join('/',
      physicalPath.Trim('/').Split('/').Select(Uri.EscapeDataString)) + "/";
    if (!absolutePath.StartsWith(escapedExpected, StringComparison.Ordinal) &&
        !decoded.StartsWith(expected, StringComparison.Ordinal))
      return false;
    return decoded.Length > expected.Length;
  }
}
