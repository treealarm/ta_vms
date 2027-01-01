using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vms.Cfg;
using Vms.Fs;
using VmsLog;
using VmsSingleton.Link;
using LinkOptions = VmsSingleton.Link.LinkOptions;

namespace VmsSingleton.Tests;

/// <summary>Constants of the live Site/Node fixture that runs through real daprd sidecars.</summary>
internal static class LiveLinkData
{
  public const string AuthorityId = "site-1";
  public const string SiteIdentity = "site:main";
  public const string NodeIdentity = "node:east";
  public const string ServerId = "vms-east";
  public const string FsAppId = "vmsfs-east";
  public const string OnvifAppId = "vmsonvif-east";
  public const string LoggerAppId = "vmslogger-east";
  public const string SiteSingletonAppId = "vmssingleton";
  public const string SiteClientAppId = "web-vms";
  public const string InspectorAppId = "inspector";
  public const string MembershipId = "membership-east-1";
  public const string LinkId = "link-east-1";
  public const string MediaServerPairs = $"{ServerId}:{FsAppId}:{OnvifAppId}:{LoggerAppId}";
  public const string AllowedCamera = "camera-1";
  public const string DeniedCamera = "camera-2";
  public static readonly Guid AllowedClip = Guid.Parse("11111111-1111-1111-1111-111111111111");
  public static readonly Guid DeniedClip = Guid.Parse("22222222-2222-2222-2222-222222222222");
  public static readonly Guid OutsideClip = Guid.Parse("33333333-3333-3333-3333-333333333333");
  public const uint AllowedLimit = 50;
  public const uint ScopeMaxLimit = 200;
  public const int HeartbeatMs = 100;
  public const int ReconnectMinMs = 20;
  public const int ReconnectMaxMs = 100;
  public const int CallTimeoutMs = 5_000;
  public const string SiteSingletonAppToken = "site-singleton-app-token";
  public const string SiteSingletonDaprToken = "site-singleton-dapr-token";
  public const string SiteClientDaprToken = "site-client-dapr-token";
  public const string InspectorAppToken = "inspector-app-token";
  public const string InspectorDaprToken = "inspector-dapr-token";
  public const string NodeSingletonAppToken = "node-singleton-app-token";
  public const string NodeSingletonDaprToken = "node-singleton-dapr-token";
  public const string NodeFsAppToken = "node-fs-app-token";
  public const string NodeFsDaprToken = "node-fs-dapr-token";
  public const string ConfigAppId = "vmscfg";
  public const string CfgDaprToken = "cfg-dapr-token";
  public const string MapAppId = "vmsmap";
  public const string StateStoreName = "statestore";
  public const string PubSubName = "orderpubsub";
  public const string RequestIdHeader = "x-vms-request-id";
  public const string RequestId = "live-request-1";
  public const string UserSecret = "Bearer user-secret";
  public const string WarningTrailer = "x-vms-warning";
  public const string WarningValue = "partial";
}

internal static class LiveDaprd
{
  /// <summary>Finds the daprd binary: VMS_LIVE_DAPRD, PATH, then ~/.dapr/bin/daprd.</summary>
  public static string? Resolve()
  {
    var configured = Environment.GetEnvironmentVariable("VMS_LIVE_DAPRD");
    if (!string.IsNullOrWhiteSpace(configured))
      return File.Exists(configured) ? configured : null;
    foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
               .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
    {
      var candidate = Path.Combine(dir, OperatingSystem.IsWindows() ? "daprd.exe" : "daprd");
      if (File.Exists(candidate))
        return candidate;
    }
    var local = Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
      ".dapr", "bin", OperatingSystem.IsWindows() ? "daprd.exe" : "daprd");
    return File.Exists(local) ? local : null;
  }

}

/// <summary>Fact that is reported as skipped when no daprd binary is available.</summary>
internal sealed class DaprFactAttribute : FactAttribute
{
  public DaprFactAttribute()
  {
    if (LiveDaprd.Resolve() is null)
      Skip = "daprd is not available (set VMS_LIVE_DAPRD or install ~/.dapr/bin/daprd)";
  }
}

internal sealed class EnvScope : IDisposable
{
  private readonly List<(string Name, string? Old)> _saved = [];

  public EnvScope(IReadOnlyDictionary<string, string?> values)
  {
    foreach (var (name, value) in values)
    {
      _saved.Add((name, Environment.GetEnvironmentVariable(name)));
      Environment.SetEnvironmentVariable(name, value);
    }
  }

  public void Dispose()
  {
    for (var i = _saved.Count - 1; i >= 0; i--)
      Environment.SetEnvironmentVariable(_saved[i].Name, _saved[i].Old);
  }
}

internal sealed class CapturedProcess : IAsyncDisposable
{
  private readonly StringBuilder _output = new();
  private readonly object _gate = new();

  public Process Process { get; }
  public string Name { get; }

  private CapturedProcess(string name, Process process)
  {
    Name = name;
    Process = process;
    Process.OutputDataReceived += (_, e) => Append(e.Data);
    Process.ErrorDataReceived += (_, e) => Append(e.Data);
    Process.BeginOutputReadLine();
    Process.BeginErrorReadLine();
  }

