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
  // Storage-root inventory/confirmation for the Site's storage form. The request must stay
  // within the node's locally configured storage base (VMS_STORAGE_BASE_PATH).
  public const string ListDirectories = "/vms.fs.FsService/ListDirectories";
  // Internal lookup used by ReadArchiveTs on both boundaries to prove the clip's owner from the
  // FS index before any byte is read; it is not exposed on the Site's local Dapr listener.
  public const string GetRecordingByUid = "/vms.fs.FsService/GetRecordingByUid";
  public const string OpenSession = "/vms.link.LinkControl/OpenSession";
  // Bounded typed reverse-direction readiness probe on the Node's pinned link entry.
  public const string Probe = "/vms.link.LinkControl/Probe";
  // Node -> Site configuration artifact delivery on the Site's link entry, bound to the active
  // session and resolved to a member by the client certificate and membership.
  public const string PrepareNodeConfigArtifact = "/vms.link.LinkControl/PrepareNodeConfigArtifact";
  public const string FetchNodeConfigArtifact = "/vms.link.LinkControl/FetchNodeConfigArtifact";
  // Node -> Site outbound journal delivery and receiver state on the Site's link entry, bound to
  // the active authenticated session.
  public const string DeliverOutboundBatch = "/vms.link.LinkControl/DeliverOutboundBatch";
  public const string GetOutboundStreamState = "/vms.link.LinkControl/GetOutboundStreamState";
  // Node -> Site replaceable state delivery (deltas and snapshot pages) on the Site's link entry.
  public const string DeliverState = "/vms.link.LinkControl/DeliverState";

  public const string ServiceKindFs = "fs";

  // Bounds applied on both ends of every call independent of the caller's request.
  public const uint MaxGetFsActivityLimit = 1_000;
  public const ulong MaxArchiveTransferBytes = 64UL * 1024 * 1024;
  // Bounded admission of data calls per member on each hop; the control stream is not a data call.
  public const int MaxConcurrentCallsPerSession = 8;
  // Contract 47: clock disagreement beyond five seconds is reported in diagnostics.
  public static readonly TimeSpan MaxClockSkew = TimeSpan.FromSeconds(5);
  // A wall-clock step backwards beyond this tolerance means UTC time control was lost.
  public static readonly TimeSpan ClockBackwardTolerance = TimeSpan.FromSeconds(5);

  // Capabilities required by the methods explicitly allowed across the link today. Generation and
  // cursor features are not introduced yet and are not required here.
  public static readonly IReadOnlyList<string> RequiredCapabilities = [ServiceKindFs];

  public static IReadOnlyList<string> MissingCapabilities(IEnumerable<string>? declared)
  {
    var present = new HashSet<string>(declared ?? [], StringComparer.Ordinal);
    return RequiredCapabilities.Where(capability => !present.Contains(capability)).ToList();
  }

  public static void RequireCapabilities(IEnumerable<string>? declared)
  {
    var missing = MissingCapabilities(declared);
    if (missing.Count > 0)
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition,
        $"incompatible link capabilities: missing {string.Join(", ", missing)}"));
  }

  private static readonly IReadOnlyDictionary<string, LinkRoute> Allowed =
    new Dictionary<string, LinkRoute>(StringComparer.Ordinal)
    {
      [GetFsActivity] = new(GetFsActivity, ServiceKindFs),
      [ReadArchiveTs] = new(ReadArchiveTs, ServiceKindFs),
      [GetRecordingByUid] = new(GetRecordingByUid, ServiceKindFs),
      [ListDirectories] = new(ListDirectories, ServiceKindFs),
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

  /// <summary>Resolves exactly one active member by the pair (service kind, target app id).
  /// A target under another kind, a missing declaration, or an ambiguous active pair is refused.</summary>
  public static LinkMember ResolveTargetMember(
    LinkMembershipDocument document, string serviceKind, string targetAppId)
  {
    if (string.IsNullOrWhiteSpace(serviceKind))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "service kind is required"));
    if (string.IsNullOrWhiteSpace(targetAppId))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "target app id is required"));
    var matches = document.FindByServiceRoute(serviceKind, targetAppId);
    var active = matches.Where(m => m.Active).ToList();
    if (active.Count == 0)
    {
      if (matches.Count > 0)
        throw new RpcException(new Status(StatusCode.PermissionDenied, "link membership is not active"));
      if (document.HasServiceAppIdUnderOtherKind(serviceKind, targetAppId))
        throw new RpcException(new Status(
          StatusCode.PermissionDenied,
          $"target '{targetAppId}' is not a linked '{serviceKind}' service"));
      throw new RpcException(new Status(
        StatusCode.NotFound, $"target '{targetAppId}' is not a linked node service"));
    }
    if (active.Count > 1)
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition,
        $"target '{targetAppId}' matches {active.Count} active '{serviceKind}' routes"));
    return active[0];
  }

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
    var clipUid = LinkIdentifier.Normalize(request.ClipUid);
    if (!scope.AllowsClip(clipUid))
      throw new RpcException(new Status(
        StatusCode.PermissionDenied, $"clip '{request.ClipUid}' is outside the link scope"));
    if (request.Length > MaxArchiveTransferBytes)
      throw new RpcException(new Status(
        StatusCode.InvalidArgument, $"length exceeds the link maximum of {MaxArchiveTransferBytes} bytes"));
    if (string.Equals(clipUid, request.ClipUid, StringComparison.Ordinal))
      return request;
    var copy = request.Clone();
    copy.ClipUid = clipUid;
    return copy;
  }

  /// <summary>
  /// A linked directory listing is an inventory lookup for a storage root, never a general remote
  /// file browser: only the node's allowed storage-base tree may be listed across the link.
  /// </summary>
  public static ListDirectoriesRequest FilterListDirectoriesRequest(ListDirectoriesRequest request)
  {
    if (!request.StorageBaseOnly)
      throw new RpcException(new Status(
        StatusCode.PermissionDenied,
        "link directory listings are restricted to the storage base"));
    return request;
  }

  public static GetRecordingByUidRequest FilterGetRecordingByUidRequest(
    GetRecordingByUidRequest request, LinkMembershipScope scope)
  {
    if (request.ClipUids.Count == 0)
      throw new RpcException(new Status(StatusCode.InvalidArgument, "clip_uid is required"));
    var normalized = new List<string>(request.ClipUids.Count);
    var changed = false;
    foreach (var raw in request.ClipUids)
    {
      if (string.IsNullOrWhiteSpace(raw))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "clip_uid is required"));
      var uid = LinkIdentifier.Normalize(raw);
      if (!scope.AllowsClip(uid))
        throw new RpcException(new Status(
          StatusCode.PermissionDenied, $"clip '{raw}' is outside the link scope"));
      normalized.Add(uid);
      if (!string.Equals(uid, raw, StringComparison.Ordinal))
        changed = true;
    }
    if (!changed)
      return request;
    var copy = request.Clone();
    copy.ClipUids.Clear();
    copy.ClipUids.AddRange(normalized);
    return copy;
  }

  public static GetRecordingByUidResponse FilterGetRecordingByUidResponse(
    GetRecordingByUidResponse response, IEnumerable<string> requestedClipUids, LinkMembershipScope scope)
  {
    var requested = requestedClipUids
      .Select(LinkIdentifier.Normalize)
      .ToHashSet(StringComparer.OrdinalIgnoreCase);
    var filtered = new GetRecordingByUidResponse();
    filtered.Recordings.AddRange(response.Recordings.Where(r =>
      requested.Contains(LinkIdentifier.Normalize(r.ClipUid)) &&
      scope.AllowsCameraAndClip(r.CameraId, r.ClipUid)));
    return filtered;
  }

  /// <summary>Requires a recording whose clip matches the requested id and whose owner camera is
  /// proven by the FS index to be inside the member scope. The index owner is the recording's
  /// own camera, never a current camera-to-node assignment.</summary>
  public static Recording RequireAllowedRecording(
    IEnumerable<Recording> recordings, string requestedClipUid, LinkMembershipScope scope)
  {
    var recording = recordings.FirstOrDefault(r => LinkIdentifier.Matches(r.ClipUid, requestedClipUid));
    if (recording is null || string.IsNullOrWhiteSpace(recording.CameraId))
      throw new RpcException(new Status(
        StatusCode.NotFound, "clip not found or its owner cannot be established from the local index"));
    if (!scope.AllowsCameraAndClip(recording.CameraId, recording.ClipUid))
      throw new RpcException(new Status(
        StatusCode.PermissionDenied, $"clip '{requestedClipUid}' is outside the link scope"));
    return recording;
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
    GetFsActivityResponse response, LinkMembershipScope scope, uint effectiveLimit)
  {
    if (effectiveLimit == 0)
      effectiveLimit = scope.EffectiveLimit(0);
    if ((uint)response.Events.Count > effectiveLimit)
      throw new RpcException(new Status(
        StatusCode.ResourceExhausted,
        $"fs activity response returned {response.Events.Count} events, exceeding the link limit of {effectiveLimit}"));
    if (scope.CameraIds.Count == 0 && scope.ClipUids.Count == 0)
      return response;
    var filtered = new GetFsActivityResponse();
    filtered.Events.AddRange(response.Events.Where(e => scope.AllowsCameraAndClip(e.CameraId, e.ClipUid)));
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
    string? expectedSha256 = null) =>
    TryValidate(certificate, authority, client, expectedSha256, out _);

  /// <summary>Validates a peer certificate and returns the combined validity window of the
  /// validated chain (leaf and trusted chain certificates).</summary>
  public static bool TryValidate(
    System.Security.Cryptography.X509Certificates.X509Certificate2? certificate,
    System.Security.Cryptography.X509Certificates.X509Certificate2 authority,
    bool client,
    string? expectedSha256,
    out LinkCertificateBounds bounds)
  {
    bounds = default;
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
    if (!chain.Build(certificate))
      return false;
    bounds = LinkCertificateBounds.FromCertificate(certificate);
    foreach (var element in chain.ChainElements)
    {
      var chainCertificate = element.Certificate;
      if (chainCertificate is not null)
        bounds = LinkCertificateBounds.Combine(bounds, LinkCertificateBounds.FromCertificate(chainCertificate));
    }
    return true;
  }

  /// <summary>Validity window of this side's own certificate and the trust anchor.</summary>
  public LinkCertificateBounds OwnBounds =>
    LinkCertificateBounds.Combine(
      LinkCertificateBounds.FromCertificate(Certificate),
      LinkCertificateBounds.FromCertificate(Authority));

  public bool ValidateClientCertificate(
    System.Security.Cryptography.X509Certificates.X509Certificate2? certificate,
    System.Security.Cryptography.X509Certificates.X509Chain? _,
    System.Net.Security.SslPolicyErrors __) =>
    Validate(certificate, Authority, client: true);

  public static HttpClient CreateHttpClient(
    string address,
    string expectedServerSha256,
    System.Security.Cryptography.X509Certificates.X509Certificate2 clientCertificate,
    System.Security.Cryptography.X509Certificates.X509Certificate2 authority,
    Action<LinkCertificateBounds>? onServerValidated = null)
  {
    if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
        !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
      throw new InvalidOperationException($"Link address '{address}' must be an absolute https:// URL");

    var handler = new HttpClientHandler();
    handler.ClientCertificates.Add(clientCertificate);
    handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
    {
      if (certificate is not System.Security.Cryptography.X509Certificates.X509Certificate2 x509 ||
          !TryValidate(x509, authority, client: false, expectedServerSha256, out var bounds))
        return false;
      onServerValidated?.Invoke(bounds);
      return true;
    };
    var http = new HttpClient(handler, disposeHandler: true);
    return http;
  }

  public void Dispose()
  {
    Certificate.Dispose();
    Authority.Dispose();
  }
}
