using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Analytics;
using Grpc.Core;
using Grpc.Net.Client;
using VmsLog;

namespace VmsAnalytics.Tests;

/// <summary>
/// Live check of the analytics worker boundary: a real video_a worker process and two real daprd
/// sidecars (the node's worker sidecar and the VmsAnalytics caller sidecar) on a shared SQLite
/// resolver. The normal VmsAnalytics invoker path reaches the worker through the caller's local
/// sidecar, while a direct callback without the worker's APP_API_TOKEN is refused and the worker
/// listens on loopback only. Skipped when daprd or the video_a binary/models are absent.
/// </summary>
public sealed class WorkerDaprLiveTests : IDisposable
{
  private const string WorkerAppId = "analytics-worker-east";
  private const string CallerAppId = "vmsanalytics-east";
  private const string WorkerAppToken = "worker-app-token";
  private const string WorkerSidecarToken = "worker-sidecar-token";
  private const string CallerAppToken = "caller-app-token";
  private const string CallerSidecarToken = "caller-sidecar-token";
  private const string WatchId = "live-worker-probe";
  private const string Loopback = "127.0.0.1";
  private const string LoopbackHex = "0100007F";
  private const string LoopbackV6MappedHex = "0000000000000000FFFF00000100007F";
  private const string LoopbackV6Hex = "00000000000000000000000001000000";
  private const string WildcardHex = "00000000";
  private const string ModelsDirectoryName = "models";
  private const string WorkerFileName = "analytics-worker";
  private const string ReidIntervalSeconds = "15";
  private const string VideoDecoder = "cpu";
  private const string InferenceDevice = "CPU";
  private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(90);
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

  private readonly string _work = Directory.CreateTempSubdirectory("tavms-worker-live").FullName;
  private readonly List<Process> _processes = [];

  public void Dispose()
  {
    foreach (var process in _processes)
    {
      try
      {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
      }
      catch (InvalidOperationException)
      {
      }
      process.Dispose();
    }
    try { Directory.Delete(_work, true); } catch (IOException) { }
  }

  private sealed class WorkerLiveFactAttribute : FactAttribute
  {
    public WorkerLiveFactAttribute()
    {
      if (ResolveDaprd() is null)
        Skip = "daprd is not available (set VMS_LIVE_DAPRD or install ~/.dapr/bin/daprd)";
      else if (ResolveWorker() is null)
        Skip = "video_a analytics-worker binary/models are not available " +
          "(build ../video_a or set VMS_VIDEO_A_WORKER and VMS_VIDEO_A_MODELS)";
    }
  }