  public static CapturedProcess Start(
    string name, string fileName, IEnumerable<string> arguments,
    IReadOnlyDictionary<string, string?> environment, string? workingDirectory = null,
    IEnumerable<string>? removeEnvironmentPrefixes = null)
  {
    var info = new ProcessStartInfo
    {
      FileName = fileName,
      UseShellExecute = false,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      CreateNoWindow = true,
    };
    if (workingDirectory is not null)
      info.WorkingDirectory = workingDirectory;
    foreach (var argument in arguments)
      info.ArgumentList.Add(argument);
    var prefixes = removeEnvironmentPrefixes?.ToArray() ?? [];
    foreach (var key in info.Environment.Keys.ToList())
    {
      if (prefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
        info.Environment.Remove(key);
    }
    foreach (var (key, value) in environment)
    {
      if (value is null)
        info.Environment.Remove(key);
      else
        info.Environment[key] = value;
    }
    var process = Process.Start(info)
      ?? throw new InvalidOperationException($"could not start {name}");
    return new CapturedProcess(name, process);
  }

  private void Append(string? line)
  {
    if (line is null)
      return;
    lock (_gate) _output.AppendLine(line);
  }

  public string Output
  {
    get { lock (_gate) return _output.ToString(); }
  }

  public string Tail(int lines)
  {
    var all = Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    return string.Join('\n', all.Skip(Math.Max(0, all.Length - lines)));
  }

  public async Task StopAsync()
  {
    if (!Process.HasExited)
    {
      try
      {
        Process.Kill(entireProcessTree: true);
      }
      catch (InvalidOperationException)
      {
      }
      try
      {
        await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
      }
      catch (TimeoutException)
      {
      }
    }
    Process.Dispose();
  }

  public ValueTask DisposeAsync() => new(StopAsync());
}

internal sealed record LiveRecordedFsCall(
  string Method,
  object Request,
  IReadOnlyDictionary<string, IReadOnlyList<string>> Headers,
  IReadOnlyList<string> BinaryHeaders)
{
  public IReadOnlyList<string> Values(string key) =>
    Headers.TryGetValue(key, out var values) ? values : [];

  public int Count(string key) => Values(key).Count;

  public bool Has(string key) => Headers.ContainsKey(key);
}

/// <summary>In-process VmsFs fixture behind the Node's real daprd sidecar.</summary>
internal sealed class LiveFixtureFsState
{
  private readonly object _gate = new();
  private readonly List<LiveRecordedFsCall> _calls = [];

  public string? ExpectedAppToken { get; set; } = LiveLinkData.NodeFsAppToken;

  public Func<GetFsActivityRequest, ServerCallContext, Task<GetFsActivityResponse>> GetFsActivityHandler { get; set; } =
    (_, _) => Task.FromResult(new GetFsActivityResponse());

  public Func<ReadArchiveTsRequest, IServerStreamWriter<ReadArchiveTsChunk>, ServerCallContext, Task> ReadArchiveTsHandler { get; set; } =
    (_, _, _) => Task.CompletedTask;

  public Dictionary<string, string> RecordingCameras { get; } = new(StringComparer.OrdinalIgnoreCase)
  {
    [LiveLinkData.AllowedClip.ToString()] = LiveLinkData.AllowedCamera,
    [LiveLinkData.DeniedClip.ToString()] = LiveLinkData.DeniedCamera,
  };

  public Func<GetRecordingByUidRequest, ServerCallContext, Task<GetRecordingByUidResponse>>? GetRecordingByUidHandler { get; set; }

  public GetRecordingByUidResponse LookupRecordings(GetRecordingByUidRequest request)
  {
    var response = new GetRecordingByUidResponse();
    foreach (var uid in request.ClipUids)
    {
      if (RecordingCameras.TryGetValue(uid, out var cameraId))
        response.Recordings.Add(new Recording { ClipUid = uid, CameraId = cameraId });
    }
    return response;
  }

  public IReadOnlyList<LiveRecordedFsCall> Calls
  {
    get { lock (_gate) return _calls.ToList(); }
  }

  public void Reset()
  {
    lock (_gate) _calls.Clear();
  }

  public void Record(
    string method, object request, IReadOnlyDictionary<string, IReadOnlyList<string>> headers,
    IReadOnlyList<string> binaryHeaders)
  {
    lock (_gate) _calls.Add(new LiveRecordedFsCall(method, request, headers, binaryHeaders));
  }
}

internal sealed class LiveFixtureFs(LiveFixtureFsState state) : FsService.FsServiceBase
{
  private static readonly string MethodGetFsActivity = "GetFsActivity";
  private static readonly string MethodReadArchiveTs = "ReadArchiveTs";
  private static readonly string MethodGetRecordingByUid = LinkTestData.GetRecordingByUidMethod;

  private LiveRecordedFsCall Capture(ServerCallContext context, string method, object request)
  {
    var strings = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
    var binaries = new List<string>();
    foreach (var entry in context.RequestHeaders)
    {
      if (entry.IsBinary)
      {
        binaries.Add(entry.Key);
        continue;
      }
      if (!strings.TryGetValue(entry.Key, out var list))
        strings[entry.Key] = list = [];
      list.Add(entry.Value);
    }
    var frozen = strings.ToDictionary(
      kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value.AsReadOnly(), StringComparer.OrdinalIgnoreCase);
    var call = new LiveRecordedFsCall(method, request, frozen, binaries.AsReadOnly());
    state.Record(method, request, frozen, binaries.AsReadOnly());

    var expected = state.ExpectedAppToken;
    if (expected is not null)
    {
      var presented = call.Values(DaprAppToken.HeaderName);
      if (presented.Count != 1 || !DaprAppToken.IsValid(presented[0], expected))
        throw new RpcException(new Status(StatusCode.Unauthenticated, "fixture fs: app token is missing or wrong"));
    }
    return call;
  }

  public override async Task<GetFsActivityResponse> GetFsActivity(
    GetFsActivityRequest request, ServerCallContext context)
  {
    Capture(context, MethodGetFsActivity, request);
    return await state.GetFsActivityHandler(request, context);
  }

  public override async Task ReadArchiveTs(
    ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    ServerCallContext context)
  {
    Capture(context, MethodReadArchiveTs, request);
    await state.ReadArchiveTsHandler(request, responseStream, context);
  }

  public override async Task<GetRecordingByUidResponse> GetRecordingByUid(
    GetRecordingByUidRequest request, ServerCallContext context)
  {
    Capture(context, MethodGetRecordingByUid, request);
    return state.GetRecordingByUidHandler is not null
      ? await state.GetRecordingByUidHandler(request, context)
      : state.LookupRecordings(request);
  }
}

internal static class LiveFixtureCalls
{
  public static IReadOnlyList<LiveRecordedFsCall> OfMethod(
    this IEnumerable<LiveRecordedFsCall> calls, string method) =>
    calls.Where(c => c.Method == method).ToList();
}

/// <summary>Plain L4 TCP forwarder on loopback: raw bytes only, no TLS termination.</summary>
internal sealed class TcpForwarder : IAsyncDisposable
{
  private readonly TcpListener _listener;
  private readonly string _targetHost;
  private readonly int _targetPort;
  private readonly CancellationTokenSource _cts = new();
  private readonly ConcurrentDictionary<int, TcpClient> _clients = new();
  private readonly Task _acceptLoop;
  private int _nextId;
  private volatile bool _accepting = true;

