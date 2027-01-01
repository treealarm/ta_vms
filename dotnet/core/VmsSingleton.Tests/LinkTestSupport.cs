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
using Vms.Control;
using Vms.Fs;
using Vms.Link;
using VmsSingleton.Link;
using VmsSingleton.Live;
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
  public const string CfgAppId = "vmscfg";
  public const string OnvifAppId = "vmsonvif-east";
  public const string LoggerAppId = "vmslogger-east";
  public const string AnalyticsAppId = "vmsanalytics-east";
  public const string IntegrationAppId = "vmsbacnet-east";
  public const string MediaServerPairs =
    "vms-east:vmsfs-east:vmsonvif-east:vmslogger-east::vmsanalytics-east";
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
  public TimeProvider SiteTime { get; }
  public TimeProvider NodeTime { get; }
  public LinkMembershipScope Scope { get; }
  public FakeFsInvokerFactory NodeInvokerFactory { get; } = new();
  public TestLinkConfigGeneration SiteGeneration { get; } = new();
  public TestLinkConfigGeneration NodeGeneration { get; } = new();
  public TestNodeConfigReportSource NodeConfigReport { get; } = new();
  public RecordingNodeConfigReportSink SiteConfigReports { get; } = new();
  public TestNodeConfigArtifactSource SiteArtifacts { get; } = new();
  public TestNodeConfigApplier NodeConfigApplier { get; }
  public bool OutboundJournalEnabled { get; set; }
  public bool OutboundStateEnabled { get; set; }
  public FakeJournalIngressInvoker SiteJournalIngress { get; } = new();
  public FakeJournalSourceInvoker NodeJournalSource { get; } = new();
  public FakeStateIngressInvoker SiteStateIngress { get; } = new();
  public FakeStateSourceInvoker NodeStateSource { get; } = new();
  public RecordingLiveSessionRecorder LiveRecorder { get; } = new();
  public RecordingIntegrationObservationSink IntegrationObservations { get; } = new();
  public FakeLocalIntegrationResolver LocalIntegrations { get; } = new();
  public InMemoryLiveSessionBackend LiveBackend { get; } = new();
  public InMemoryLiveHttpHandler LiveHttp { get; } = new();
  public LinkTestHost? SiteHost { get; private set; }
  public LinkTestHost? NodeHost { get; private set; }
  public SiteLinkState? SiteState => SiteHost?.Services.GetService<SiteLinkState>();
  public NodeLinkState? NodeState => NodeHost?.Services.GetService<NodeLinkState>();

  private readonly TimeSpan _callTimeout;
  private readonly TimeSpan _generationCheckInterval;
  private readonly long? _nodeStagingLimit;

  public LinkTestWorld(
    LinkMembershipScope? scope = null,
    TimeProvider? siteTime = null,
    TimeProvider? nodeTime = null,
    DateTimeOffset? siteCertNotAfter = null,
    DateTimeOffset? nodeCertNotAfter = null,
    TimeSpan? callTimeout = null,
    TimeSpan? generationCheckInterval = null,
    long? nodeStagingLimit = null)
  {
    _generationCheckInterval = generationCheckInterval ?? TimeSpan.FromMinutes(1);
    _nodeStagingLimit = nodeStagingLimit;
    NodeConfigApplier = new TestNodeConfigApplier(NodeGeneration);
    Scope = scope ?? new LinkMembershipScope
    {
      CameraIds = [LinkTestData.AllowedCamera],
      ClipUids = [LinkTestData.AllowedClip],
      MaxLimit = 200,
    };
    SiteTime = siteTime ?? TimeProvider.System;
    NodeTime = nodeTime ?? TimeProvider.System;
    _callTimeout = callTimeout ?? TimeSpan.FromSeconds(5);
    Root = Path.Combine(Path.GetTempPath(), "ta-vms-link-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Root);
    SiteCertificate = Pki.Issue(LinkTestData.SiteIdentity, notAfter: siteCertNotAfter);
    NodeCertificate = Pki.Issue(LinkTestData.MemberIdentity, notAfter: nodeCertNotAfter);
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
      CallTimeout = _callTimeout,
      GenerationCheckInterval = _generationCheckInterval,
      OutboundPollInterval = TimeSpan.FromMilliseconds(50),
    };

  public LinkMembershipDocument BuildDocument(
    bool memberActive = true, string? memberIdentity = null, string? memberCertSha = null,
    LinkMembershipScope? scope = null, string? reverseAddress = null,
    IReadOnlyDictionary<string, string>? services = null,
    IReadOnlyList<LinkMember>? extraMembers = null,
    string? membershipId = null, string? linkId = null) => new()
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
        MembershipId = membershipId ?? LinkTestData.MembershipId,
        LinkId = linkId ?? LinkTestData.LinkId,
        Identity = memberIdentity ?? LinkTestData.MemberIdentity,
        CertSha256 = memberCertSha ?? LinkTlsMaterial.Sha256Fingerprint(NodeCertificate),
        ReverseAddress = reverseAddress ?? $"https://127.0.0.1:{NodeLinkPort}",
        Active = memberActive,
        Services = services ?? new Dictionary<string, string>(StringComparer.Ordinal)
        {
          ["fs"] = LinkTestData.FsAppId,
          ["media"] = LinkTestData.MemberServerId,
          ["onvif"] = LinkTestData.OnvifAppId,
          ["analytics"] = LinkTestData.AnalyticsAppId,
          ["logger"] = LinkTestData.LoggerAppId,
          ["integration"] = "*",
          ["live"] = "vmssingleton",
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

  public async Task StartSiteAsync(ILinkMembership? membership = null)
  {
    var receiverAppIds = new Dictionary<string, string>(StringComparer.Ordinal);
    if (OutboundJournalEnabled) receiverAppIds["vmsmap"] = "vmsmap";
    if (OutboundStateEnabled) receiverAppIds[VmsJournal.JournalReceivers.Cfg] = LinkTestData.CfgAppId;
    SiteHost = await LinkTestHost.StartSiteAsync(
      SiteOptions, SiteMaterial, MembershipPath, SiteTime, membership, SiteGeneration,
      SiteConfigReports, SiteArtifacts,
      journalInvokers: OutboundJournalEnabled ? SiteJournalIngress.AsFactory() : null,
      receiverAppIds: receiverAppIds.Count > 0 ? receiverAppIds : null,
      stateInvoker: OutboundStateEnabled ? SiteStateIngress : null,
      integrationObservationSink: IntegrationObservations);
  }

  public async Task StartNodeAsync(ILinkMembership? membership = null)
  {
    var nodeInvokers = new Dictionary<string, CallInvoker>(StringComparer.Ordinal)
    {
      [LinkTestData.FsAppId] = NodeInvokerFactory.Invoker,
      [LinkTestData.MemberServerId] = NodeInvokerFactory.Invoker,
      [LinkTestData.OnvifAppId] = NodeInvokerFactory.Invoker,
      [LinkTestData.AnalyticsAppId] = NodeInvokerFactory.Invoker,
      [LinkTestData.LoggerAppId] = NodeInvokerFactory.Invoker,
    };
    if (OutboundStateEnabled) nodeInvokers[LinkTestData.CfgAppId] = NodeStateSource;
    var nodeInvokerFactory = new DictionaryInvokerFactory(nodeInvokers);
    NodeHost = await LinkTestHost.StartNodeAsync(
      NodeOptions, NodeMaterial, MembershipPath,
      MediaServerPairResolver.Parse(LinkTestData.MediaServerPairs, LinkTestData.MemberServerId),
      NodeInvokerFactory, NodeTime, membership, NodeGeneration, NodeConfigReport,
      _nodeStagingLimit, NodeConfigApplier,
      localIntegrations: LocalIntegrations,
      outboundJournal: OutboundJournalEnabled
        ? new NodeOutboundJournalLink(
          NodeOptions,
          new StaticInvokerFactory(NodeJournalSource),
          MediaServerPairResolver.Parse(LinkTestData.MediaServerPairs, LinkTestData.MemberServerId),
          NodeTime,
          Microsoft.Extensions.Logging.Abstractions.NullLogger<NodeOutboundJournalLink>.Instance)
        : null,
      liveRecorder: OutboundJournalEnabled || OutboundStateEnabled ? LiveRecorder : null,
      liveBackend: LiveBackend,
      liveExecutor: new LiveSessionExecutor(
        LiveBackend,
        new HttpClient(LiveHttp),
        new LiveNodeIdentity(LinkTestData.MemberServerId),
        NodeTime,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<LiveSessionExecutor>.Instance),
      outboundState: OutboundStateEnabled
        ? new NodeOutboundStateLink(
          NodeOptions,
          nodeInvokerFactory,
          LinkTestData.CfgAppId,
          NodeTime,
          Microsoft.Extensions.Logging.Abstractions.NullLogger<NodeOutboundStateLink>.Instance)
        : null);
  }

  public async Task StopNodeAsync()
  {
    if (NodeHost is not null)
    {
      await NodeHost.DisposeAsync();
      NodeHost = null;
    }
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

  private static int FreePort() => LiveLinkWorld.FreePort();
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
    LinkOptions options, LinkTlsMaterial material, string membershipPath,
    TimeProvider? time = null, ILinkMembership? membership = null,
    ILinkConfigGeneration? generation = null,
    ILinkNodeConfigReportSink? reportSink = null,
    ILinkNodeConfigArtifactSource? artifactSource = null,
    IServiceInvokerFactory? journalInvokers = null,
    IReadOnlyDictionary<string, string>? receiverAppIds = null,
    CallInvoker? stateInvoker = null,
    ILinkIntegrationObservationSink? integrationObservationSink = null)
  {
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.Services.AddGrpc();
    builder.Services.AddSingleton<EntityStateRegistry>();
    builder.Services.AddSingleton<SingletonServiceImpl>();
    builder.Services.AddSingleton(options);
    builder.Services.AddSingleton(material);
    builder.Services.AddSingleton(time ?? TimeProvider.System);
    builder.Services.AddSingleton<ILinkMembership>(_ => membership ?? new FileLinkMembership(membershipPath));
    builder.Services.AddSingleton<ILinkConfigGeneration>(
      _ => generation ?? new StaticLinkConfigGeneration());
    if (reportSink is not null)
      builder.Services.AddSingleton(reportSink);
    builder.Services.AddSingleton<SiteLinkState>();
    builder.Services.AddSingleton<SiteLinkService>();
    builder.Services.AddSingleton<ISiteLinkFsClient>(sp => sp.GetRequiredService<SiteLinkService>());
    builder.Services.AddSingleton<SiteLinkFsGateway>();
    builder.Services.AddSingleton<SiteLinkMediaGateway>();
    builder.Services.AddSingleton<SiteLinkLiveGateway>();
    builder.Services.AddSingleton<ILinkNodeConfigArtifactSource>(
      _ => artifactSource ?? new TestNodeConfigArtifactSource());
    builder.Services.AddSingleton<SiteLinkAuthenticator>();
    if (integrationObservationSink is not null)
      builder.Services.AddSingleton(integrationObservationSink);
    if (journalInvokers is not null)
    {
      builder.Services.AddSingleton(journalInvokers);
      var receivers = receiverAppIds ?? new Dictionary<string, string>();
      builder.Services.AddSingleton(sp => new SiteOutboundBarrierCoordinator(
        journalInvokers, receivers, time ?? TimeProvider.System,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<SiteOutboundBarrierCoordinator>.Instance));
      builder.Services.AddSingleton(sp => new SiteOutboundJournalGateway(
        journalInvokers, receivers,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<SiteOutboundJournalGateway>.Instance,
        sp.GetRequiredService<SiteOutboundBarrierCoordinator>()));
    }
    if (stateInvoker is not null)
    {
      var stateReceivers = new Dictionary<string, string>(StringComparer.Ordinal)
      {
        [VmsJournal.JournalReceivers.Cfg] = LinkTestData.CfgAppId,
      };
      builder.Services.AddSingleton(sp => new SiteStateGateway(
        new StaticInvokerFactory(stateInvoker), stateReceivers,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<SiteStateGateway>.Instance));
    }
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
    app.MapGrpcService<SiteLinkMediaGateway>();
    app.MapGrpcService<SiteLinkLiveGateway>();
    app.MapGrpcService<SiteLinkControlService>();
    var dynamicGateway = new SiteLinkDynamicGateway(app.Services.GetRequiredService<SiteLinkService>());
    foreach (var definition in LinkDynamicBinding.BuildDefinitions(dynamicGateway))
      app.MapGrpcService(_ => definition);
    await app.StartAsync();
    return new LinkTestHost(app, options.LocalPort, options.LinkPort);
  }

  public static async Task<LinkTestHost> StartNodeAsync(
    LinkOptions options, LinkTlsMaterial material, string membershipPath,
    ILocalServiceResolver localServices, IServiceInvokerFactory invokers,
    TimeProvider? time = null, ILinkMembership? membership = null,
    ILinkConfigGeneration? generation = null,
    ILinkNodeConfigReportSource? reportSource = null,
    long? stagingLimit = null,
    ILinkNodeConfigApplier? applier = null,
    NodeOutboundJournalLink? outboundJournal = null,
    ILinkSessionLiveRecorder? liveRecorder = null,
    NodeOutboundStateLink? outboundState = null,
    ILocalIntegrationResolver? localIntegrations = null,
    ILiveSessionBackend? liveBackend = null,
    ILiveSessionExecutor? liveExecutor = null)
  {
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.Services.AddGrpc();
    builder.Services.AddSingleton<EntityStateRegistry>();
    builder.Services.AddSingleton<SingletonServiceImpl>();
    builder.Services.AddSingleton(options);
    builder.Services.AddSingleton(material);
    builder.Services.AddSingleton(time ?? TimeProvider.System);
    builder.Services.AddSingleton<ILinkMembership>(_ => membership ?? new FileLinkMembership(membershipPath));
    builder.Services.AddSingleton<ILinkConfigGeneration>(
      _ => generation ?? new StaticLinkConfigGeneration());
    if (reportSource is not null)
      builder.Services.AddSingleton(reportSource);
    builder.Services.AddSingleton<NodeLinkState>();
    builder.Services.AddSingleton<NodeLinkAuthenticator>();
    builder.Services.AddSingleton<NodeLinkControlService>();
    builder.Services.AddSingleton(localServices);
    if (localIntegrations is not null)
      builder.Services.AddSingleton(localIntegrations);
    builder.Services.AddSingleton(invokers);
    builder.Services.AddSingleton<NodeLinkService>();
    builder.Services.AddSingleton<NodeLinkFsGateway>();
    builder.Services.AddSingleton<NodeLinkMediaGateway>();
    builder.Services.AddSingleton<LiveNodeIdentity>(_ => new LiveNodeIdentity(LinkTestData.MemberServerId));
    if (liveBackend is not null)
      builder.Services.AddSingleton(liveBackend);
    else
      builder.Services.AddSingleton<ILiveSessionBackend>(_ => new InMemoryLiveSessionBackend());
    if (liveExecutor is not null)
      builder.Services.AddSingleton(liveExecutor);
    else
      builder.Services.AddSingleton<ILiveSessionExecutor>(sp => new LiveSessionExecutor(
        sp.GetRequiredService<ILiveSessionBackend>(),
        new HttpClient(new InMemoryLiveHttpHandler()),
        sp.GetRequiredService<LiveNodeIdentity>(),
        time ?? TimeProvider.System,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<LiveSessionExecutor>.Instance));
    builder.Services.AddSingleton<NodeLinkLiveGateway>();
    builder.Services.AddSingleton(_ => new NodeConfigArtifactStaging(
      stagingLimit ?? NodeConfigArtifactRules.DefaultStagingLimitBytes));
    builder.Services.AddSingleton<NodeConfigArtifactReceiver>();
    if (applier is not null)
      builder.Services.AddSingleton(applier);
    if (outboundJournal is not null)
      builder.Services.AddSingleton(outboundJournal);
    if (liveRecorder is not null)
      builder.Services.AddSingleton(liveRecorder);
    if (outboundState is not null)
      builder.Services.AddSingleton(outboundState);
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
    app.MapGrpcService<NodeLinkMediaGateway>();
    app.MapGrpcService<NodeLinkLiveGateway>();
    app.MapGrpcService<NodeLinkControlService>();
    var dynamicGateway = new NodeLinkDynamicGateway(app.Services.GetRequiredService<NodeLinkService>());
    foreach (var definition in LinkDynamicBinding.BuildDefinitions(dynamicGateway))
      app.MapGrpcService(_ => definition);
    await app.StartAsync();
    return new LinkTestHost(app, options.LocalPort, options.LinkPort);
  }

  public async ValueTask DisposeAsync()
  {
    await _app.StopAsync();
    await _app.DisposeAsync();
  }
}

internal sealed class FakeLocalIntegrationResolver : ILocalIntegrationResolver
{
  public HashSet<string> Placed { get; } = new(StringComparer.OrdinalIgnoreCase);

  public Task<string> ResolveAppIdAsync(string appId, string serverId, CancellationToken ct)
  {
    if (!Placed.Contains(appId))
      throw new InvalidOperationException($"integration instance '{appId}' is not placed on '{serverId}'");
    return Task.FromResult(appId);
  }
}

internal sealed class FakeFsInvokerFactory(FakeFsInvoker? invoker = null) : IServiceInvokerFactory
{
  public FakeFsInvoker Invoker { get; } = invoker ?? new FakeFsInvoker();

  public CallInvoker Get(string appId) =>
    appId is LinkTestData.FsAppId or LinkTestData.MemberServerId or LinkTestData.OnvifAppId
      or LinkTestData.AnalyticsAppId or LinkTestData.LoggerAppId or LinkTestData.IntegrationAppId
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

  public Func<GetRecordingsAroundRequest, CallOptions, Task<GetRecordingsResponse>> GetRecordingsAroundHandler { get; set; } =
    (_, _) => Task.FromResult(new GetRecordingsResponse());

  public Func<StatArchiveTsRequest, CallOptions, Task<StatArchiveTsResponse>> StatArchiveTsHandler { get; set; } =
    (request, _) => Task.FromResult(new StatArchiveTsResponse
    {
      Exists = true,
      SizeBytes = 4096,
      FilePath = $"/var/lib/ta_vms/storage/{request.ClipUid}.ts",
      ContentType = "video/mp2t",
    });

  public Func<ExportFileRequest, CallOptions, Task<StatExportFileResponse>> StatExportFileHandler { get; set; } =
    (_, _) => Task.FromResult(new StatExportFileResponse { Exists = true, SizeBytes = 2048 });

  public Func<ListExportFilesRequest, CallOptions, Task<ListExportFilesResponse>> ListExportFilesHandler { get; set; } =
    (_, _) => Task.FromResult(new ListExportFilesResponse());

  public Func<ListDirectoriesRequest, CallOptions, Task<ListDirectoriesResponse>> ListDirectoriesHandler { get; set; } =
    (_, _) => Task.FromResult(new ListDirectoriesResponse());

  public Func<ReadArchiveTsRequest, CallOptions, IAsyncEnumerator<ReadArchiveTsChunk>> ReadArchiveTsHandler { get; set; } =
    (_, _) => new ListEnumerator<ReadArchiveTsChunk>([]);

  public Func<ReadExportFileRequest, CallOptions, IAsyncEnumerator<ReadArchiveTsChunk>> ReadExportFileHandler { get; set; } =
    (_, _) => new ListEnumerator<ReadArchiveTsChunk>([]);

  public Func<ArchiveFrameJpegRequest, CallOptions, Task<ArchiveFrameJpegResponse>> GetArchiveFrameJpegHandler { get; set; } =
    (_, _) => Task.FromResult(new ArchiveFrameJpegResponse { Success = true, MimeType = "image/jpeg" });

  /// <summary>Method name to a typed response factory for services exercised through the generic
  /// link gateway in tests (ONVIF, PTZ, device I/O, analytics, logger, media control).</summary>
  public Dictionary<string, Func<object, CallOptions, object>> UnaryHandlers { get; } =
    new(StringComparer.Ordinal);

  /// <summary>Method name to a row enumerator factory for typed server streams.</summary>
  public Dictionary<string, Func<object, CallOptions, IAsyncEnumerator<object>>> StreamHandlers { get; } =
    new(StringComparer.Ordinal);

  private void Record(string method, CallOptions options, object request)
  {
    lock (_gate) _calls.Add(new RecordedFsCall(method, options, request));
  }

  public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
  {
    Record(method.Name, options, request!);
    if (UnaryHandlers.TryGetValue(method.Name, out var genericHandler))
    {
      Task<TResponse> genericTask;
      try
      {
        var value = genericHandler(request!, options);
        genericTask = Task.FromResult((TResponse)value);
      }
      catch (Exception ex)
      {
        genericTask = Task.FromException<TResponse>(ex);
      }
      return new AsyncUnaryCall<TResponse>(
        genericTask,
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => new Metadata(),
        () => { });
    }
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
    if (method.Name == "ListDirectories")
    {
      var typed = (ListDirectoriesRequest)(object)request!;
      Task<ListDirectoriesResponse> task;
      try
      {
        task = ListDirectoriesHandler(typed, options);
      }
      catch (Exception ex)
      {
        task = Task.FromException<ListDirectoriesResponse>(ex);
      }
      return (AsyncUnaryCall<TResponse>)(object)new AsyncUnaryCall<ListDirectoriesResponse>(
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
    if (method.Name == "GetRecordingsAround")
      return (AsyncUnaryCall<TResponse>)(object)WrapUnary((GetRecordingsAroundRequest)(object)request!, r => GetRecordingsAroundHandler(r, options));
    if (method.Name == "StatArchiveTs")
      return (AsyncUnaryCall<TResponse>)(object)WrapUnary((StatArchiveTsRequest)(object)request!, r => StatArchiveTsHandler(r, options));
    if (method.Name == "StatExportFile")
      return (AsyncUnaryCall<TResponse>)(object)WrapUnary((ExportFileRequest)(object)request!, r => StatExportFileHandler(r, options));
    if (method.Name == "ListExportFiles")
      return (AsyncUnaryCall<TResponse>)(object)WrapUnary((ListExportFilesRequest)(object)request!, r => ListExportFilesHandler(r, options));
    if (method.Name == "GetArchiveFrameJpeg")
      return (AsyncUnaryCall<TResponse>)(object)WrapUnary((ArchiveFrameJpegRequest)(object)request!, r => GetArchiveFrameJpegHandler(r, options));
    throw new NotSupportedException(method.Name);
  }

  private static AsyncUnaryCall<TResponse> WrapUnary<TRequest, TResponse>(
    TRequest request, Func<TRequest, Task<TResponse>> handler)
  {
    Task<TResponse> task;
    try
    {
      task = handler(request);
    }
    catch (Exception ex)
    {
      task = Task.FromException<TResponse>(ex);
    }
    return new AsyncUnaryCall<TResponse>(
      task,
      Task.FromResult(new Metadata()),
      () => Status.DefaultSuccess,
      () => new Metadata(),
      () => { });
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
    if (StreamHandlers.TryGetValue(method.Name, out var genericStream))
    {
      var rows = genericStream(request!, options);
      return new AsyncServerStreamingCall<TResponse>(
        new CastStreamReader<TResponse>(rows),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => new Metadata(),
        () => { });
    }
    IAsyncEnumerator<ReadArchiveTsChunk> enumerator;
    if (method.Name == "ReadArchiveTs")
      enumerator = ReadArchiveTsHandler((ReadArchiveTsRequest)(object)request!, options);
    else if (method.Name == "ReadExportFile")
      enumerator = ReadExportFileHandler((ReadExportFileRequest)(object)request!, options);
    else
      throw new NotSupportedException(method.Name);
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

internal sealed class CastStreamReader<T>(IAsyncEnumerator<object> rows) : IAsyncStreamReader<T>
{
  public T Current => (T)rows.Current;

  public ValueTask<bool> MoveNextAsync() => rows.MoveNextAsync();

  public Task<bool> MoveNext(CancellationToken cancellationToken) => rows.MoveNextAsync().AsTask();

  public ValueTask DisposeAsync() => rows.DisposeAsync();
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

/// <summary>Real timers and monotonic time with a settable UTC offset, for clock-step tests.</summary>
internal sealed class OffsetClock : TimeProvider
{
  private long _offsetTicks;

  public TimeSpan Offset
  {
    get => TimeSpan.FromTicks(Volatile.Read(ref _offsetTicks));
    set => Volatile.Write(ref _offsetTicks, value.Ticks);
  }

  public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
}

/// <summary>Wraps a membership fixture and holds the first allocated session number before it
/// returns to the caller, so two handshakes can complete in reverse order.</summary>
internal sealed class TestLinkConfigGeneration : ILinkConfigGeneration
{
  private long _generation;

  public ulong Generation
  {
    get => (ulong)Interlocked.Read(ref _generation);
    set => Interlocked.Exchange(ref _generation, (long)value);
  }

  public Task<ulong> GetNodeGenerationAsync(string serverId, CancellationToken ct) =>
    Task.FromResult(Generation);
}

internal sealed class TestNodeConfigReportSource : ILinkNodeConfigReportSource
{
  private NodeConfigExecutionReport? _report;

  public NodeConfigExecutionReport? Report
  {
    get { lock (this) return _report; }
    set { lock (this) _report = value; }
  }

  public Task<NodeConfigExecutionReport?> GetAsync(string serverId, CancellationToken ct) =>
    Task.FromResult(Report);
}

internal sealed class RecordingIntegrationObservationSink : ILinkIntegrationObservationSink
{
  private readonly object _gate = new();
  private readonly List<(string ServerId, IReadOnlyList<Vms.Link.LinkIntegrationObservation> Rows)> _reports = [];

  public IReadOnlyList<(string ServerId, IReadOnlyList<Vms.Link.LinkIntegrationObservation> Rows)> Reports
  {
    get { lock (_gate) return _reports.ToList(); }
  }

  public Task ReportAsync(
    string serverId, IReadOnlyList<Vms.Link.LinkIntegrationObservation> observations,
    CancellationToken ct)
  {
    lock (_gate) _reports.Add((serverId, observations.ToList()));
    return Task.CompletedTask;
  }
}

internal sealed class RecordingNodeConfigReportSink : ILinkNodeConfigReportSink
{
  private readonly object _gate = new();
  private readonly List<(string ServerId, NodeConfigExecutionReport Report)> _reports = [];

  public IReadOnlyList<(string ServerId, NodeConfigExecutionReport Report)> Reports
  {
    get { lock (_gate) return _reports.ToList(); }
  }

  public Task ReportAsync(string serverId, NodeConfigExecutionReport report, CancellationToken ct)
  {
    lock (_gate) _reports.Add((serverId, report));
    return Task.CompletedTask;
  }
}

internal sealed class BarrierMembership(ILinkMembership inner) : ILinkMembership
{
  private int _calls;

  public TaskCompletionSource FirstAllocated { get; } =
    new(TaskCreationOptions.RunContinuationsAsynchronously);
  public TaskCompletionSource ReleaseFirst { get; } =
    new(TaskCreationOptions.RunContinuationsAsynchronously);

  public Task<LinkMembershipDocument> LoadAsync(CancellationToken ct) => inner.LoadAsync(ct);
  public Task<LinkMembershipSnapshot> LoadSnapshotAsync(CancellationToken ct) => inner.LoadSnapshotAsync(ct);
  public Task<LinkMembershipSnapshot> WaitForChangeAsync(string knownRevision, CancellationToken ct) =>
    inner.WaitForChangeAsync(knownRevision, ct);

  public async Task<ulong> NextSessionNumberAsync(
    string authorityId, string memberId, string membershipId, string linkId, CancellationToken ct)
  {
    if (Interlocked.Increment(ref _calls) == 1)
    {
      var number = await inner.NextSessionNumberAsync(
        authorityId, memberId, membershipId, linkId, ct);
      FirstAllocated.TrySetResult();
      await ReleaseFirst.Task.WaitAsync(ct);
      return number;
    }
    return await inner.NextSessionNumberAsync(
      authorityId, memberId, membershipId, linkId, ct);
  }

  public Task AcceptSessionNumberAsync(
    string authorityId, string memberId, string membershipId, string linkId,
    ulong sessionNumber, CancellationToken ct) =>
    inner.AcceptSessionNumberAsync(
      authorityId, memberId, membershipId, linkId, sessionNumber, ct);
}

internal sealed class RawControlClient : IAsyncDisposable
{
  private readonly GrpcChannel _channel;
  private readonly bool _ownsChannel;
  private readonly AsyncDuplexStreamingCall<LinkFrame, LinkFrame> _call;
  private readonly CancellationTokenSource _cts = new();
  private readonly SemaphoreSlim _writeGate = new(1, 1);
  private readonly TaskCompletionSource<SessionWelcome> _welcome =
    new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly TaskCompletionSource<Exception?> _closed =
    new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly Task _runTask;
  private readonly int _heartbeatMs;
  private volatile bool _heartbeatsEnabled;
  private ulong _sequence;
  private int _disposed;

  public Task<SessionWelcome> Welcome => _welcome.Task;
  public Task<Exception?> Closed => _closed.Task;

  public bool HeartbeatsEnabled
  {
    get => _heartbeatsEnabled;
    set => _heartbeatsEnabled = value;
  }

  private RawControlClient(
    GrpcChannel channel, bool ownsChannel, SessionHello hello, bool heartbeats, int heartbeatMs)
  {
    _channel = channel;
    _ownsChannel = ownsChannel;
    _heartbeatMs = heartbeatMs;
    _heartbeatsEnabled = heartbeats;
    _call = new LinkControl.LinkControlClient(channel).OpenSession();
    _runTask = Task.Run(() => RunAsync(hello));
  }

  public static RawControlClient Start(
    GrpcChannel channel, SessionHello hello, bool heartbeats = true, int heartbeatMs = 50) =>
    new(channel, false, hello, heartbeats, heartbeatMs);

  public static RawControlClient StartOwnChannel(
    string address, LinkTlsMaterial clientMaterial, string expectedServerSha256,
    SessionHello hello, bool heartbeats = true, int heartbeatMs = 50)
  {
    var http = LinkTlsMaterial.CreateHttpClient(
      address, expectedServerSha256, clientMaterial.Certificate, clientMaterial.Authority);
    var channel = GrpcChannel.ForAddress(address, new GrpcChannelOptions
    {
      HttpClient = http,
      DisposeHttpClient = true,
    });
    return new RawControlClient(channel, ownsChannel: true, hello, heartbeats, heartbeatMs);
  }

  public async Task SendHeartbeatAsync(CancellationToken ct = default)
  {
    await _writeGate.WaitAsync(ct);
    try
    {
      await _call.RequestStream.WriteAsync(new LinkFrame
      {
        Heartbeat = new Heartbeat
        {
          Sequence = ++_sequence,
          SentAtUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
        },
      }, ct);
    }
    finally
    {
      _writeGate.Release();
    }
  }

  private async Task RunAsync(SessionHello hello)
  {
    try
    {
      await _writeGate.WaitAsync(_cts.Token);
      try
      {
        await _call.RequestStream.WriteAsync(new LinkFrame { Hello = hello }, _cts.Token);
      }
      finally
      {
        _writeGate.Release();
      }
      var heartbeatTask = HeartbeatLoopAsync();
      try
      {
        while (await _call.ResponseStream.MoveNext(_cts.Token))
        {
          var frame = _call.ResponseStream.Current;
          if (frame.BodyCase == LinkFrame.BodyOneofCase.Welcome && frame.Welcome is not null)
            _welcome.TrySetResult(frame.Welcome);
        }
        var end = new RpcException(new Status(StatusCode.Unavailable, "control stream closed"));
        _welcome.TrySetException(end);
        _closed.TrySetResult(end);
      }
      catch (Exception ex)
      {
        _welcome.TrySetException(ex);
        _closed.TrySetResult(ex);
      }
      finally
      {
        _cts.Cancel();
        try { await heartbeatTask; } catch (Exception) { }
      }
    }
    catch (Exception ex)
    {
      _welcome.TrySetException(ex);
      _closed.TrySetResult(ex);
    }
  }

  private async Task HeartbeatLoopAsync()
  {
    try
    {
      while (!_cts.IsCancellationRequested)
      {
        await Task.Delay(_heartbeatMs, _cts.Token);
        if (!_heartbeatsEnabled)
          continue;
        await _writeGate.WaitAsync(_cts.Token);
        try
        {
          await _call.RequestStream.WriteAsync(new LinkFrame
          {
            Heartbeat = new Heartbeat
            {
              Sequence = ++_sequence,
              SentAtUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            },
          }, _cts.Token);
        }
        finally
        {
          _writeGate.Release();
        }
      }
    }
    catch (Exception)
    {
    }
  }

  public async ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref _disposed, 1) != 0)
      return;
    _cts.Cancel();
    try { _call.Dispose(); } catch (Exception) { }
    try { await _runTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
    if (_ownsChannel)
      _channel.Dispose();
    _cts.Dispose();
    _writeGate.Dispose();
  }
}

internal static class RawLinkHello
{
  public static SessionHello Create(bool fsCapability = true, string? membershipId = null, string? linkId = null)
  {
    var hello = new SessionHello
    {
      AuthorityId = LinkTestData.AuthorityId,
      MemberId = LinkTestData.MemberServerId,
      MembershipId = membershipId ?? LinkTestData.MembershipId,
      LinkId = linkId ?? LinkTestData.LinkId,
      ProtocolMin = SiteLinkControlService.ProtocolVersion,
      ProtocolMax = SiteLinkControlService.ProtocolVersion,
    };
    if (fsCapability)
      hello.Capabilities.AddRange(LinkRoutes.RequiredCapabilities);
    return hello;
  }
}

/// <summary>Archive enumerator that waits until its cancellation token is cancelled; used to
/// hold a link call slot open without blocking a thread pool thread.</summary>
internal sealed class AsyncBlockingArchiveEnumerator(
  CancellationToken token,
  TaskCompletionSource? started = null,
  TaskCompletionSource? canceled = null) : IAsyncEnumerator<ReadArchiveTsChunk>
{
  private readonly TaskCompletionSource _started = started ?? new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly TaskCompletionSource _canceled = canceled ?? new(TaskCreationOptions.RunContinuationsAsynchronously);

  public ReadArchiveTsChunk Current => new();
  public Task Started => _started.Task;
  public Task Canceled => _canceled.Task;

  public async ValueTask<bool> MoveNextAsync()
  {
    _started.TrySetResult();
    try
    {
      await Task.Delay(Timeout.Infinite, token);
    }
    catch (OperationCanceledException)
    {
      _canceled.TrySetResult();
      throw;
    }
    return false;
  }

  public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Generates a fixed number of deterministic chunks asynchronously.</summary>
internal sealed class GeneratedArchiveEnumerator(
  int chunkCount, int chunkSize, Action? onChunk = null) : IAsyncEnumerator<ReadArchiveTsChunk>
{
  private static readonly byte[] Pattern =
    Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
  private int _index = -1;
  private ReadArchiveTsChunk? _current;

  public ReadArchiveTsChunk Current =>
    _current ?? throw new InvalidOperationException("MoveNextAsync has not returned a chunk");

  public async ValueTask<bool> MoveNextAsync()
  {
    await Task.Yield();
    _index++;
    if (_index >= chunkCount)
      return false;
    var bytes = new byte[chunkSize];
    var seed = _index % Pattern.Length;
    for (var i = 0; i < chunkSize; i++)
      bytes[i] = Pattern[(i + seed) % Pattern.Length];
    _current = new ReadArchiveTsChunk { Data = ByteString.CopyFrom(bytes) };
    onChunk?.Invoke();
    return true;
  }

  public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Fake Site local VmsCfg artifact API: records what the link resolved and serves
/// scripted descriptors and chunk streams per server id.</summary>
internal sealed class TestNodeConfigApplier(TestLinkConfigGeneration generation)
  : ILinkNodeConfigApplier
{
  private readonly object _gate = new();
  private readonly List<NodeConfigArtifactAssembly> _applied = [];
  private int _attempts;

  public int Attempts => Volatile.Read(ref _attempts);

  public IReadOnlyList<NodeConfigArtifactAssembly> Applied
  {
    get { lock (_gate) return _applied.ToList(); }
  }

  public Func<NodeConfigArtifactAssembly, ulong, CancellationToken, Task<NodeConfigApplyResult>>? Handler
  {
    get;
    set;
  }

  public async Task<NodeConfigApplyResult> ApplyAsync(
    NodeConfigArtifactAssembly assembly, ulong sessionNumber, CancellationToken ct)
  {
    Interlocked.Increment(ref _attempts);
    if (Handler is { } handler)
      return await handler(assembly, sessionNumber, ct);
    // The test double stands for the local VmsCfg: only a successful commit moves the local
    // applied generation, never the download itself.
    generation.Generation = assembly.Descriptor.Generation;
    lock (_gate)
      _applied.Add(assembly);
    return new NodeConfigApplyResult(
      "applied", assembly.Descriptor.ServerId, assembly.Descriptor.Generation,
      assembly.Descriptor.Sha256);
  }
}

internal sealed class TestNodeConfigArtifactSource : ILinkNodeConfigArtifactSource
{
  private readonly object _gate = new();
  private readonly List<string> _prepared = [];
  private readonly List<(string AuthorityId, string MembershipId, string ServerId, ulong Generation)> _fetches = [];

  public IReadOnlyList<string> PreparedServerIds
  {
    get { lock (_gate) return _prepared.ToList(); }
  }

  public IReadOnlyList<(string AuthorityId, string MembershipId, string ServerId, ulong Generation)> Fetches
  {
    get { lock (_gate) return _fetches.ToList(); }
  }

  public Func<string, CancellationToken, Task<Vms.Cfg.NodeConfigArtifactDescriptor>> PrepareHandler { get; set; } =
    (_, _) => Task.FromException<Vms.Cfg.NodeConfigArtifactDescriptor>(
      new RpcException(new Status(StatusCode.NotFound, "no artifact configured")));

  public Func<string, string, string, ulong, CancellationToken, IAsyncEnumerable<Vms.Cfg.NodeConfigArtifactChunk>>
    FetchHandler { get; set; } = (_, _, _, _, _) => TestNodeConfigArtifacts.Empty();

  public Task<Vms.Cfg.NodeConfigArtifactDescriptor> PrepareAsync(string serverId, CancellationToken ct)
  {
    lock (_gate) _prepared.Add(serverId);
    return PrepareHandler(serverId, ct);
  }

  public IAsyncEnumerable<Vms.Cfg.NodeConfigArtifactChunk> FetchAsync(
    string authorityId, string membershipId, string serverId, ulong generation, CancellationToken ct)
  {
    lock (_gate) _fetches.Add((authorityId, membershipId, serverId, generation));
    return FetchHandler(authorityId, membershipId, serverId, generation, ct);
  }
}

internal static class TestNodeConfigArtifacts
{
  public const string DefaultSha256 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

  public static Vms.Cfg.NodeConfigArtifactDescriptor Descriptor(
    string serverId, ulong generation, byte[] ciphertext,
    string? authorityId = null, string? membershipId = null) => new()
  {
    AuthorityId = authorityId ?? LinkTestData.AuthorityId,
    MembershipId = membershipId ?? LinkTestData.MembershipId,
    ServerId = serverId,
    Generation = generation,
    SchemaVersion = 1,
    Length = 16,
    Sha256 = DefaultSha256,
    WrappedKey = ByteString.CopyFrom([1, 2, 3, 4]),
    Nonce = ByteString.CopyFrom(new byte[12]),
    CiphertextLength = (ulong)ciphertext.Length,
  };

  public static Vms.Link.LinkNodeConfigArtifactDescriptor LinkDescriptor(
    string serverId, ulong generation, byte[] ciphertext,
    string? authorityId = null, string? membershipId = null) =>
    NodeConfigArtifactRules.ToLink(Descriptor(serverId, generation, ciphertext, authorityId, membershipId));

  public static IEnumerable<Vms.Cfg.NodeConfigArtifactChunk> Chunk(
    byte[] ciphertext, int chunkSize = NodeConfigArtifactRules.MaxChunkBytes)
  {
    for (var offset = 0; offset < ciphertext.Length; offset += chunkSize)
    {
      var count = Math.Min(chunkSize, ciphertext.Length - offset);
      yield return new Vms.Cfg.NodeConfigArtifactChunk
      {
        Data = ByteString.CopyFrom(ciphertext, offset, count),
        Offset = (ulong)offset,
        TotalLength = (ulong)ciphertext.Length,
      };
    }
  }

  public static async IAsyncEnumerable<Vms.Cfg.NodeConfigArtifactChunk> Empty()
  {
    await Task.CompletedTask;
    yield break;
  }

  public static async IAsyncEnumerable<Vms.Cfg.NodeConfigArtifactChunk> Fail(RpcException error)
  {
    await Task.Yield();
    if (error is not null)
      throw error;
    yield break;
  }

  public static async IAsyncEnumerable<Vms.Cfg.NodeConfigArtifactChunk> Stream(
    IEnumerable<Vms.Cfg.NodeConfigArtifactChunk> chunks,
    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default,
    Action? onYield = null)
  {
    foreach (var chunk in chunks)
    {
      ct.ThrowIfCancellationRequested();
      await Task.Yield();
      onYield?.Invoke();
      yield return chunk;
    }
  }

  public static byte[] Pattern(int length, int seed = 1)
  {
    var bytes = new byte[length];
    for (var i = 0; i < length; i++)
      bytes[i] = (byte)((i * 31 + seed) % 251);
    return bytes;
  }
}
