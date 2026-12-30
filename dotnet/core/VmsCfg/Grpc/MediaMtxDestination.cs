namespace VmsCfg;

/// <summary>
/// The single declarative MediaMTX destination rule of plan 47d: an explicit camera override wins,
/// otherwise the camera's node default, otherwise there is no live destination. A missing or
/// unavailable destination is never replaced automatically. The server catalog's
/// <c>media_mtx_server.server_id</c> is only the set of nodes a server may serve (NULL = shared in
/// this Site), never a default selector.
/// </summary>
public static class MediaMtxDestination
{
  public static bool IsAllowedForNode(string? serverNodeId, string? nodeServerId) =>
    string.IsNullOrWhiteSpace(serverNodeId) ||
    string.Equals(serverNodeId.Trim(), nodeServerId?.Trim(), StringComparison.OrdinalIgnoreCase);

  /// <summary>
  /// Resolves the effective destination id. When <paramref name="isAllowed"/> rejects the chosen
  /// candidate, the result is none rather than falling through to another server.
  /// </summary>
  public static string? ResolveEffectiveServerId(
    string? explicitCameraServerId,
    string? nodeDefaultServerId,
    Func<string, bool>? isAllowed = null)
  {
    var candidate = NonEmpty(explicitCameraServerId) ?? NonEmpty(nodeDefaultServerId);
    if (candidate is null)
      return null;
    return isAllowed is null || isAllowed(candidate) ? candidate : null;
  }

  public static string? NonEmpty(string? value) =>
    string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