  public int Port { get; }

  public TcpForwarder(string targetHost, int targetPort)
  {
    _targetHost = targetHost;
    _targetPort = targetPort;
    Port = LiveLinkWorld.FreePort();
    _listener = new TcpListener(IPAddress.Loopback, Port);
    _listener.Start();
    _acceptLoop = AcceptLoopAsync();
  }

  public void DropConnections()
  {
    foreach (var (_, client) in _clients)
    {
      try { client.Close(); } catch (Exception) { }
    }
  }

  public void PauseAccepting() => _accepting = false;

  public void ResumeAccepting() => _accepting = true;

  private async Task AcceptLoopAsync()
  {
    while (!_cts.IsCancellationRequested)
    {
      TcpClient client;
      try
      {
        client = await _listener.AcceptTcpClientAsync(_cts.Token);
      }
      catch (OperationCanceledException)
      {
        break;
      }
      catch (SocketException)
      {
        break;
      }
      if (!_accepting)
      {
        client.Close();
        continue;
      }
      var id = Interlocked.Increment(ref _nextId);
      _clients[id] = client;
      _ = PumpAsync(id, client);
    }
  }

  private async Task PumpAsync(int id, TcpClient incoming)
  {
    TcpClient? outgoing = null;
    try
    {
      outgoing = new TcpClient();
      await outgoing.ConnectAsync(_targetHost, _targetPort, _cts.Token);
      _clients[-id] = outgoing;
      using var streamIn = incoming.GetStream();
      using var streamOut = outgoing.GetStream();
      var up = streamIn.CopyToAsync(streamOut, _cts.Token);
      var down = streamOut.CopyToAsync(streamIn, _cts.Token);
      await Task.WhenAny(up, down);
    }
    catch (Exception)
    {
      // A dropped or refused connection is the scenario, not a test failure.
    }
    finally
    {
      _clients.TryRemove(id, out _);
      _clients.TryRemove(-id, out _);
      incoming.Close();
      outgoing?.Close();
    }
  }

  public async ValueTask DisposeAsync()
  {
    _cts.Cancel();
    _listener.Stop();
    DropConnections();
    try
    {
      await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2));
    }
    catch (Exception)
    {
    }
    _cts.Dispose();
  }
}

/// <summary>
/// Live two-contour fixture: Site and Node VmsSingleton processes, real daprd sidecars with
/// SQLite name resolution and tokens, an in-process VmsFs fixture behind the Node's daprd, and
/// L4 TCP forwarders in front of both link entries.
/// </summary>
internal sealed class LiveLinkWorld : IAsyncDisposable
{
  private readonly List<CapturedProcess> _processes = [];
  private WebApplication? _fixtureHost;
  private WebApplication? _cfgHost;
  public LiveCfgState Cfg { get; } = new();
  private LinkTlsMaterial _siteMaterial = null!;
  private LinkTlsMaterial _nodeMaterial = null!;

  public string Root { get; }
  public TestLinkPki Pki { get; } = new();
  public X509Certificate2 SiteCertificate { get; }
  public X509Certificate2 NodeCertificate { get; }
  public string CaPath { get; }
  public string MembershipPath { get; }
  public int SiteLocalPort { get; } = FreePort();
  public int SiteLinkPort { get; } = FreePort();
  public int NodeLocalPort { get; } = FreePort();
  public int NodeLinkPort { get; } = FreePort();
  public int FixtureFsPort { get; } = FreePort();
  public int CfgHostPort { get; } = FreePort();
  public DaprPorts SiteSingletonDapr { get; } = new();
  public DaprPorts SiteClientDapr { get; } = new();
  public DaprPorts SiteCfgDapr { get; } = new();
  public DaprPorts NodeSingletonDapr { get; } = new();
  public DaprPorts NodeFsDapr { get; } = new();
  public DaprPorts NodeCfgDapr { get; } = new();
  public TcpForwarder SiteLinkFront { get; }
  public TcpForwarder NodeLinkFront { get; }
  public LiveFixtureFsState Fixture { get; } = new();
  public LinkOptions SiteOptions { get; }
  public LinkOptions NodeOptions { get; }

