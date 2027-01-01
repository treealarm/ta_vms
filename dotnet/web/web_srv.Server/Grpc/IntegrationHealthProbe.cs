using VmsLog;
using System.Collections.Concurrent;
using Dapr.Client;
using Grpc.Core;
using Vms.Cfg;
using Vms.Integration;
using web_srv.Types.Dto;

namespace web_srv;

// One adapter's Health answer, reached through its Dapr app id. An interface so the aggregation
// (the part with the status rules) is testable without a running adapter.
public interface IAdapterHealthClient
{
  Task<HealthResponse> HealthAsync(string appId, CancellationToken ct, string? serverId = null);
}

public sealed class DaprAdapterHealthClient(IServiceInvokerFactory invokers) : IAdapterHealthClient
{
  private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

  // One client per explicit target, kept for the process lifetime: the factory owns the invoker
  // cache and the target carries the Node contour and service kind.
  private readonly ConcurrentDictionary<string, DeviceIntegration.DeviceIntegrationClient> _clients =
    new();

  public Task<HealthResponse> HealthAsync(
    string appId, CancellationToken ct, string? serverId = null) =>
    _clients.GetOrAdd(appId + "\n" + serverId, _ =>
        new DeviceIntegration.DeviceIntegrationClient(
          invokers.Get(ServiceTarget.Node(ServiceKinds.Integration, appId, serverId))))
      .HealthAsync(
        new HealthRequest(),
        new CallOptions(deadline: DateTime.UtcNow.Add(ProbeTimeout), cancellationToken: ct))
      .ResponseAsync;
}

// The aggregate health of one integration: read Builtin and the registered instances from VmsCfg,
// probe the live ones, and report healthy / degraded / unavailable without ever exposing app_id in
// the answer. Concurrent requests for the same integration share one probe, and the whole process
// runs at most four adapter probes at a time — one hanging adapter must not hang the page.
public sealed class IntegrationHealthProbe(
  CfgService.CfgServiceClient cfg,
  IAdapterHealthClient adapters)
{
  public const string Builtin = "builtin";
  public const string Healthy = "healthy";
  public const string Degraded = "degraded";
  public const string Unavailable = "unavailable";
  public const string Unknown = "unknown";

  private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan CfgTimeout = TimeSpan.FromSeconds(5);
  private const int MaxParallelProbes = 4;

  private static readonly SemaphoreSlim Slots =
    new(MaxParallelProbes, MaxParallelProbes);

  private readonly object _gate = new();
  private readonly Dictionary<string, (Task<IntegrationHealthDto> Task, DateTime ExpiresAt)>
    _cache = [];

  public async Task<IntegrationHealthDto> CheckAsync(string integrationId, CancellationToken ct)
  {
    Task<IntegrationHealthDto> task;
    lock (_gate)
    {
      var now = DateTime.UtcNow;
      // An unfinished probe stays shared past its TTL: replacing it would start a second one while
      // the first still holds a slot. A finished one is reused for the TTL.
      if (_cache.TryGetValue(integrationId, out var cached)
          && (!cached.Task.IsCompleted || cached.ExpiresAt > now))
      {
        task = cached.Task;
      }
      else
      {
        task = ProbeAsync(integrationId);
        _cache[integrationId] = (task, now.Add(CacheTtl));
      }
    }

    // The handler has its own, shorter deadline: stop waiting and leave the shared probe running.
    return await task.WaitAsync(ct);
  }

  private async Task<IntegrationHealthDto> ProbeAsync(string integrationId)
  {
    var checkedAt = DateTimeOffset.UtcNow;
    try
    {
      var summary = (await cfg.ListIntegrationsAsync(
          new ListIntegrationsRequest(), CfgOptions()))
        .Integrations.FirstOrDefault(i =>
          string.Equals(i.IntegrationId, integrationId, StringComparison.Ordinal));
      if (summary is null)
      {
        return new IntegrationHealthDto
        {
          Status = Unknown,
          LastError = $"integration '{integrationId}' is not registered",
          CheckedAt = checkedAt,
        };
      }

      if (summary.Builtin)
        return new IntegrationHealthDto { Status = Builtin, CheckedAt = checkedAt };

      var instances = (await cfg.ListIntegrationInstancesAsync(
          new ListIntegrationInstancesRequest { IntegrationId = integrationId }, CfgOptions()))
        .Instances;
      return await AggregateAsync(summary, instances);
    }
    catch (Exception ex)
    {
      return new IntegrationHealthDto
      {
        Status = Unknown,
        LastError = Describe(ex),
        CheckedAt = checkedAt,
      };
    }
  }

  // The decision half, public for the unit tests: every rule about status lives here.
  public async Task<IntegrationHealthDto> AggregateAsync(
    IntegrationSummary summary, IReadOnlyList<IntegrationInstance> instances)
  {
    var checkedAt = DateTimeOffset.UtcNow;
    if (summary.Builtin)
      return new IntegrationHealthDto { Status = Builtin, CheckedAt = checkedAt };

    var live = instances.Where(i => i.Available).ToList();
    var probes = await Task.WhenAll(live.Select(ProbeOneAsync));
    var failed = probes.Count(p => !p.Ok);

    return new IntegrationHealthDto
    {
      Status = Classify(builtin: false, live.Count, failed),
      Probed = live.Count,
      Failed = failed,
      ActiveDevices = probes.Where(p => p.Ok)
        .Sum(p => (int)(p.Response?.ActiveDevices ?? 0)),
      LastError = probes.FirstOrDefault(p => !p.Ok).Error,
      CheckedAt = checkedAt,
      InvalidConfigs = probes
        .Where(p => p.Response is not null)
        .SelectMany(p => p.Response!.InvalidConfigs)
        .Select(ToDto)
        .ToArray(),
    };
  }

  private async Task<(bool Ok, string? Error, HealthResponse? Response)> ProbeOneAsync(
    IntegrationInstance instance)
  {
    await Slots.WaitAsync();
    try
    {
      var response = await adapters.HealthAsync(
        instance.AppId, CancellationToken.None, instance.PlacementNode);
      return response.Ok
        ? (true, null, response)
        : (false,
          string.IsNullOrEmpty(response.LastError)
            ? $"instance '{instance.AppId}' reported not ok"
            : response.LastError,
          response);
    }
    catch (Exception ex)
    {
      return (false, Describe(ex), null);
    }
    finally
    {
      Slots.Release();
    }
  }

  // builtin is declared by the manifest. A regular integration with no live instance is
  // unavailable; if every live instance failed, the integration cannot serve either, so it is
  // unavailable rather than degraded.
  public static string Classify(bool builtin, int live, int failed)
  {
    if (builtin)
      return Builtin;
    if (live == 0)
      return Unavailable;
    if (failed == 0)
      return Healthy;
    if (failed < live)
      return Degraded;
    return Unavailable;
  }

  private static CallOptions CfgOptions() =>
    new(deadline: DateTime.UtcNow.Add(CfgTimeout));

  private static string Describe(Exception ex) =>
    ex is RpcException rpc && !string.IsNullOrEmpty(rpc.Status.Detail)
      ? rpc.Status.Detail
      : ex.Message;

  private static IntegrationInvalidConfigDto ToDto(InvalidDeviceConfig config) => new()
  {
    DeviceId = config.DeviceId,
    Errors = config.Errors.Select(error => new IntegrationConfigErrorDto
    {
      Field = error.Field,
      Code = error.Code,
      Message = error.Message,
    }).ToArray(),
  };
}
