using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vms.Fs;
using VmsSingleton.Link;
using VmsLog;

namespace VmsSingleton.Tests;

[CollectionDefinition("link-transport", DisableParallelization = true)]
public sealed class LinkTransportCollection;

internal static class LinkTestData
{
  public const string AuthorityId = "site-1";
  public const string SiteIdentity = "site:main";
  public const string MemberServerId = "vms-east";
  public const string MemberIdentity = "node:east";
  public const string MembershipId = "membership-east-1";
  public const string LinkId = "link-east-1";
  public const string FsAppId = "vmsfs-east";
  public const string OnvifAppId = "vmsonvif-east";
  public const string LoggerAppId = "vmslogger-east";
  public const string MediaServerPairs = "vms-east:vmsfs-east:vmsonvif-east:vmslogger-east";
  public const string AllowedCamera = "camera-1";
  public const string DeniedCamera = "camera-2";
  public const string AllowedClip = "11111111-1111-1111-1111-111111111111";
  public const string DeniedClip = "22222222-2222-2222-2222-222222222222";
  public const string UnknownClip = "44444444-4444-4444-4444-444444444444";
  public const string GetRecordingByUidMethod = "GetRecordingByUid";
  public const string TargetHeader = LinkInvocation.TargetAppIdHeader;
  public const string SessionHeader = LinkInvocation.SessionHeader;
  public const string ServerHeader = LinkInvocation.TargetServerIdHeader;
}

internal sealed class TestLinkPki : IDisposable
{
  private readonly RSA _key = RSA.Create(2048);
  public X509Certificate2 Authority { get; }