  public LiveLinkWorld()
  {
    Root = Path.Combine(Path.GetTempPath(), "ta-vms-live-link-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Root);
    SiteCertificate = Pki.Issue(LiveLinkData.SiteIdentity);
    NodeCertificate = Pki.Issue(LiveLinkData.NodeIdentity);
    var siteCertPath = Path.Combine(Root, "site.crt");
    var siteKeyPath = Path.Combine(Root, "site.key");
    var nodeCertPath = Path.Combine(Root, "node.crt");
    var nodeKeyPath = Path.Combine(Root, "node.key");
    CaPath = Path.Combine(Root, "ca.crt");
    MembershipPath = Path.Combine(Root, "membership.json");
    Pki.Write(SiteCertificate, siteCertPath, siteKeyPath);
    Pki.Write(NodeCertificate, nodeCertPath, nodeKeyPath);
    File.WriteAllText(CaPath, Pki.Authority.ExportCertificatePem());

    SiteOptions = new LinkOptions
    {
      Role = LinkOptions.RoleSite,
      LocalPort = SiteLocalPort,
      LinkPort = SiteLinkPort,
      Identity = LiveLinkData.SiteIdentity,
      CertPath = siteCertPath,
      KeyPath = siteKeyPath,
      CaPath = CaPath,
      MembershipPath = MembershipPath,
      HeartbeatInterval = TimeSpan.FromMilliseconds(LiveLinkData.HeartbeatMs),
      ReconnectMin = TimeSpan.FromMilliseconds(LiveLinkData.ReconnectMinMs),
      ReconnectMax = TimeSpan.FromMilliseconds(LiveLinkData.ReconnectMaxMs),
      CallTimeout = TimeSpan.FromMilliseconds(LiveLinkData.CallTimeoutMs),
    };
    NodeOptions = SiteOptions with
    {
      Role = LinkOptions.RoleNode,
      LocalPort = NodeLocalPort,
      LinkPort = NodeLinkPort,
      Identity = LiveLinkData.NodeIdentity,
      CertPath = nodeCertPath,
      KeyPath = nodeKeyPath,
    };
    _siteMaterial = LinkTlsMaterial.Load(SiteOptions);
    _nodeMaterial = LinkTlsMaterial.Load(NodeOptions);
    SiteLinkFront = new TcpForwarder("127.0.0.1", SiteLinkPort);
    NodeLinkFront = new TcpForwarder("127.0.0.1", NodeLinkPort);
    WriteMembership();
  }

  private static readonly ConcurrentDictionary<int, byte> ReservedPorts = new();

  /// <summary>Allocates a loopback port that stays reserved for this test process, so two
  /// allocations (or a following world while the previous one is still shutting down) cannot
  /// receive the same port from the ephemeral range.</summary>
  public static int FreePort()
  {
    while (true)
    {
      var listener = new TcpListener(IPAddress.Loopback, 0);
      listener.Start();
      var port = ((IPEndPoint)listener.LocalEndpoint).Port;
      listener.Stop();
      if (ReservedPorts.TryAdd(port, 0))
        return port;
    }
  }

  public void WriteMembership(LinkMembershipDocument? document = null)
  {
    var json = JsonSerializer.Serialize(document ?? BuildDocument(), FileLinkMembership.JsonOptions);
    var temp = MembershipPath + ".tmp";
    File.WriteAllText(temp, json);
    File.Move(temp, MembershipPath, overwrite: true);
  }

  public LinkMembershipDocument BuildDocument(
    bool memberActive = true, string? reverseAddress = null,
    IReadOnlyDictionary<string, string>? services = null) => new()
  {
    AuthorityId = LiveLinkData.AuthorityId,
    Site = new LinkSitePeer
    {
      Identity = LiveLinkData.SiteIdentity,
      CertSha256 = LinkTlsMaterial.Sha256Fingerprint(SiteCertificate),
      LinkAddress = $"https://127.0.0.1:{SiteLinkFront.Port}",
    },
    Members =
    [
      new LinkMember
      {
        ServerId = LiveLinkData.ServerId,
        MembershipId = LiveLinkData.MembershipId,
        LinkId = LiveLinkData.LinkId,
        Identity = LiveLinkData.NodeIdentity,
        CertSha256 = LinkTlsMaterial.Sha256Fingerprint(NodeCertificate),
        ReverseAddress = reverseAddress ?? $"https://127.0.0.1:{NodeLinkFront.Port}",
        Active = memberActive,
        Services = services ?? new Dictionary<string, string>(StringComparer.Ordinal)
        {
          [LinkRoutes.ServiceKindFs] = LiveLinkData.FsAppId,
          [LinkRoutes.ServiceKindMedia] = LiveLinkData.ServerId,
          [ServiceKinds.Live] = "vmssingleton",
        },
        Scope = new LinkMembershipScope
        {
          CameraIds = [LiveLinkData.AllowedCamera],
          ClipUids = [LiveLinkData.AllowedClip.ToString(), LiveLinkData.DeniedClip.ToString()],
          MaxLimit = LiveLinkData.ScopeMaxLimit,
        },
      },
    ],
  };

  public async Task StartAsync()
  {
    var daprd = LiveDaprd.Resolve()
      ?? throw new InvalidOperationException("daprd is not available");
    var siteResolver = Path.Combine(Root, "site-nr.db");
    var nodeResolver = Path.Combine(Root, "node-nr.db");
    var components = Path.Combine(Root, "components");
    Directory.CreateDirectory(components);
    File.WriteAllText(Path.Combine(components, "statestore.yaml"), """
      apiVersion: dapr.io/v1alpha1
      kind: Component
      metadata:
        name: statestore
      spec:
        type: state.in-memory
        version: v1
      """);
    File.WriteAllText(Path.Combine(components, "orderpubsub.yaml"), """
      apiVersion: dapr.io/v1alpha1
      kind: Component
      metadata:
        name: orderpubsub
      spec:
        type: pubsub.in-memory
        version: v1
      """);
    var siteConfig = WriteResolverConfig(Path.Combine(Root, "site-config.yaml"), siteResolver);
    var nodeConfig = WriteResolverConfig(Path.Combine(Root, "node-config.yaml"), nodeResolver);

    // Fixture FS app and the fake VmsCfg host listen before their sidecars ask for them.
    _fixtureHost = await StartFixtureHostAsync(FixtureFsPort, Fixture);
    _cfgHost = await StartCfgHostAsync(CfgHostPort, Cfg);

    var vmsSingletonDll = typeof(LinkRoutes).Assembly.Location;
    var vmsSingletonDir = Path.GetDirectoryName(vmsSingletonDll)!;
    var siteEnv = LinkEnv(nodeLocal: false)
      .Concat(new Dictionary<string, string?>
      {
        ["APP_ID"] = LiveLinkData.SiteSingletonAppId,
        ["TAVMS_ROLE"] = LinkOptions.RoleSite,
        ["SINGLETON_VMS_PORT"] = SiteLocalPort.ToString(),
        ["DAPR_CFG_APP_ID"] = LiveLinkData.ConfigAppId,
        ["DAPR_MAP_APP_ID"] = LiveLinkData.MapAppId,
        ["DAPR_STATE_STORE_NAME"] = LiveLinkData.StateStoreName,
        ["PUBSUB_NAME"] = LiveLinkData.PubSubName,
        ["DAPR_GRPC_PORT"] = SiteSingletonDapr.Grpc.ToString(),
        ["DAPR_HTTP_PORT"] = SiteSingletonDapr.Http.ToString(),
        ["DAPR_API_TOKEN"] = LiveLinkData.SiteSingletonDaprToken,
        ["APP_API_TOKEN"] = LiveLinkData.SiteSingletonAppToken,
      })
      .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
    var nodeEnv = LinkEnv(nodeLocal: true)
      .Concat(new Dictionary<string, string?>
      {
        ["APP_ID"] = LiveLinkData.SiteSingletonAppId,
        ["TAVMS_ROLE"] = LinkOptions.RoleNode,
        ["SINGLETON_VMS_PORT"] = NodeLocalPort.ToString(),
        ["DAPR_CFG_APP_ID"] = LiveLinkData.ConfigAppId,
        ["DAPR_GRPC_PORT"] = NodeSingletonDapr.Grpc.ToString(),
        ["DAPR_HTTP_PORT"] = NodeSingletonDapr.Http.ToString(),
        ["DAPR_API_TOKEN"] = LiveLinkData.NodeSingletonDaprToken,
        ["APP_API_TOKEN"] = LiveLinkData.NodeSingletonAppToken,
        ["MEDIA_SERVER_PAIRS"] = LiveLinkData.MediaServerPairs,
      })
      .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

    StartDotnet("site-vmssingleton", vmsSingletonDll, vmsSingletonDir, siteEnv);
    StartDotnet("node-vmssingleton", vmsSingletonDll, vmsSingletonDir, nodeEnv);

    // Sidecars are started one by one: the SQLite name resolver migrates the shared file on
    // first start and concurrent migrations fail with SQLITE_BUSY even with busyTimeout set.
    StartSidecar("site-singleton-dapr", daprd, LiveLinkData.SiteSingletonAppId, SiteLocalPort,
      SiteSingletonDapr, components, siteConfig, LiveLinkData.SiteSingletonDaprToken, LiveLinkData.SiteSingletonAppToken);
    await WaitForSidecarAsync("site-singleton-dapr", SiteSingletonDapr, LiveLinkData.SiteSingletonDaprToken);
    StartSidecar("site-client-dapr", daprd, LiveLinkData.SiteClientAppId, null,
      SiteClientDapr, components, siteConfig, LiveLinkData.SiteClientDaprToken, null);
    await WaitForSidecarAsync("site-client-dapr", SiteClientDapr, LiveLinkData.SiteClientDaprToken);
    // Each contour resolves vmscfg to the fake VmsCfg host through its own sidecar; the link
    // reserves session numbers on Site and records accepted maxima on Node through it.
    StartSidecar("site-cfg-dapr", daprd, LiveLinkData.ConfigAppId, CfgHostPort,
      SiteCfgDapr, components, siteConfig, LiveLinkData.CfgDaprToken, null);
    await WaitForSidecarAsync("site-cfg-dapr", SiteCfgDapr, LiveLinkData.CfgDaprToken);
    StartSidecar("node-singleton-dapr", daprd, LiveLinkData.SiteSingletonAppId, NodeLocalPort,
      NodeSingletonDapr, components, nodeConfig, LiveLinkData.NodeSingletonDaprToken, LiveLinkData.NodeSingletonAppToken);
    await WaitForSidecarAsync("node-singleton-dapr", NodeSingletonDapr, LiveLinkData.NodeSingletonDaprToken);
    StartSidecar("node-fs-dapr", daprd, LiveLinkData.FsAppId, FixtureFsPort,
      NodeFsDapr, components, nodeConfig, LiveLinkData.NodeFsDaprToken, LiveLinkData.NodeFsAppToken);
    await WaitForSidecarAsync("node-fs-dapr", NodeFsDapr, LiveLinkData.NodeFsDaprToken);
    StartSidecar("node-cfg-dapr", daprd, LiveLinkData.ConfigAppId, CfgHostPort,
      NodeCfgDapr, components, nodeConfig, LiveLinkData.CfgDaprToken, null);
    await WaitForSidecarAsync("node-cfg-dapr", NodeCfgDapr, LiveLinkData.CfgDaprToken);

    await WaitForChainAsync();
    Fixture.Reset();
  }

  private Dictionary<string, string?> LinkEnv(bool nodeLocal)
  {
    var options = nodeLocal ? NodeOptions : SiteOptions;
    return new Dictionary<string, string?>
    {
      [LinkOptions.PortEnv] = options.LinkPort.ToString(),
      [LinkOptions.IdentityEnv] = options.Identity,
      [LinkOptions.CertEnv] = options.CertPath,
      [LinkOptions.KeyEnv] = options.KeyPath,
      [LinkOptions.CaEnv] = options.CaPath,
      [LinkOptions.MembershipEnv] = options.MembershipPath,
      [LinkOptions.HeartbeatEnv] = ((int)options.HeartbeatInterval.TotalMilliseconds).ToString(),
      [LinkOptions.ReconnectMinEnv] = ((int)options.ReconnectMin.TotalMilliseconds).ToString(),
      [LinkOptions.ReconnectMaxEnv] = ((int)options.ReconnectMax.TotalMilliseconds).ToString(),
      [LinkOptions.CallTimeoutEnv] = ((int)options.CallTimeout.TotalMilliseconds).ToString(),
    };
  }

  private static string WriteResolverConfig(string path, string resolverDb)
  {
    File.WriteAllText(path, $$"""
      apiVersion: dapr.io/v1alpha1
      kind: Configuration
      metadata:
        name: live-link
      spec:
        nameResolution:
          component: "sqlite"
          version: "v1"
          configuration:
            connectionString: {{JsonSerializer.Serialize(resolverDb)}}
            busyTimeout: "5s"
      """);
    return path;
  }

  private static async Task<WebApplication> StartFixtureHostAsync(int port, LiveFixtureFsState state)
  {
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.Services.AddGrpc(o => o.EnableDetailedErrors = true);
    builder.Services.AddSingleton(state);
    builder.Services.AddSingleton<LiveFixtureFs>();
    builder.WebHost.ConfigureKestrel(kestrel =>
      kestrel.ListenLocalhost(port, listen => listen.Protocols = HttpProtocols.Http2));
    var app = builder.Build();
    app.MapGrpcService<LiveFixtureFs>();
    await app.StartAsync();
    return app;
  }

  private static async Task<WebApplication> StartCfgHostAsync(int port, LiveCfgState state)
  {
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.Services.AddGrpc(o => o.EnableDetailedErrors = true);
    builder.Services.AddSingleton(state);
    builder.Services.AddSingleton<LiveCfgHost>();
    builder.WebHost.ConfigureKestrel(kestrel =>
      kestrel.ListenLocalhost(port, listen => listen.Protocols = HttpProtocols.Http2));
    var app = builder.Build();
    app.MapGrpcService<LiveCfgHost>();
    await app.StartAsync();
    return app;
  }

  private void StartSidecar(
    string name, string daprd, string appId, int? appPort, DaprPorts ports, string components,
    string config, string daprApiToken, string? appApiToken)
  {
    var args = new List<string>
    {
      "--app-id", appId,
      "--app-protocol", "grpc",
      "--dapr-http-port", ports.Http.ToString(),
      "--dapr-grpc-port", ports.Grpc.ToString(),
      "--dapr-internal-grpc-port", ports.Internal.ToString(),
      "--dapr-internal-grpc-listen-address", "127.0.0.1",
      "--dapr-listen-addresses", "127.0.0.1",
      "--metrics-port", ports.Metrics.ToString(),
      "--metrics-listen-address", "127.0.0.1",
      "--resources-path", components,
      "--config", config,
      "--log-level", "warn",
    };
    if (appPort is not null)
    {
      args.Add("--app-port");
      args.Add(appPort.Value.ToString());
    }
    var env = new Dictionary<string, string?>
    {
      ["DAPR_HOST_IP"] = "127.0.0.1",
      ["DAPR_API_TOKEN"] = daprApiToken,
      ["APP_API_TOKEN"] = appApiToken,
    };
    _processes.Add(CapturedProcess.Start(name, daprd, args, env));
  }

  private void StartDotnet(
    string name, string dllPath, string workingDirectory, IReadOnlyDictionary<string, string?> env)
  {
    var fullEnv = new Dictionary<string, string?>(env, StringComparer.Ordinal);
    _processes.Add(CapturedProcess.Start(
      name, "dotnet", [dllPath], fullEnv, workingDirectory,
      removeEnvironmentPrefixes:
      [
        "DAPR_", "VMS_LINK_", "VMS_LIVE_", "TAVMS_", "SINGLETON_", "MEDIA_SERVER_PAIRS",
        "APP_ID", "APP_API_TOKEN",
      ]));
  }

  private async Task WaitForSidecarAsync(string name, DaprPorts ports, string token)
  {
    var deadline = Environment.TickCount64 + 20_000;
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
    var ready = false;
    while (Environment.TickCount64 < deadline && !ready)
    {
      ThrowIfExited();
      try
      {
        using var request = new HttpRequestMessage(HttpMethod.Get,
          $"http://127.0.0.1:{ports.Http}/v1.0/healthz/outbound");
        request.Headers.TryAddWithoutValidation("dapr-api-token", token);
        using var response = await http.SendAsync(request);
        ready = response.IsSuccessStatusCode;
      }
      catch (Exception)
      {
      }
      if (!ready)
        await Task.Delay(100);
    }
    if (!ready)
      throw new TimeoutException($"{name} did not become ready.\n{DescribeLogs()}");
  }

  private async Task WaitForChainAsync()
  {
    var deadline = Environment.TickCount64 + 20_000;
    Exception? last = null;
    while (Environment.TickCount64 < deadline)
    {
      ThrowIfExited();
      try
      {
        var client = CreateSiteFsClient();
        using var call = client.GetFsActivityAsync(new GetFsActivityRequest { Limit = 1 });
        await call.ResponseAsync.WaitAsync(TimeSpan.FromSeconds(2));
        return;
      }
      catch (Exception ex)
      {
        last = ex;
        await Task.Delay(100);
      }
    }
    throw new TimeoutException(
      $"full Site -> Node link chain did not become ready: {last?.Message}\n{DescribeLogs()}");
  }

  public async Task WaitUntilChainCallSucceedsAsync(int timeoutMs = 10_000)
  {
    var deadline = Environment.TickCount64 + timeoutMs;
    Exception? last = null;
    while (Environment.TickCount64 < deadline)
    {
      ThrowIfExited();
      try
      {
        var client = CreateSiteFsClient();
        using var call = client.GetFsActivityAsync(new GetFsActivityRequest { Limit = 1 });
        await call.ResponseAsync.WaitAsync(TimeSpan.FromSeconds(2));
        return;
      }
      catch (Exception ex)
      {
        last = ex;
        await Task.Delay(100);
      }
    }
    throw new TimeoutException(
      $"full Site -> Node link chain did not recover: {last?.Message}\n{DescribeLogs()}");
  }

  public void ThrowIfExited()
  {
    foreach (var process in _processes)
    {
      if (process.Process.HasExited)
        throw new InvalidOperationException(
          $"process {process.Name} exited with code {process.Process.ExitCode}\n{DescribeLogs()}");
    }
  }

  public FsService.FsServiceClient CreateSiteFsClient()
  {
    using var _ = SiteClientEnv();
    var factory = DaprServiceInvokerFactory.FromEnvironment();
    return new FsService.FsServiceClient(factory.Get(
      ServiceTarget.Node(ServiceKinds.Fs, LiveLinkData.FsAppId, LiveLinkData.ServerId)));
  }

  public FsService.FsServiceClient CreateDirectSiteFsClient(string appId)
  {
    using var _ = SiteClientEnv();
    return new FsService.FsServiceClient(DaprInvocation.CreateInvoker(appId));
  }

  public FsService.FsServiceClient CreateSiteSingletonFsClient()
  {
    using var _ = SiteClientEnv();
    return new FsService.FsServiceClient(DaprInvocation.CreateInvoker(LiveLinkData.SiteSingletonAppId));
  }




  private EnvScope SiteClientEnv() => new(new Dictionary<string, string?>
  {
    ["DAPR_GRPC_PORT"] = SiteClientDapr.Grpc.ToString(),
    ["DAPR_HTTP_PORT"] = SiteClientDapr.Http.ToString(),
    ["DAPR_HOST_IP"] = "127.0.0.1",
    ["DAPR_API_TOKEN"] = LiveLinkData.SiteClientDaprToken,
    [LinkInvocation.ForwardAppIdEnv] = LiveLinkData.SiteSingletonAppId,
  });

  public GrpcChannel CreateNodeLinkChannelFromSite()
  {
    var http = LinkTlsMaterial.CreateHttpClient(
      $"https://127.0.0.1:{NodeLinkPort}", LinkTlsMaterial.Sha256Fingerprint(NodeCertificate),
      SiteCertificate, Pki.Authority);
    return GrpcChannel.ForAddress($"https://127.0.0.1:{NodeLinkPort}", new GrpcChannelOptions
    {
      HttpClient = http,
      DisposeHttpClient = true,
    });
  }

  public GrpcChannel CreateSiteLinkChannelFromNode()
  {
    var http = LinkTlsMaterial.CreateHttpClient(
      $"https://127.0.0.1:{SiteLinkPort}", LinkTlsMaterial.Sha256Fingerprint(SiteCertificate),
      NodeCertificate, Pki.Authority);
    return GrpcChannel.ForAddress($"https://127.0.0.1:{SiteLinkPort}", new GrpcChannelOptions
    {
      HttpClient = http,
      DisposeHttpClient = true,
    });
  }

  public string DescribeLogs() => string.Join("\n\n", _processes.Select(p =>
    $"--- {p.Name} ---\n{p.Tail(12)}"));

  public async ValueTask DisposeAsync()
  {
    for (var i = _processes.Count - 1; i >= 0; i--)
    {
      try { await _processes[i].StopAsync(); } catch (Exception) { }
    }
    if (_cfgHost is not null)
    {
      try { await _cfgHost.StopAsync(); } catch (Exception) { }
      await _cfgHost.DisposeAsync();
    }
    if (_fixtureHost is not null)
    {
      try { await _fixtureHost.StopAsync(); } catch (Exception) { }
      await _fixtureHost.DisposeAsync();
    }
    await SiteLinkFront.DisposeAsync();
    await NodeLinkFront.DisposeAsync();
    _siteMaterial.Dispose();
    _nodeMaterial.Dispose();
    SiteCertificate.Dispose();
    NodeCertificate.Dispose();
    Pki.Dispose();
    try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
  }
}

/// <summary>
/// One contour with a caller sidecar and an inspector app behind its own sidecar, both on a
/// shared SQLite resolver. Used to observe exactly what a real daprd forwards to an app.
/// </summary>
internal sealed class LiveMetadataWorld : IAsyncDisposable
{
  private readonly List<CapturedProcess> _processes = [];
  private WebApplication? _host;
  private readonly string _root;
  private string _componentsDir = "";
  private string _configPath = "";
  private string _daprdPath = "";

