using System.Security.Cryptography;
using System.Text;

namespace VmsCfg;

/// <summary>Encrypted envelope stored for a node configuration artifact.</summary>
public sealed record NodeConfigArtifactEnvelope(byte[] WrappedKey, byte[] Nonce, byte[] Ciphertext);

/// <summary>
/// Envelope encryption for node configuration artifacts: a random AES-256-GCM data key encrypts
/// the canonical JSON payload, and the data key is wrapped with the addressed node's RSA public
/// key (OAEP-SHA256). The metadata binding (authority, membership, server, generation, schema,
/// length, plaintext hash) travels as authenticated associated data, so tampering with the
/// descriptor invalidates decryption. The database and fetch callers see only this envelope.
/// </summary>
public static class NodeConfigArtifactCipher
{
  public const int KeySize = 32;
  public const int NonceSize = 12;
  public const int TagSize = 16;

  public static NodeConfigArtifactEnvelope Encrypt(
    byte[] plaintext, string recipientPublicKeyPem, byte[] associatedData)
  {
    if (plaintext.Length == 0)
      throw new ArgumentException("artifact plaintext must not be empty", nameof(plaintext));
    if (string.IsNullOrWhiteSpace(recipientPublicKeyPem))
      throw new InvalidOperationException("recipient public key is missing");
    using var rsa = RSA.Create();
    try
    {
      rsa.ImportFromPem(recipientPublicKeyPem);
    }
    catch (Exception ex) when (ex is ArgumentException or CryptographicException)
    {
      throw new InvalidOperationException("recipient public key is not a valid RSA PEM key", ex);
    }
    if (rsa.KeySize < 2048)
      throw new InvalidOperationException("recipient RSA key must be at least 2048 bits");

    var key = RandomNumberGenerator.GetBytes(KeySize);
    var nonce = RandomNumberGenerator.GetBytes(NonceSize);
    var ciphertext = new byte[plaintext.Length + TagSize];
    var tag = new byte[TagSize];
    try
    {
      using var aes = new AesGcm(key, TagSize);
      aes.Encrypt(nonce, plaintext, ciphertext.AsSpan(0, plaintext.Length), tag, associatedData);
      tag.CopyTo(ciphertext.AsSpan(plaintext.Length));
      var wrappedKey = rsa.Encrypt(key, RSAEncryptionPadding.OaepSHA256);
      return new NodeConfigArtifactEnvelope(wrappedKey, nonce, ciphertext);
    }
    finally
    {
      CryptographicOperations.ZeroMemory(key);
    }
  }

  public static byte[] Decrypt(
    byte[] wrappedKey, byte[] nonce, byte[] ciphertext, byte[] associatedData,
    string recipientPrivateKeyPem)
  {
    if (string.IsNullOrWhiteSpace(recipientPrivateKeyPem))
      throw new InvalidOperationException("recipient private key is missing");
    if (nonce.Length != NonceSize)
      throw new InvalidOperationException("artifact nonce has an unexpected length");
    if (ciphertext.Length < TagSize)
      throw new InvalidOperationException("artifact ciphertext is truncated");
    using var rsa = RSA.Create();
    rsa.ImportFromPem(recipientPrivateKeyPem);
    var key = rsa.Decrypt(wrappedKey, RSAEncryptionPadding.OaepSHA256);
    try
    {
      if (key.Length != KeySize)
        throw new InvalidOperationException("artifact data key has an unexpected length");
      var plaintext = new byte[ciphertext.Length - TagSize];
      using var aes = new AesGcm(key, TagSize);
      aes.Decrypt(
        nonce,
        ciphertext.AsSpan(0, plaintext.Length),
        ciphertext.AsSpan(plaintext.Length, TagSize),
        plaintext,
        associatedData);
      return plaintext;
    }
    finally
    {
      CryptographicOperations.ZeroMemory(key);
    }
  }

  public static byte[] AssociatedData(
    string authorityId, string membershipId, string serverId, long generation,
    int schemaVersion, long length, string sha256) =>
    Encoding.UTF8.GetBytes(
      $"node-config-artifact-v1\n{authorityId}\n{membershipId}\n{serverId}\n" +
      $"{generation}\n{schemaVersion}\n{length}\n{sha256}\n");
}