  private static string? ResolveDaprd()
  {
    var configured = Environment.GetEnvironmentVariable("VMS_LIVE_DAPRD");
    if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
    foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
               .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
    {
      var candidate = Path.Combine(dir, OperatingSystem.IsWindows() ? "daprd.exe" : "daprd");
      if (File.Exists(candidate)) return candidate;
    }
    var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
      ".dapr", "bin", OperatingSystem.IsWindows() ? "daprd.exe" : "daprd");
    return File.Exists(local) ? local : null;
  }

  private static string? ResolveWorker()
  {
    var configured = Environment.GetEnvironmentVariable("VMS_VIDEO_A_WORKER");
    if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
    var videoA = FindSibling("video_a");
    if (videoA is null) return null;
    var candidate = Path.Combine(videoA, "build", WorkerFileName);
    return File.Exists(candidate) ? candidate : null;
  }

  private static string? ResolveModels()
  {
    var configured = Environment.GetEnvironmentVariable("VMS_VIDEO_A_MODELS");
    if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured)) return configured;
    var videoA = FindSibling("video_a");
    if (videoA is null) return null;
    var models = Path.Combine(videoA, ModelsDirectoryName);
    return Directory.Exists(models) ? models : null;
  }

  private static string? FindSibling(string name)
  {
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
    {
      if (File.Exists(Path.Combine(dir.FullName, "dotnet", "ta_vms.sln")))
        return Path.Combine(dir.Parent?.FullName ?? dir.FullName, name);
    }
    return null;
  }

  private static int FreePort()
  {
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
  }

  private Process StartProcess(
    string name, string fileName, IEnumerable<string> arguments,
    IReadOnlyDictionary<string, string?> environment, string? workingDirectory = null)
  {
    var info = new ProcessStartInfo
    {
      FileName = fileName,
      UseShellExecute = false,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      CreateNoWindow = true,
    };
    if (workingDirectory is not null) info.WorkingDirectory = workingDirectory;
    foreach (var argument in arguments) info.ArgumentList.Add(argument);
    foreach (var (key, value) in environment)
    {
      if (value is null) info.Environment.Remove(key);
      else info.Environment[key] = value;
    }
    var process = Process.Start(info) ?? throw new InvalidOperationException($"could not start {name}");
    var log = Path.Combine(_work, name + ".log");
    process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (_processes) File.AppendAllText(log, e.Data + "\n"); };
    process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (_processes) File.AppendAllText(log, e.Data + "\n"); };
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    _processes.Add(process);
    return process;
  }

  private string Logs()
  {
    var builder = new System.Text.StringBuilder();
    foreach (var file in Directory.GetFiles(_work, "*.log").OrderBy(f => f, StringComparer.Ordinal))
      builder.AppendLine($"--- {Path.GetFileName(file)} ---").AppendLine(File.ReadAllText(file));
    return builder.ToString();
  }

  private async Task WaitForPortAsync(int port, string what)
  {
    var deadline = Environment.TickCount64 + (long)WaitTimeout.TotalMilliseconds;
    while (Environment.TickCount64 < deadline)
    {
      if (_processes.Any(p => p.HasExited))
        throw new InvalidOperationException($"{what}: a process exited before ready\n{Logs()}");
      try
      {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromSeconds(1));
        return;
      }
      catch (Exception)
      {
      }
      await Task.Delay(250);
    }
    throw new TimeoutException($"{what}: port {port} did not open\n{Logs()}");
  }

  private async Task WaitForSidecarAsync(int httpPort, string daprToken, string name)
  {
    var deadline = Environment.TickCount64 + 20_000;
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
    while (Environment.TickCount64 < deadline)
    {
      if (_processes.Any(p => p.HasExited))
        throw new InvalidOperationException($"{name} exited before ready\n{Logs()}");
      try
      {
        using var request = new HttpRequestMessage(HttpMethod.Get,
          $"http://{Loopback}:{httpPort}/v1.0/healthz/outbound");
        request.Headers.TryAddWithoutValidation("dapr-api-token", daprToken);
        using var response = await http.SendAsync(request);
        if (response.IsSuccessStatusCode) return;
      }
      catch (Exception)
      {
      }
      await Task.Delay(100);
    }
    throw new TimeoutException($"{name} did not become ready\n{Logs()}");
  }

  private static string WriteResolverConfig(string path, string resolverDb)
  {
    File.WriteAllText(path, $$"""
      apiVersion: dapr.io/v1alpha1
      kind: Configuration
      metadata:
        name: worker-live
      spec:
        nameResolution:
          component: "sqlite"
          version: "v1"
          configuration:
            connectionString: {{System.Text.Json.JsonSerializer.Serialize(resolverDb)}}
            busyTimeout: "5s"
      """);
    return path;
  }

  private (int WorkerGrpc, int WorkerRtsp, int WorkerDaprGrpc, int WorkerDaprHttp, int WorkerDaprInternal,
    int WorkerMetrics, int CallerGrpc, int CallerHttp, int CallerInternal, int CallerMetrics) AllocatePorts()
  {
    var ports = new HashSet<int>();
    int Next()
    {
      while (true)
      {
        var port = FreePort();
        if (ports.Add(port)) return port;
      }
    }
    return (Next(), Next(), Next(), Next(), Next(), Next(), Next(), Next(), Next(), Next());
  }

  [WorkerLiveFact]
  public async Task VmsAnalytics_reaches_a_real_worker_through_the_local_daprd_and_the_worker_checks_tokens()
  {
    var daprd = ResolveDaprd() ?? throw new InvalidOperationException("daprd not found");
    var workerBinary = ResolveWorker() ?? throw new InvalidOperationException("worker binary not found");
    var models = ResolveModels() ?? throw new InvalidOperationException("worker models not found");
    var ports = AllocatePorts();
    var components = Path.Combine(_work, "components");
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
    var config = WriteResolverConfig(Path.Combine(_work, "config.yaml"),
      Path.Combine(_work, "nameresolution.db"));

    StartProcess("analytics-worker", workerBinary, [], new Dictionary<string, string?>
    {
      ["ANALYTICS_GRPC_PORT"] = ports.WorkerGrpc.ToString(),
      ["ANALYTICS_GRPC_BIND"] = Loopback,
      ["ANALYTICS_RTSP_PORT"] = ports.WorkerRtsp.ToString(),
      ["ANALYTICS_RTSP_BIND"] = Loopback,
      ["ANALYTICS_ADVERTISE_HOST"] = Loopback,
      ["ANALYTICS_MODEL_PATH"] = models,
      ["ANALYTICS_DEVICE"] = InferenceDevice,
      ["ANALYTICS_VIDEO_DECODER"] = VideoDecoder,
      ["ANALYTICS_REID_EMBED_INTERVAL_SEC"] = ReidIntervalSeconds,
      ["APP_API_TOKEN"] = WorkerAppToken,
    }, Path.GetDirectoryName(workerBinary));
    await WaitForPortAsync(ports.WorkerGrpc, "analytics-worker");

    StartProcess("worker-dapr", daprd,
    [
      "--app-id", WorkerAppId,
      "--app-port", ports.WorkerGrpc.ToString(),
      "--app-protocol", "grpc",
      "--dapr-grpc-port", ports.WorkerDaprGrpc.ToString(),
      "--dapr-http-port", ports.WorkerDaprHttp.ToString(),
      "--dapr-internal-grpc-port", ports.WorkerDaprInternal.ToString(),
      "--dapr-internal-grpc-listen-address", Loopback,
      "--dapr-listen-addresses", Loopback,
      "--metrics-port", ports.WorkerMetrics.ToString(),
      "--metrics-listen-address", Loopback,
      "--resources-path", components,
      "--config", config,
      "--log-level", "warn",
    ], new Dictionary<string, string?>
    {
      ["DAPR_HOST_IP"] = Loopback,
      ["DAPR_API_TOKEN"] = WorkerSidecarToken,
      ["APP_API_TOKEN"] = WorkerAppToken,
    });
    await WaitForSidecarAsync(ports.WorkerDaprHttp, WorkerSidecarToken, "worker-dapr");

    StartProcess("caller-dapr", daprd,
    [
      "--app-id", CallerAppId,
      "--app-protocol", "grpc",
      "--dapr-grpc-port", ports.CallerGrpc.ToString(),
      "--dapr-http-port", ports.CallerHttp.ToString(),
      "--dapr-internal-grpc-port", ports.CallerInternal.ToString(),
      "--dapr-internal-grpc-listen-address", Loopback,
      "--dapr-listen-addresses", Loopback,
      "--metrics-port", ports.CallerMetrics.ToString(),
      "--metrics-listen-address", Loopback,
      "--resources-path", components,
      "--config", config,
      "--log-level", "warn",
    ], new Dictionary<string, string?>
    {
      ["DAPR_HOST_IP"] = Loopback,
      ["DAPR_API_TOKEN"] = CallerSidecarToken,
      ["APP_API_TOKEN"] = CallerAppToken,
    });
    await WaitForSidecarAsync(ports.CallerHttp, CallerSidecarToken, "caller-dapr");

    // The worker's gRPC listener binds the loopback only, never a wildcard interface.
    if (OperatingSystem.IsLinux())
    {
      var portHex = ports.WorkerGrpc.ToString("X4");
      var listeners = new[] { "/proc/net/tcp", "/proc/net/tcp6" }
        .SelectMany(File.ReadAllLines)
        .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        .Where(parts => parts.Length > 3 && parts[3] == "0A" &&
          parts[1].EndsWith($":{portHex}", StringComparison.Ordinal))
        .Select(parts => parts[1][..parts[1].LastIndexOf(':')])
        .ToList();
      Assert.NotEmpty(listeners);
      var loopbackAddresses = new[] { LoopbackHex, LoopbackV6MappedHex, LoopbackV6Hex };
      Assert.All(listeners, address => Assert.Contains(address, loopbackAddresses));
      Assert.DoesNotContain(WildcardHex, listeners);
      Assert.DoesNotContain(new string('0', 32), listeners);
    }

    // The normal VmsAnalytics client path: local sidecar -> target app id from the node's env.
    var previousGrpc = Environment.GetEnvironmentVariable("DAPR_GRPC_PORT");
    var previousHttp = Environment.GetEnvironmentVariable("DAPR_HTTP_PORT");
    var previousToken = Environment.GetEnvironmentVariable("DAPR_API_TOKEN");
    try
    {
      Environment.SetEnvironmentVariable("DAPR_GRPC_PORT", ports.CallerGrpc.ToString());
      Environment.SetEnvironmentVariable("DAPR_HTTP_PORT", ports.CallerHttp.ToString());
      Environment.SetEnvironmentVariable("DAPR_API_TOKEN", CallerSidecarToken);
      using var timeout = new CancellationTokenSource(CallTimeout);
      var client = new AnalyticsWorkerClient(
        new AnalyticsService.AnalyticsServiceClient(DaprInvocation.CreateInvoker(WorkerAppId)));
      await client.StopWatchAsync(WatchId, timeout.Token);
    }
    finally
    {
      Environment.SetEnvironmentVariable("DAPR_GRPC_PORT", previousGrpc);
      Environment.SetEnvironmentVariable("DAPR_HTTP_PORT", previousHttp);
      Environment.SetEnvironmentVariable("DAPR_API_TOKEN", previousToken);
    }

    // Direct callbacks to the worker must carry its APP_API_TOKEN; another app's token is refused.
    using var channel = GrpcChannel.ForAddress($"http://{Loopback}:{ports.WorkerGrpc}");
    var raw = new AnalyticsService.AnalyticsServiceClient(channel);
    var request = new StopWatchRequest { WatchId = WatchId };
    var noToken = await Assert.ThrowsAsync<RpcException>(async () =>
      await raw.StopWatchAsync(request, cancellationToken: new CancellationTokenSource(CallTimeout).Token));
    Assert.Equal(StatusCode.Unauthenticated, noToken.StatusCode);
    var foreignToken = await Assert.ThrowsAsync<RpcException>(async () =>
    {
      using var timeout = new CancellationTokenSource(CallTimeout);
      var headers = new Metadata { { "dapr-api-token", CallerAppToken } };
      await raw.StopWatchAsync(request, headers, cancellationToken: timeout.Token);
    });
    Assert.Equal(StatusCode.Unauthenticated, foreignToken.StatusCode);
    using (var timeout = new CancellationTokenSource(CallTimeout))
    {
      var headers = new Metadata { { "dapr-api-token", WorkerAppToken } };
      var accepted = await raw.StopWatchAsync(request, headers, cancellationToken: timeout.Token);
      Assert.True(accepted.Success);
    }
  }
}