  public int AppPort { get; } = LiveLinkWorld.FreePort();
  public DaprPorts CallerDapr { get; } = new();
  public DaprPorts InspectorDapr { get; } = new();
  public LiveFixtureFsState InspectorState { get; } = new() { ExpectedAppToken = LiveLinkData.InspectorAppToken };

  public LiveMetadataWorld()
  {
    _root = Path.Combine(Path.GetTempPath(), "ta-vms-live-metadata-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(_root);
  }

  public async Task StartAsync()
  {
    _daprdPath = LiveDaprd.Resolve()
      ?? throw new InvalidOperationException("daprd is not available");
    _componentsDir = Path.Combine(_root, "components");
    Directory.CreateDirectory(_componentsDir);
    File.WriteAllText(Path.Combine(_componentsDir, "statestore.yaml"), """
      apiVersion: dapr.io/v1alpha1
      kind: Component
      metadata:
        name: statestore
      spec:
        type: state.in-memory
        version: v1
      """);
    _configPath = Path.Combine(_root, "config.yaml");
    File.WriteAllText(_configPath, $$"""
      apiVersion: dapr.io/v1alpha1
      kind: Configuration
      metadata:
        name: live-metadata
      spec:
        nameResolution:
          component: "sqlite"
          version: "v1"
          configuration:
            connectionString: {{JsonSerializer.Serialize(Path.Combine(_root, "nr.db"))}}
            busyTimeout: "5s"
      """);

    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.Services.AddGrpc(o => o.EnableDetailedErrors = true);
    builder.Services.AddSingleton(InspectorState);
    builder.Services.AddSingleton<LiveFixtureFs>();
    builder.WebHost.ConfigureKestrel(kestrel =>
      kestrel.ListenLocalhost(AppPort, listen => listen.Protocols = HttpProtocols.Http2));
    var app = builder.Build();
    app.MapGrpcService<LiveFixtureFs>();
    await app.StartAsync();
    _host = app;

    StartSidecar("metadata-inspector-dapr", LiveLinkData.InspectorAppId, AppPort, InspectorDapr,
      LiveLinkData.InspectorDaprToken, LiveLinkData.InspectorAppToken);
    await WaitForSidecarAsync("metadata-inspector-dapr", InspectorDapr, LiveLinkData.InspectorDaprToken);
    StartSidecar("metadata-caller-dapr", LiveLinkData.SiteClientAppId, null, CallerDapr,
      LiveLinkData.SiteClientDaprToken, null);
    await WaitForSidecarAsync("metadata-caller-dapr", CallerDapr, LiveLinkData.SiteClientDaprToken);
    InspectorState.Reset();
  }

  private void StartSidecar(
    string name, string appId, int? appPort, DaprPorts ports, string daprToken, string? appToken)
  {
    var args = new List<string>
    {
      "--app-id", appId,
      "--app-protocol", "grpc",
      "--dapr-http-port", ports.Http.ToString(),
      "--dapr-grpc-port", ports.Grpc.ToString(),
      "--dapr-internal-grpc-port", ports.Internal.ToString(),
      "--dapr-internal-grpc-listen-address", "127.0.0.1",
      "--dapr-listen-addresses", "127.0.0.1",
      "--metrics-port", ports.Metrics.ToString(),
      "--metrics-listen-address", "127.0.0.1",
      "--resources-path", _componentsDir,
      "--config", _configPath,
      "--log-level", "warn",
    };
    if (appPort is not null)
    {
      args.Add("--app-port");
      args.Add(appPort.Value.ToString());
    }
    _processes.Add(CapturedProcess.Start(name, _daprdPath, args, new Dictionary<string, string?>
    {
      ["DAPR_HOST_IP"] = "127.0.0.1",
      ["DAPR_API_TOKEN"] = daprToken,
      ["APP_API_TOKEN"] = appToken,
    }));
  }

  private async Task WaitForSidecarAsync(string name, DaprPorts ports, string token)
  {
    var deadline = Environment.TickCount64 + 20_000;
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
    while (Environment.TickCount64 < deadline)
    {
      foreach (var process in _processes)
      {
        if (process.Process.HasExited)
          throw new InvalidOperationException(
            $"process {process.Name} exited with code {process.Process.ExitCode}\n{DescribeLogs()}");
      }
      try
      {
        using var request = new HttpRequestMessage(HttpMethod.Get,
          $"http://127.0.0.1:{ports.Http}/v1.0/healthz/outbound");
        request.Headers.TryAddWithoutValidation("dapr-api-token", token);
        using var response = await http.SendAsync(request);
        if (response.IsSuccessStatusCode)
          return;
      }
      catch (Exception)
      {
      }
      await Task.Delay(100);
    }
    throw new TimeoutException($"{name} did not become ready.\n{DescribeLogs()}");
  }

  private EnvScope CallerEnv(bool forward) => new(new Dictionary<string, string?>
  {
    ["DAPR_GRPC_PORT"] = CallerDapr.Grpc.ToString(),
    ["DAPR_HTTP_PORT"] = CallerDapr.Http.ToString(),
    ["DAPR_HOST_IP"] = "127.0.0.1",
    ["DAPR_API_TOKEN"] = LiveLinkData.SiteClientDaprToken,
    [LinkInvocation.ForwardAppIdEnv] = forward ? LiveLinkData.InspectorAppId : null,
  });

  public FsService.FsServiceClient CreateForwardedClient()
  {
    using var _ = CallerEnv(forward: true);
    var factory = DaprServiceInvokerFactory.FromEnvironment();
    return new FsService.FsServiceClient(factory.Get(
      ServiceTarget.Node(ServiceKinds.Fs, LiveLinkData.FsAppId, LiveLinkData.ServerId)));
  }

  public FsService.FsServiceClient CreateWrappedClient()
  {
    using var _ = CallerEnv(forward: false);
    return new FsService.FsServiceClient(DaprInvocation.CreateInvoker(LiveLinkData.InspectorAppId));
  }

  public FsService.FsServiceClient CreatePlainSdkClient()
  {
    using var _ = CallerEnv(forward: false);
    return new FsService.FsServiceClient(
      Dapr.Client.DaprClient.CreateInvocationInvoker(LiveLinkData.InspectorAppId));
  }

  public string DescribeLogs() => string.Join("\n\n", _processes.Select(p =>
    $"--- {p.Name} ---\n{p.Tail(12)}"));

  public async ValueTask DisposeAsync()
  {
    for (var i = _processes.Count - 1; i >= 0; i--)
    {
      try { await _processes[i].StopAsync(); } catch (Exception) { }
    }
    if (_host is not null)
    {
      try { await _host.StopAsync(); } catch (Exception) { }
      await _host.DisposeAsync();
    }
    try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
  }
}

internal sealed class DaprPorts
{
  public int Http { get; } = LiveLinkWorld.FreePort();
  public int Grpc { get; } = LiveLinkWorld.FreePort();
  public int Internal { get; } = LiveLinkWorld.FreePort();
  public int Metrics { get; } = LiveLinkWorld.FreePort();
}

/// <summary>In-memory VmsCfg link membership and session numbers for the live link fixture.
/// Mirrors the durable VmsCfg RPC contract: reserve returns strictly higher numbers per
/// membership; record accepts only a welcome number newer than the accepted maximum; both
/// require the known active test membership.</summary>
internal sealed class LiveCfgState
{
  private readonly object _gate = new();
  private readonly Dictionary<string, Row> _rows = new(StringComparer.Ordinal);

