using System.Security.Cryptography;
using System.Text;

namespace web_srv;

/// <param name="CameraId">Camera the session belongs to.</param>
/// <param name="StreamName">Stream the session was opened for.</param>
/// <param name="OwnerServerId">Camera owner: the Node that executes the session in the linked
/// profile, or the camera's node in the local fallback. A close is addressed to this stored owner
/// and never re-resolved from the camera's current assignment.</param>
/// <param name="MediaMtxServerId">MediaMTX catalog row the session is bound to.</param>
/// <param name="AssignmentRevision">Camera assignment revision at open time.</param>
/// <param name="Owner">Keycloak preferred_username of whoever opened it, empty when authentication
/// is disabled.</param>
/// <param name="SessionId">Opaque owner-side session id used for renew and close in the linked
/// profile. The source URL is kept only on the Node.</param>
/// <param name="LegacySessionPath">Verified Location path for the local direct fallback only (dev
/// and legacy standalone contours with no linked Node). Empty in the linked profile; never
/// carries the source Location through the Site's web path when a Node owns the session.</param>
public sealed record WhepSession(
  string CameraId,
  string StreamName,
  string OwnerServerId,
  string MediaMtxServerId,
  ulong AssignmentRevision,
  string Owner,
  string SessionId,
  bool ManagedByNode,
  string LegacySessionPath);

/// <summary>
/// Seals a WHEP session into the opaque token the browser gets back, and opens it again for renew
/// and close. Any replica can open the token, so the gateway needs no session affinity. For the
/// linked (owner Node) path the token carries only the session id and its binding: camera owner,
/// MediaMTX id and assignment revision; the original Location stays on the Node and is never sent
/// through web. AES-GCM authenticates the contents and keeps them opaque to the browser.
/// </summary>
public sealed class WhepSessionToken
{
  private const int NonceSize = 12;
  private const int TagSize = 16;
  private const int KeySize = 32;
  private const string Version = "v2";

  private readonly byte[] _key;

  private WhepSessionToken(byte[] key) => _key = key;

  /// <exception cref="InvalidOperationException">The key is not base64 of exactly 32 bytes.</exception>
  public static WhepSessionToken FromBase64Key(string base64Key)
  {
    byte[] key;
    try
    {
      key = Convert.FromBase64String(base64Key);
    }
    catch (FormatException)
    {
      throw new InvalidOperationException(
        "Environment variable 'VMS_WHEP_SESSION_KEY' must be base64 of 32 random bytes "
        + "(generate one with: openssl rand -base64 32)");
    }

    if (key.Length != KeySize)
      throw new InvalidOperationException(
        $"Environment variable 'VMS_WHEP_SESSION_KEY' must decode to {KeySize} bytes, got {key.Length} "
        + "(generate one with: openssl rand -base64 32)");

    return new WhepSessionToken(key);
  }

  public string Seal(WhepSession session, DateTime expiresUtc)
  {
    var payload = Encoding.UTF8.GetBytes(string.Join('\n',
      Version,
      new DateTimeOffset(expiresUtc, TimeSpan.Zero).ToUnixTimeSeconds().ToString(),
      session.Owner,
      session.CameraId,
      session.StreamName,
      session.OwnerServerId,
      session.MediaMtxServerId,
      session.AssignmentRevision.ToString(),
      session.SessionId,
      session.ManagedByNode ? "node" : "local",
      session.LegacySessionPath));

    var token = new byte[NonceSize + TagSize + payload.Length];
    var nonce = token.AsSpan(0, NonceSize);
    var tag = token.AsSpan(NonceSize, TagSize);
    var ciphertext = token.AsSpan(NonceSize + TagSize);

    RandomNumberGenerator.Fill(nonce);
    using var aes = new AesGcm(_key, TagSize);
    aes.Encrypt(nonce, payload, ciphertext, tag);

    return ToBase64Url(token);
  }

  /// <summary>
  /// False for anything that is not a live token this key sealed — malformed, tampered with, or
  /// expired all look the same, so a token cannot be probed for which of those it is.
  /// </summary>
  public bool TryOpen(string token, out WhepSession session)
  {
    session = null!;

    if (!TryFromBase64Url(token, out var raw) || raw.Length <= NonceSize + TagSize)
      return false;

    var payload = new byte[raw.Length - NonceSize - TagSize];
    try
    {
      using var aes = new AesGcm(_key, TagSize);
      aes.Decrypt(
        raw.AsSpan(0, NonceSize),
        raw.AsSpan(NonceSize + TagSize),
        raw.AsSpan(NonceSize, TagSize),
        payload);
    }
    catch (CryptographicException)
    {
      return false;
    }

    var fields = Encoding.UTF8.GetString(payload).Split('\n', 11);
    if (fields.Length != 11 || fields[0] != Version)
      return false;

    if (!long.TryParse(fields[1], out var expiresUnix)
        || DateTimeOffset.FromUnixTimeSeconds(expiresUnix) < DateTimeOffset.UtcNow)
      return false;

    if (!ulong.TryParse(fields[7], out var revision))
      return false;

    var owner = fields[2];
    var cameraId = fields[3];
    var streamName = fields[4];
    var ownerServerId = fields[5];
    var mediaMtxServerId = fields[6];
    var sessionId = fields[8];
    var managedByNode = fields[9] switch
    {
      "node" => true,
      "local" => false,
      _ => (bool?)null,
    };
    var legacyPath = fields[10];

    if (managedByNode is null ||
        cameraId.Length == 0 ||
        streamName.Length == 0 ||
        mediaMtxServerId.Length == 0 ||
        sessionId.Length == 0)
      return false;
    if (managedByNode == true && ownerServerId.Length == 0)
      return false;
    if (managedByNode == false && !legacyPath.StartsWith('/'))
      return false;

    session = new WhepSession(
      cameraId, streamName, ownerServerId, mediaMtxServerId, revision, owner,
      sessionId, managedByNode.Value, legacyPath);
    return true;
  }

  private static string ToBase64Url(byte[] bytes) =>
    Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

  private static bool TryFromBase64Url(string value, out byte[] bytes)
  {
    bytes = [];
    if (string.IsNullOrEmpty(value))
      return false;

    var padded = value.Replace('-', '+').Replace('_', '/');
    padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };

    try
    {
      bytes = Convert.FromBase64String(padded);
      return true;
    }
    catch (FormatException)
    {
      return false;
    }
  }
}
