using System.Security.Cryptography;
using Grpc.Core;
using Vms.Fs;

namespace VmsSingleton.Link;

/// <summary>One explicitly allowed inter-contour method and the local service kind it reaches.</summary>
public sealed record LinkRoute(string MethodPath, string ServiceKind);

/// <summary>
/// The complete allowlist of methods that may cross the link. The Node serves the same generated
/// gRPC descriptions through typed handlers; anything outside this list is refused before it can
/// reach a handler, and there is no generic byte tunnel or sidecar proxy entry.
/// </summary>
public static class LinkRoutes
{
  public const string GetFsActivity = "/vms.fs.FsService/GetFsActivity";
  public const string ReadArchiveTs = "/vms.fs.FsService/ReadArchiveTs";
  public const string OpenSession = "/vms.link.LinkControl/OpenSession";

  public const string ServiceKindFs = "fs";

  // Bounds applied on both ends of every call independent of the caller's request.
  public const uint MaxGetFsActivityLimit = 1_000;
  public const ulong MaxArchiveTransferBytes = 64UL * 1024 * 1024;

  private static readonly IReadOnlyDictionary<string, LinkRoute> Allowed =
    new Dictionary<string, LinkRoute>(StringComparer.Ordinal)
    {
      [GetFsActivity] = new(GetFsActivity, ServiceKindFs),
      [ReadArchiveTs] = new(ReadArchiveTs, ServiceKindFs),
    };

  public static bool TryGetRoute(string? methodPath, out LinkRoute route)
  {
    if (methodPath is not null && Allowed.TryGetValue(methodPath, out var found))
    {
      route = found;
      return true;
    }
    route = null!;
    return false;
  }

  public static bool IsAllowed(string? methodPath) => TryGetRoute(methodPath, out _);

  public static LinkRoute RequireRoute(string methodPath) =>
    TryGetRoute(methodPath, out var route)
      ? route
      : throw new RpcException(new Status(StatusCode.PermissionDenied, $"link method '{methodPath}' is not allowed"));

  public static uint EffectiveGetFsActivityLimit(uint requested, LinkMembershipScope scope)
  {
    if (requested > MaxGetFsActivityLimit)
      throw new RpcException(new Status(
        StatusCode.InvalidArgument, $"limit exceeds the link maximum of {MaxGetFsActivityLimit}"));
    if (requested > scope.MaxLimit && scope.MaxLimit > 0)
      throw new RpcException(new Status(
        StatusCode.InvalidArgument, $"limit exceeds the member scope maximum of {scope.MaxLimit}"));
    return scope.EffectiveLimit(requested);
  }

  public static ReadArchiveTsRequest FilterReadArchiveTsRequest(
    ReadArchiveTsRequest request, LinkMembershipScope scope)
  {
    if (string.IsNullOrWhiteSpace(request.ClipUid))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "clip_uid is required"));
    if (!scope.AllowsClip(request.ClipUid))
      throw new RpcException(new Status(
        StatusCode.PermissionDenied, $"clip '{request.ClipUid}' is outside the link scope"));
    if (request.Length > MaxArchiveTransferBytes)
      throw new RpcException(new Status(
        StatusCode.InvalidArgument, $"length exceeds the link maximum of {MaxArchiveTransferBytes} bytes"));
    return request;
  }

  public static GetFsActivityRequest FilterGetFsActivityRequest(
    GetFsActivityRequest request, LinkMembershipScope scope)
  {
    var limit = EffectiveGetFsActivityLimit(request.Limit, scope);
    if (limit == request.Limit)
      return request;
    var copy = request.Clone();
    copy.Limit = limit;
    return copy;
  }

  public static GetFsActivityResponse FilterGetFsActivityResponse(
    GetFsActivityResponse response, LinkMembershipScope scope)
  {
    if (scope.CameraIds.Count == 0)
      return response;
    var filtered = new GetFsActivityResponse();
    filtered.Events.AddRange(response.Events.Where(e => scope.AllowsCamera(e.CameraId)));
    return filtered;
  }
}