  private sealed class Row
  {
    public string LinkId = LiveLinkData.LinkId;
    public bool Active = true;
    public ulong Next = 1;
    public ulong Accepted;
  }

  private static string Key(string authorityId, string memberId, string membershipId) =>
    $"{authorityId}\n{memberId}\n{membershipId}";

  private Row? Lookup(string authorityId, string memberId, string membershipId, string linkId)
  {
    var key = Key(authorityId, memberId, membershipId);
    if (!_rows.TryGetValue(key, out var row))
    {
      if (authorityId == LiveLinkData.AuthorityId &&
          memberId == LiveLinkData.ServerId &&
          membershipId == LiveLinkData.MembershipId &&
          linkId == LiveLinkData.LinkId)
      {
        row = new Row();
        _rows[key] = row;
      }
    }
    return row is not null && row.Active &&
           string.Equals(row.LinkId, linkId, StringComparison.Ordinal)
      ? row
      : null;
  }

  public (bool Success, ulong Number, string Message) Reserve(
    string authorityId, string memberId, string membershipId, string linkId)
  {
    lock (_gate)
    {
      var row = Lookup(authorityId, memberId, membershipId, linkId);
      if (row is null)
        return (false, 0, "link membership is not current and active");
      return (true, row.Next++, string.Empty);
    }
  }

