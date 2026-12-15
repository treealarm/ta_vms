using System.Text.Json;
using Dapr.Messaging.PublishSubscribe;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vms.Cfg;

namespace VmsIntegration.Contracts;

/// <summary>One device the registry assigned to this integration, with its generic configuration.</summary>
public sealed record IntegrationDevice(DeviceSummary Summary, Struct Fields);

/// <summary>
/// The adapter's read side of the device registry: its own devices, their configuration, and a
/// signal when the configuration changed. The registry is the truth; a message only makes the
/// adapter look again.
/// </summary>
/// <remarks>
/// The integration id is the filter — a subscriber on the shared topic drops every other
/// integration's event before doing any work. A poll every <see cref="VmsIntegrationOptions.DevicePollInterval"/>
/// is the backstop for a missed message and, for an adapter whose snapshots are its liveness, the
/// heartbeat the map's presence sweep reads. An empty <see cref="VmsIntegrationOptions.PubSubName"/>
/// disables the subscription and leaves polling only.
/// </remarks>
public sealed class IntegrationDeviceSource : IHostedService, IDisposable
{
  private const string Topic = "device-config-changed";
  private const int PageSize = 500;
  private static readonly TimeSpan SubscriptionRetry = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan SubscriptionLifetime = TimeSpan.FromMinutes(15);
  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
  };

  private readonly IServiceProvider _services;
  private readonly CfgService.CfgServiceClient _cfg;
  private readonly VmsIntegrationOptions _options;
  private readonly ILogger<IntegrationDeviceSource> _logger;
  private readonly CancellationTokenSource _cts = new();
  private readonly SemaphoreSlim _wake = new(0, 1);
  private volatile IReadOnlyList<IntegrationDevice> _current = [];

  public IntegrationDeviceSource(
    IServiceProvider services,
    CfgService.CfgServiceClient cfg,
    VmsIntegrationOptions options,
    ILogger<IntegrationDeviceSource> logger)
  {
    _services = services ?? throw new ArgumentNullException(nameof(services));
    _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
    _options = options ?? throw new ArgumentNullException(nameof(options));
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));
  }

  /// <summary>The most recently read set; empty until the first poll answers.</summary>
  public IReadOnlyList<IntegrationDevice> Current => _current;

  /// <summary>Raised after every successful poll, with the set that was read.</summary>
  public event Action<IReadOnlyList<IntegrationDevice>>? Changed;

  /// <summary>Reads every device of this integration, pages walked to the end.</summary>
  public async Task<IReadOnlyList<IntegrationDevice>> ListAsync(CancellationToken ct)
  {
    var devices = new List<IntegrationDevice>();
    var token = string.Empty;

    do
    {
      var page = await _cfg.ListDevicesAsync(new ListDevicesRequest
      {
        Integration = _options.IntegrationId,
        // The registry assigns every device to an instance; an adapter that polls another
        // instance's devices would duplicate snapshots. The map and web_srv pass no filter.
        InstanceAppId = _options.AppId,
        OrderBy = "id",
        PageSize = PageSize,
        PageToken = token,
      }, cancellationToken: ct);

      foreach (var summary in page.Devices)
      {
        var answer = await _cfg.GetDeviceAsync(
          new GetDeviceRequest { Id = summary.Id }, cancellationToken: ct);
        if (answer.Found && answer.Device?.Summary is not null)
          devices.Add(new IntegrationDevice(answer.Device.Summary, answer.Device.Generic?.Fields ?? new Struct()));
      }

      token = page.NextPageToken;
    }
    while (!string.IsNullOrEmpty(token));

    return devices;
  }

  public Task StartAsync(CancellationToken cancellationToken)
  {
    _ = PollLoopAsync(_cts.Token);
    if (!string.IsNullOrEmpty(_options.PubSubName))
      _ = SubscribeLoopAsync(_cts.Token);
    else
      _logger.LogInformation("No pub/sub name configured; device configuration is polled only");

    return Task.CompletedTask;
  }

  private async Task PollLoopAsync(CancellationToken ct)
  {
    while (!ct.IsCancellationRequested)
    {
      try
      {
        var devices = await ListAsync(ct);
        _current = devices;
        Changed?.Invoke(devices);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        // A registry that is down is retried on the next poll; the last known set stays.
        _logger.LogWarning(ex, "Reading this integration's devices failed");
      }

      try
      {
        await _wake.WaitAsync(_options.DevicePollInterval, ct);
      }
      catch (OperationCanceledException)
      {
        return;
      }
    }
  }

  private async Task SubscribeLoopAsync(CancellationToken ct)
  {
    while (!ct.IsCancellationRequested)
    {
      var client = _services.GetService<DaprPublishSubscribeClient>();
      if (client is null)
      {
        _logger.LogWarning("No pub/sub client is registered; retrying the subscription");
        try { await Task.Delay(SubscriptionRetry, ct); }
        catch (OperationCanceledException) { return; }
        continue;
      }

      try
      {
        var options = new DaprSubscriptionOptions(
          new MessageHandlingPolicy(TimeSpan.FromSeconds(10), TopicResponseAction.Retry));
        await using var receiver = await client.SubscribeAsync(
          _options.PubSubName, Topic, options, HandleAsync, ct);

        var completion = receiver is IDaprSubscription subscription
          ? subscription.Completion
          : Task.Delay(Timeout.Infinite, ct);

        // The sidecar may drop the stream without an error; renewing on a lifetime keeps the
        // adapter from staying deaf without saying so.
        await Task.WhenAny(completion, Task.Delay(SubscriptionLifetime, ct));
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex, "Subscribing to {Topic} failed", Topic);
      }

      try { await Task.Delay(SubscriptionRetry, ct); }
      catch (OperationCanceledException) { return; }
    }
  }

  private Task<TopicResponseAction> HandleAsync(TopicMessage message, CancellationToken ct)
  {
    ConfigurationChanged? evt;
    try
    {
      evt = JsonSerializer.Deserialize<ConfigurationChanged>(message.Data.Span, JsonOptions);
    }
    catch (JsonException ex)
    {
      _logger.LogWarning(ex, "Dropping a malformed {Topic} message", Topic);
      return Task.FromResult(TopicResponseAction.Drop);
    }

    if (evt is null)
      return Task.FromResult(TopicResponseAction.Drop);

    // The integration id is the filter: another kind or another integration is not this
    // adapter's business, and an empty one is a "everything" signal.
    if (!Addresses(evt.Integration, _options.IntegrationId))
      return Task.FromResult(TopicResponseAction.Success);

    try
    {
      _wake.Release();
    }
    catch (SemaphoreFullException)
    {
      // A poll is already pending.
    }

    return Task.FromResult(TopicResponseAction.Success);
  }

  /// <summary>Whether a signal addresses this integration: empty is everything.</summary>
  public static bool Addresses(string? integration, string ownIntegration) =>
    string.IsNullOrEmpty(integration)
    || string.Equals(integration, ownIntegration, StringComparison.Ordinal);

  public Task StopAsync(CancellationToken cancellationToken)
  {
    _cts.Cancel();
    return Task.CompletedTask;
  }

  public void Dispose()
  {
    _cts.Dispose();
    _wake.Dispose();
  }

  private sealed record ConfigurationChanged(
    string? Kind,
    string? Integration,
    IReadOnlyList<string>? DeviceIds,
    IReadOnlyList<string>? ContainerIds);
}
