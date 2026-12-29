using VmsLog;
using System.Text.Json.Nodes;
using Dapr.Client;
using Grpc.Core;
using Vms.Cfg;

namespace VmsIntegration.Contracts;

/// <summary>
/// Reads the instance's configuration from VmsCfg before the host's workers start: a poll
/// interval or a bind address is wiring, and cannot be changed after the first poll.
/// </summary>
/// <remarks>
/// A transport failure is retried — an adapter may start before VmsCfg or its sidecar is ready.
/// NOT_FOUND is an answer, not a failure: the process runs outside the definitions, and its
/// environment is its configuration.
/// </remarks>
public sealed class IntegrationInstanceConfigLoader
{
  private static readonly TimeSpan DefaultRetryInterval = TimeSpan.FromSeconds(5);

  private readonly CfgService.CfgServiceClient _cfg;
  private readonly TimeSpan _retryInterval;

  public IntegrationInstanceConfigLoader(
    CfgService.CfgServiceClient cfg,
    TimeSpan? retryInterval = null)
  {
    ArgumentNullException.ThrowIfNull(cfg);
    _cfg = cfg;
    _retryInterval = retryInterval ?? DefaultRetryInterval;
    if (_retryInterval <= TimeSpan.Zero)
      throw new InvalidOperationException("The retry interval must be positive");
  }

  /// <summary>The production loader: the adapter reaches VmsCfg through its own Dapr sidecar.</summary>
  public static IntegrationInstanceConfigLoader ForDapr(string cfgAppId)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(cfgAppId);
    return new IntegrationInstanceConfigLoader(
      new CfgService.CfgServiceClient(DaprInvocation.CreateInvoker(cfgAppId)));
  }

  public async Task<IntegrationInstanceConfig> LoadAsync(
    string appId,
    CancellationToken ct = default)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(appId);

    while (true)
    {
      try
      {
        var response = await _cfg.GetIntegrationInstanceConfigAsync(
          new GetIntegrationInstanceConfigRequest { AppId = appId },
          cancellationToken: ct);

        return new IntegrationInstanceConfig(
          found: true,
          string.IsNullOrWhiteSpace(response.ConfigJson)
            ? new JsonObject()
            : JsonNode.Parse(response.ConfigJson) as JsonObject ?? new JsonObject());
      }
      catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
      {
        return IntegrationInstanceConfig.Missing;
      }
      catch (RpcException ex) when (IsRetryable(ex.StatusCode))
      {
        Console.Error.WriteLine(
          $"Integration instance '{appId}': VmsCfg is not reachable " +
          $"({ex.StatusCode}); retrying in {_retryInterval.TotalSeconds:0.##}s");
      }

      await Task.Delay(_retryInterval, ct);
    }
  }

  // Unknown/Unavailable/DeadlineExceeded is Dapr failing to route the call, not VmsCfg's answer.
  private static bool IsRetryable(StatusCode statusCode) =>
    statusCode is StatusCode.Unavailable
      or StatusCode.DeadlineExceeded
      or StatusCode.Unknown;
}