  public (bool Success, string Message) Record(
    string authorityId, string memberId, string membershipId, string linkId, ulong sessionNumber)
  {
    lock (_gate)
    {
      var row = Lookup(authorityId, memberId, membershipId, linkId);
      if (row is null)
        return (false, "link membership is not current and active");
      if (sessionNumber == 0 || sessionNumber <= row.Accepted)
        return (false, "session number is not newer than the accepted maximum");
      row.Accepted = sessionNumber;
      return (true, string.Empty);
    }
  }
}

internal sealed class LiveCfgHost(LiveCfgState state) : CfgService.CfgServiceBase
{
  public override Task<LinkSessionReservation> ReserveLinkSession(
    LinkSessionReservationRequest request, ServerCallContext context)
  {
    var (success, number, message) = state.Reserve(
      request.AuthorityId, request.MemberId, request.MembershipId, request.LinkId);
    return Task.FromResult(new LinkSessionReservation
    {
      Success = success,
      SessionNumber = number,
      Message = message,
    });
  }

  public override Task<Vms.Cfg.OperationStatus> RecordLinkSession(
    RecordLinkSessionRequest request, ServerCallContext context)
  {
    var (success, message) = state.Record(
      request.AuthorityId, request.MemberId, request.MembershipId, request.LinkId,
      request.SessionNumber);
    return Task.FromResult(new Vms.Cfg.OperationStatus { Success = success, Message = message });
  }
}