  public TestLinkPki()
  {
    var request = new CertificateRequest(
      "CN=ta-vms-link-test-ca", _key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
    request.CertificateExtensions.Add(new X509KeyUsageExtension(
      X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
    request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
    Authority = request.CreateSelfSigned(
      DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(30));
  }

  public X509Certificate2 Issue(
    string identity, DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null)
  {
    using var key = RSA.Create(2048);
    var request = new CertificateRequest(
      $"CN={identity}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
    request.CertificateExtensions.Add(new X509KeyUsageExtension(
      X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
      new OidCollection
      {
        new("1.3.6.1.5.5.7.3.2"), // clientAuth
        new("1.3.6.1.5.5.7.3.1"), // serverAuth
      }, true));
    var san = new SubjectAlternativeNameBuilder();
    san.AddIpAddress(IPAddress.Loopback);
    san.AddDnsName("localhost");
    request.CertificateExtensions.Add(san.Build());

    var serial = new byte[16];
    serial[0] = 0x01;
    RandomNumberGenerator.Fill(serial.AsSpan(1));
    using var issued = request.Create(
      Authority, notBefore ?? DateTimeOffset.UtcNow.AddDays(-1),
      notAfter ?? DateTimeOffset.UtcNow.AddDays(10), serial);
    var withKey = issued.CopyWithPrivateKey(key);
    // Keep a PEM-backed copy so the same shape as production is exercised on every OS.
    var pem = withKey.ExportCertificatePem();
    var keyPem = key.ExportPkcs8PrivateKeyPem();
    return X509Certificate2.CreateFromPem(pem, keyPem);
  }

  public void Write(X509Certificate2 certificate, string certPath, string keyPath)
  {
    File.WriteAllText(certPath, certificate.ExportCertificatePem());
    using var key = certificate.GetRSAPrivateKey()
      ?? throw new InvalidOperationException("test certificate has no RSA key");
    File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem());
  }

  public void Dispose()
  {
    Authority.Dispose();
    _key.Dispose();
  }
}

internal sealed class LinkTestWorld : IAsyncDisposable
{
  public string Root { get; }
  public TestLinkPki Pki { get; } = new();
  public X509Certificate2 SiteCertificate { get; }
  public X509Certificate2 NodeCertificate { get; }
  public string SiteCertPath { get; }
  public string SiteKeyPath { get; }
  public string NodeCertPath { get; }
  public string NodeKeyPath { get; }
  public string CaPath { get; }
  public string MembershipPath { get; }
  public int SiteLocalPort { get; } = FreePort();
  public int SiteLinkPort { get; } = FreePort();
  public int NodeLocalPort { get; } = FreePort();
  public int NodeLinkPort { get; } = FreePort();
  public LinkOptions SiteOptions { get; }
  public LinkOptions NodeOptions { get; }
  public LinkTlsMaterial SiteMaterial { get; }
  public LinkTlsMaterial NodeMaterial { get; }
  public LinkMembershipScope Scope { get; }
  public FakeFsInvokerFactory NodeInvokerFactory { get; } = new();
  public LinkTestHost? SiteHost { get; private set; }
  public LinkTestHost? NodeHost { get; private set; }
  public SiteLinkState? SiteState => SiteHost?.Services.GetService<SiteLinkState>();
  public NodeLinkState? NodeState => NodeHost?.Services.GetService<NodeLinkState>();

  public LinkTestWorld(LinkMembershipScope? scope = null)
  {
    Scope = scope ?? new LinkMembershipScope
    {
      CameraIds = [LinkTestData.AllowedCamera],
      ClipUids = [LinkTestData.AllowedClip],
      MaxLimit = 200,
    };
    Root = Path.Combine(Path.GetTempPath(), "ta-vms-link-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Root);
    SiteCertificate = Pki.Issue(LinkTestData.SiteIdentity);
    NodeCertificate = Pki.Issue(LinkTestData.MemberIdentity);
    SiteCertPath = Path.Combine(Root, "site.crt");
    SiteKeyPath = Path.Combine(Root, "site.key");
    NodeCertPath = Path.Combine(Root, "node.crt");
    NodeKeyPath = Path.Combine(Root, "node.key");
    CaPath = Path.Combine(Root, "ca.crt");
    MembershipPath = Path.Combine(Root, "membership.json");
    Pki.Write(SiteCertificate, SiteCertPath, SiteKeyPath);
    Pki.Write(NodeCertificate, NodeCertPath, NodeKeyPath);
    File.WriteAllText(CaPath, Pki.Authority.ExportCertificatePem());

    SiteOptions = BuildOptions(
      LinkOptions.RoleSite, SiteLocalPort, SiteLinkPort, LinkTestData.SiteIdentity,
      SiteCertPath, SiteKeyPath);
    NodeOptions = BuildOptions(
      LinkOptions.RoleNode, NodeLocalPort, NodeLinkPort, LinkTestData.MemberIdentity,
      NodeCertPath, NodeKeyPath);
    SiteMaterial = LinkTlsMaterial.Load(SiteOptions);
    NodeMaterial = LinkTlsMaterial.Load(NodeOptions);
    WriteMembership();
  }

  private LinkOptions BuildOptions(
    string role, int localPort, int linkPort, string identity, string certPath, string keyPath) =>
    new()
    {
      Role = role,
      LocalPort = localPort,
      LinkPort = linkPort,
      Identity = identity,
      CertPath = certPath,
      KeyPath = keyPath,
      CaPath = CaPath,
      MembershipPath = MembershipPath,
      HeartbeatInterval = TimeSpan.FromMilliseconds(100),
      ReconnectMin = TimeSpan.FromMilliseconds(20),
      ReconnectMax = TimeSpan.FromMilliseconds(100),
      CallTimeout = TimeSpan.FromSeconds(5),
    };

  public LinkMembershipDocument BuildDocument(
    bool memberActive = true, string? memberIdentity = null, string? memberCertSha = null,
    LinkMembershipScope? scope = null, string? reverseAddress = null,
    IReadOnlyDictionary<string, string>? services = null,
    IReadOnlyList<LinkMember>? extraMembers = null) => new()
  {
    AuthorityId = LinkTestData.AuthorityId,
    Site = new LinkSitePeer
    {
      Identity = LinkTestData.SiteIdentity,
      CertSha256 = LinkTlsMaterial.Sha256Fingerprint(SiteCertificate),
      LinkAddress = $"https://127.0.0.1:{SiteLinkPort}",
    },
    Members =
    [
      new LinkMember
      {
        ServerId = LinkTestData.MemberServerId,
        MembershipId = LinkTestData.MembershipId,
        LinkId = LinkTestData.LinkId,
        Identity = memberIdentity ?? LinkTestData.MemberIdentity,
        CertSha256 = memberCertSha ?? LinkTlsMaterial.Sha256Fingerprint(NodeCertificate),
        ReverseAddress = reverseAddress ?? $"https://127.0.0.1:{NodeLinkPort}",
        Active = memberActive,
        Services = services ?? new Dictionary<string, string>(StringComparer.Ordinal)
        {
          ["fs"] = LinkTestData.FsAppId,
        },
        Scope = scope ?? Scope,
      },
      .. extraMembers ?? [],
    ],
  };

  public void WriteMembership(LinkMembershipDocument? document = null)
  {
    var json = JsonSerializer.Serialize(document ?? BuildDocument(), FileLinkMembership.JsonOptions);
    var temp = MembershipPath + ".tmp";
    File.WriteAllText(temp, json);
    File.Move(temp, MembershipPath, overwrite: true);
  }

  public async Task StartSiteAsync()
  {
    SiteHost = await LinkTestHost.StartSiteAsync(SiteOptions, SiteMaterial, MembershipPath);
  }

  public async Task StartNodeAsync()
  {
    NodeHost = await LinkTestHost.StartNodeAsync(
      NodeOptions, NodeMaterial, MembershipPath,
      MediaServerPairResolver.Parse(LinkTestData.MediaServerPairs, LinkTestData.MemberServerId),
      NodeInvokerFactory);
  }

  public async Task StartBothAsync()
  {
    await StartSiteAsync();
    await StartNodeAsync();
    await WaitForSessionAsync();
  }

  public async Task WaitForSessionAsync(int timeoutMs = 5_000)
  {
    var deadline = Environment.TickCount64 + timeoutMs;
    while (Environment.TickCount64 < deadline)
    {
      if (SiteState?.Get(LinkTestData.MemberServerId) is { } siteSession &&
          NodeState?.Current is { } nodeSession &&
          siteSession.SessionId == nodeSession.SessionId)
        return;
      await Task.Delay(20);
    }
    throw new TimeoutException("link session was not established in time");
  }

  public GrpcChannel CreateSiteLocalChannel() =>
    GrpcChannel.ForAddress($"http://127.0.0.1:{SiteLocalPort}");

  public GrpcChannel CreateNodeLocalChannel() =>
    GrpcChannel.ForAddress($"http://127.0.0.1:{NodeLocalPort}");

  public GrpcChannel CreateMtlsChannel(
    string address, LinkTlsMaterial clientMaterial, string expectedServerSha256)
  {
    var http = LinkTlsMaterial.CreateHttpClient(
      address, expectedServerSha256, clientMaterial.Certificate, clientMaterial.Authority);
    return GrpcChannel.ForAddress(address, new GrpcChannelOptions
    {
      HttpClient = http,
      DisposeHttpClient = true,
    });
  }

  public GrpcChannel CreateSiteLinkChannelFromNode() =>
    CreateMtlsChannel(
      $"https://127.0.0.1:{SiteLinkPort}", NodeMaterial,
      LinkTlsMaterial.Sha256Fingerprint(SiteCertificate));

  public GrpcChannel CreateNodeLinkChannelFromSite() =>
    CreateMtlsChannel(
      $"https://127.0.0.1:{NodeLinkPort}", SiteMaterial,
      LinkTlsMaterial.Sha256Fingerprint(NodeCertificate));

  public async ValueTask DisposeAsync()
  {
    if (NodeHost is not null) await NodeHost.DisposeAsync();
    if (SiteHost is not null) await SiteHost.DisposeAsync();
    SiteMaterial.Dispose();
    NodeMaterial.Dispose();
    SiteCertificate.Dispose();
    NodeCertificate.Dispose();
    Pki.Dispose();
    try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
  }

  private static int FreePort()
  {
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
  }
}

internal sealed class LinkTestHost : IAsyncDisposable
{
  private readonly WebApplication _app;

  public IServiceProvider Services => _app.Services;
  public int LocalPort { get; }
  public int LinkPort { get; }

  private LinkTestHost(WebApplication app, int localPort, int linkPort)
  {
    _app = app;
    LocalPort = localPort;
    LinkPort = linkPort;
  }

  public static async Task<LinkTestHost> StartSiteAsync(
    LinkOptions options, LinkTlsMaterial material, string membershipPath)
  {
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.Services.AddGrpc();
    builder.Services.AddSingleton<SingletonServiceImpl>();
    builder.Services.AddSingleton(options);
    builder.Services.AddSingleton(material);
    builder.Services.AddSingleton<ILinkMembership>(_ => new FileLinkMembership(membershipPath));
    builder.Services.AddSingleton<SiteLinkState>();
    builder.Services.AddSingleton<SiteLinkService>();
    builder.Services.AddSingleton<ISiteLinkFsClient>(sp => sp.GetRequiredService<SiteLinkService>());
    builder.Services.AddSingleton<SiteLinkFsGateway>();
    builder.Services.AddSingleton<SiteLinkControlService>();
    builder.WebHost.ConfigureKestrel(kestrel =>
    {
      kestrel.ListenLocalhost(options.LocalPort, listen => listen.Protocols = HttpProtocols.Http2);
      LinkWebHost.ConfigureLinkListener(kestrel, options, material);
    });
    var app = builder.Build();
    LinkWebHost.ValidateStartup(app.Services, options);
    LinkWebHost.UseLinkRouting(app, options, isNode: false);
    app.MapGrpcService<SingletonServiceImpl>();
    app.MapGrpcService<SiteLinkFsGateway>();
    app.MapGrpcService<SiteLinkControlService>();
    await app.StartAsync();
    return new LinkTestHost(app, options.LocalPort, options.LinkPort);
  }

  public static async Task<LinkTestHost> StartNodeAsync(
    LinkOptions options, LinkTlsMaterial material, string membershipPath,
    ILocalServiceResolver localServices, IServiceInvokerFactory invokers)
  {
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.Services.AddGrpc();
    builder.Services.AddSingleton<SingletonServiceImpl>();
    builder.Services.AddSingleton(options);
    builder.Services.AddSingleton(material);
    builder.Services.AddSingleton<ILinkMembership>(_ => new FileLinkMembership(membershipPath));
    builder.Services.AddSingleton<NodeLinkState>();
    builder.Services.AddSingleton(localServices);
    builder.Services.AddSingleton(invokers);
    builder.Services.AddSingleton<NodeLinkService>();
    builder.Services.AddSingleton<NodeLinkFsGateway>();
    builder.Services.AddHostedService<NodeLinkSessionWorker>();
    builder.WebHost.ConfigureKestrel(kestrel =>
    {
      kestrel.ListenLocalhost(options.LocalPort, listen => listen.Protocols = HttpProtocols.Http2);
      LinkWebHost.ConfigureLinkListener(kestrel, options, material);
    });
    var app = builder.Build();
    LinkWebHost.ValidateStartup(app.Services, options);
    LinkWebHost.UseLinkRouting(app, options, isNode: true);
    app.MapGrpcService<SingletonServiceImpl>();
    app.MapGrpcService<NodeLinkFsGateway>();
    await app.StartAsync();
    return new LinkTestHost(app, options.LocalPort, options.LinkPort);
  }

  public async ValueTask DisposeAsync()
  {
    await _app.StopAsync();
    await _app.DisposeAsync();
  }
}

internal sealed class FakeFsInvokerFactory(FakeFsInvoker? invoker = null) : IServiceInvokerFactory
{
  public FakeFsInvoker Invoker { get; } = invoker ?? new FakeFsInvoker();

  public CallInvoker Get(string appId) =>
    string.Equals(appId, LinkTestData.FsAppId, StringComparison.OrdinalIgnoreCase)
      ? Invoker
      : throw new InvalidOperationException($"Unexpected local app id '{appId}'");
}

internal sealed record RecordedFsCall(string Method, CallOptions Options, object Request);

internal sealed class FakeFsInvoker : CallInvoker
{
  private readonly object _gate = new();
  private readonly List<RecordedFsCall> _calls = [];

  public IReadOnlyList<RecordedFsCall> Calls
  {
    get { lock (_gate) return _calls.ToList(); }
  }

  public Dictionary<string, string> RecordingCameras { get; } = new(StringComparer.OrdinalIgnoreCase)
  {
    [LinkTestData.AllowedClip] = LinkTestData.AllowedCamera,
    [LinkTestData.DeniedClip] = LinkTestData.DeniedCamera,
  };

  public Func<GetFsActivityRequest, CallOptions, Task<GetFsActivityResponse>> GetFsActivityHandler { get; set; } =
    (_, _) => Task.FromResult(new GetFsActivityResponse());

  public Func<GetRecordingByUidRequest, CallOptions, Task<GetRecordingByUidResponse>>? GetRecordingByUidHandler { get; set; }

  public Func<ReadArchiveTsRequest, CallOptions, IAsyncEnumerator<ReadArchiveTsChunk>> ReadArchiveTsHandler { get; set; } =
    (_, _) => new ListEnumerator<ReadArchiveTsChunk>([]);

  private void Record(string method, CallOptions options, object request)
  {
    lock (_gate) _calls.Add(new RecordedFsCall(method, options, request));
  }

  public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
  {
    Record(method.Name, options, request!);
    if (method.Name == "GetFsActivity")
    {
      var typed = (GetFsActivityRequest)(object)request!;
      Task<GetFsActivityResponse> task;
      try
      {
        task = GetFsActivityHandler(typed, options);
      }
      catch (Exception ex)
      {
        task = Task.FromException<GetFsActivityResponse>(ex);
      }
      return (AsyncUnaryCall<TResponse>)(object)new AsyncUnaryCall<GetFsActivityResponse>(
        task,
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => new Metadata(),
        () => { });
    }
    if (method.Name == LinkTestData.GetRecordingByUidMethod)
    {
      var typed = (GetRecordingByUidRequest)(object)request!;
      Task<GetRecordingByUidResponse> task;
      try
      {
        task = HandleRecordingLookup(typed, options);
      }
      catch (Exception ex)
      {
        task = Task.FromException<GetRecordingByUidResponse>(ex);
      }
      return (AsyncUnaryCall<TResponse>)(object)new AsyncUnaryCall<GetRecordingByUidResponse>(
        task,
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => new Metadata(),
        () => { });
    }
    throw new NotSupportedException(method.Name);
  }

  private Task<GetRecordingByUidResponse> HandleRecordingLookup(
    GetRecordingByUidRequest request, CallOptions options)
  {
    if (GetRecordingByUidHandler is not null)
      return GetRecordingByUidHandler(request, options);
    var response = new GetRecordingByUidResponse();
    foreach (var uid in request.ClipUids)
    {
      if (RecordingCameras.TryGetValue(uid, out var cameraId))
        response.Recordings.Add(new Recording { ClipUid = uid, CameraId = cameraId });
    }
    return Task.FromResult(response);
  }

  public override TResponse BlockingUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
    throw new NotSupportedException();

  public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
  {
    Record(method.Name, options, request!);
    if (method.Name != "ReadArchiveTs")
      throw new NotSupportedException(method.Name);
    var typed = (ReadArchiveTsRequest)(object)request!;
    var enumerator = ReadArchiveTsHandler(typed, options);
    return (AsyncServerStreamingCall<TResponse>)(object)new AsyncServerStreamingCall<ReadArchiveTsChunk>(
      new EnumeratorReader<ReadArchiveTsChunk>(enumerator),
      Task.FromResult(new Metadata()),
      () => Status.DefaultSuccess,
      () => new Metadata(),
      () => { });
  }

  public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options) =>
    throw new NotSupportedException();

  public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options) =>
    throw new NotSupportedException();
}

internal sealed class EnumeratorReader<T>(IAsyncEnumerator<T> enumerator) : IAsyncStreamReader<T>
{
  private bool _moved;
  public T Current => enumerator.Current;

  public async Task<bool> MoveNext(CancellationToken cancellationToken)
  {
    if (!_moved)
    {
      _moved = true;
      return await enumerator.MoveNextAsync();
    }
    return await enumerator.MoveNextAsync();
  }
}

internal sealed class ListEnumerator<T>(IEnumerable<T> items) : IAsyncEnumerator<T>
{
  private readonly IEnumerator<T> _source = items.GetEnumerator();
  public T Current => _source.Current;

  public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(_source.MoveNext());

  public ValueTask DisposeAsync()
  {
    _source.Dispose();
    return ValueTask.CompletedTask;
  }
}

internal sealed class ScriptedArchiveEnumerator : IAsyncEnumerator<ReadArchiveTsChunk>
{
  private readonly Queue<Func<ReadArchiveTsChunk?>> _steps;
  private ReadArchiveTsChunk? _current;

  public ScriptedArchiveEnumerator(params Func<ReadArchiveTsChunk?>[] steps)
  {
    _steps = new Queue<Func<ReadArchiveTsChunk?>>(steps);
  }

  public ReadArchiveTsChunk Current => _current
    ?? throw new InvalidOperationException("MoveNextAsync has not returned a chunk");

  public ValueTask<bool> MoveNextAsync()
  {
    if (_steps.Count == 0)
      return ValueTask.FromResult(false);
    var step = _steps.Dequeue();
    var value = step();
    if (value is null)
      return ValueTask.FromResult(false);
    _current = value;
    return ValueTask.FromResult(true);
  }

  public ValueTask DisposeAsync() => ValueTask.CompletedTask;

  public static Func<ReadArchiveTsChunk?> Chunk(byte[] data) =>
    () => new ReadArchiveTsChunk { Data = ByteString.CopyFrom(data) };

  public static Func<ReadArchiveTsChunk?> WaitForever(CancellationToken token, TaskCompletionSource canceled)
  {
    return () =>
    {
      try
      {
        Task.Delay(Timeout.Infinite, token).GetAwaiter().GetResult();
        throw new TimeoutException("infinite delay completed unexpectedly");
      }
      catch (OperationCanceledException)
      {
        canceled.TrySetResult();
        throw;
      }
    };
  }
}