/// <summary>Validates certificates against the link CA and pinned SHA-256 fingerprints.</summary>
public sealed class LinkTlsMaterial : IDisposable
{
  private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";
  private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

  public System.Security.Cryptography.X509Certificates.X509Certificate2 Certificate { get; }
  public System.Security.Cryptography.X509Certificates.X509Certificate2 Authority { get; }

  private LinkTlsMaterial(
    System.Security.Cryptography.X509Certificates.X509Certificate2 certificate,
    System.Security.Cryptography.X509Certificates.X509Certificate2 authority)
  {
    Certificate = certificate;
    Authority = authority;
  }

  public static LinkTlsMaterial Load(LinkOptions options)
  {
    var certificate = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPemFile(
      options.CertPath, options.KeyPath);
    if (!certificate.HasPrivateKey)
      throw new InvalidOperationException(
        $"Link certificate '{options.CertPath}' has no private key from '{options.KeyPath}'");
    if (OperatingSystem.IsWindows())
    {
      // SChannel needs the key in a persisted/importable form; the PEM import alone is memory-only.
      var imported = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
        certificate.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12), null);
      certificate.Dispose();
      certificate = imported;
    }
    var authority = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(
      File.ReadAllText(options.CaPath));
    return new LinkTlsMaterial(certificate, authority);
  }

  public static string Sha256Fingerprint(System.Security.Cryptography.X509Certificates.X509Certificate2 certificate) =>
    Convert.ToHexString(SHA256.HashData(certificate.RawData));

  public static bool Validate(
    System.Security.Cryptography.X509Certificates.X509Certificate2? certificate,
    System.Security.Cryptography.X509Certificates.X509Certificate2 authority,
    bool client,
    string? expectedSha256 = null)
  {
    if (certificate is null)
      return false;
    var now = DateTime.UtcNow;
    if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
      return false;
    if (!string.IsNullOrWhiteSpace(expectedSha256) &&
        !string.Equals(Sha256Fingerprint(certificate), expectedSha256, StringComparison.OrdinalIgnoreCase))
      return false;

    using var chain = new System.Security.Cryptography.X509Certificates.X509Chain();
    chain.ChainPolicy.TrustMode = System.Security.Cryptography.X509Certificates.X509ChainTrustMode.CustomRootTrust;
    chain.ChainPolicy.CustomTrustStore.Add(authority);
    chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
    chain.ChainPolicy.VerificationFlags = System.Security.Cryptography.X509Certificates.X509VerificationFlags.NoFlag;
    chain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid(client ? ClientAuthOid : ServerAuthOid));
    return chain.Build(certificate);
  }

  public bool ValidateClientCertificate(
    System.Security.Cryptography.X509Certificates.X509Certificate2? certificate,
    System.Security.Cryptography.X509Certificates.X509Chain? _,
    System.Net.Security.SslPolicyErrors __) =>
    Validate(certificate, Authority, client: true);

  public static HttpClient CreateHttpClient(
    string address,
    string expectedServerSha256,
    System.Security.Cryptography.X509Certificates.X509Certificate2 clientCertificate,
    System.Security.Cryptography.X509Certificates.X509Certificate2 authority)
  {
    if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
        !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
      throw new InvalidOperationException($"Link address '{address}' must be an absolute https:// URL");

    var handler = new HttpClientHandler();
    handler.ClientCertificates.Add(clientCertificate);
    handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
      certificate is not null && Validate(
        certificate as System.Security.Cryptography.X509Certificates.X509Certificate2,
        authority, client: false, expectedServerSha256);
    var http = new HttpClient(handler, disposeHandler: true);
    return http;
  }

  public void Dispose()
  {
    Certificate.Dispose();
    Authority.Dispose();
  }
}
