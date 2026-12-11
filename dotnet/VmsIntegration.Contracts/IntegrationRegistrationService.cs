using Grpc.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vms.Cfg;
using VmsIntegration.Manifest;

namespace VmsIntegration.Contracts;

// Owns the instance's life: register once at process start, then say "still here" every 30
// seconds. Heartbeat carries only the pair (integration_id, app_id): the build version went with
// registration, and adapter diagnostics are served by Health on request.
//
// A request the registry refuses as malformed or contradictory is fatal — retrying it forever
// would hide a deployment error. Transport-shaped failures are retried with jitter.
public sealed class IntegrationRegistrationService(
  VmsIntegrationOptions options,
  IntegrationManifestLoader loader,
  CfgService.CfgServiceClient cfg,
  IHostApplicationLifetime lifetime,
  ILogger<IntegrationRegistrationService> logger) : BackgroundService
{
  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    RegisterIntegrationRequest request;
    try
    {
      var manifest = loader.LoadYaml(options.ManifestPath);
      request = new RegisterIntegrationRequest
      {
        IntegrationId = options.IntegrationId,
        AppId = options.AppId,
        ApiVersion = (uint)manifest.Integration.ApiVersion,
        Version = options.Version,
        ManifestJson = ManifestParser.ToCanonicalJson(manifest),
      };
    }
    catch (Exception ex)
    {
      logger.LogError(
        ex, "Manifest '{ManifestPath}' could not be loaded; the adapter stops", options.ManifestPath);
      StopWithFailure();
      return;
    }

    if (!await RegisterUntilAcceptedAsync(request, stoppingToken))
    {
      return;
    }

    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await cfg.HeartbeatAsync(
          new IntegrationHeartbeat
          {
            IntegrationId = options.IntegrationId,
            AppId = options.AppId,
          },
          cancellationToken: stoppingToken);
      }
      catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
      {
        logger.LogWarning(
          "VmsCfg no longer knows {IntegrationId}/{AppId}; registering again",
          options.IntegrationId, options.AppId);
        if (!await RegisterUntilAcceptedAsync(request, stoppingToken))
        {
          return;
        }
      }
      catch (RpcException ex) when (IsRetryable(ex.StatusCode))
      {
        logger.LogWarning(
          "Heartbeat of {IntegrationId}/{AppId} failed with {StatusCode}; retrying",
          options.IntegrationId, options.AppId, ex.StatusCode);
      }
      catch (RpcException ex)
      {
        logger.LogError(
          ex, "Heartbeat of {IntegrationId}/{AppId} was refused; the adapter stops",
          options.IntegrationId, options.AppId);
        StopWithFailure();
        return;
      }

      if (!await DelayAsync(options.HeartbeatInterval, 0.1, stoppingToken))
      {
        return;
      }
    }
  }

  private async Task<bool> RegisterUntilAcceptedAsync(
    RegisterIntegrationRequest request,
    CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await cfg.RegisterIntegrationAsync(request, cancellationToken: stoppingToken);
        logger.LogInformation(
          "Registered integration instance {IntegrationId}/{AppId}, version {Version}",
          options.IntegrationId, options.AppId, options.Version);
        return true;
      }
      catch (RpcException ex) when (IsRetryable(ex.StatusCode))
      {
        logger.LogWarning(
          "Registration of {IntegrationId}/{AppId} failed with {StatusCode}; retrying in {Interval}",
          options.IntegrationId, options.AppId, ex.StatusCode,
          options.RegistrationRetryInterval);
      }
      catch (RpcException ex)
      {
        logger.LogError(
          ex, "Registration of {IntegrationId}/{AppId} was refused; the adapter stops",
          options.IntegrationId, options.AppId);
        StopWithFailure();
        return false;
      }

      if (!await DelayAsync(options.RegistrationRetryInterval, 0.2, stoppingToken))
      {
        return false;
      }
    }

    return false;
  }

  // Jitter keeps a deployment's worth of adapters starting together from hitting VmsCfg in one
  // wave.
  private static async Task<bool> DelayAsync(
    TimeSpan interval,
    double jitterFraction,
    CancellationToken ct)
  {
    var milliseconds = interval.TotalMilliseconds;
    var jitter = (Random.Shared.NextDouble() * 2 - 1) * milliseconds * jitterFraction;

    try
    {
      await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, milliseconds + jitter)), ct);
      return true;
    }
    catch (OperationCanceledException)
    {
      return false;
    }
  }

  // Unknown is what Dapr's service invocation answers when the target app id cannot be resolved
  // or reached yet — an adapter that starts before VmsCfg must retry it, not stop.
  private static bool IsRetryable(StatusCode statusCode) =>
    statusCode is StatusCode.Unavailable
      or StatusCode.DeadlineExceeded
      or StatusCode.NotFound
      or StatusCode.Unknown;

  private void StopWithFailure()
  {
    Environment.ExitCode = 1;
    lifetime.StopApplication();
  }
}
