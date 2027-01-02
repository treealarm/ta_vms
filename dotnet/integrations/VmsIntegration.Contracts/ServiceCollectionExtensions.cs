using VmsLog;
using Dapr.Client;
using Dapr.Messaging.PublishSubscribe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Vms.Cfg;

namespace VmsIntegration.Contracts;

public static class ServiceCollectionExtensions
{
  public static IServiceCollection AddVmsIntegration(
    this IServiceCollection services,
    Action<VmsIntegrationOptions> configure)
  {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(configure);

    AddVmsIntegrationRegistration(services, configure);

    // The read side and the publishing side of the device platform. A test replaces either before
    // this call; production resolves Dapr from the sidecar's ordinary environment.
    services.TryAddSingleton(_ => new DaprClientBuilder().Build());
    services.TryAddSingleton(sp => new DaprPublishSubscribeClientBuilder(
      sp.GetRequiredService<IConfiguration>()).Build());
    // A Node commits every device fact to its local ingress journal before the bus call (plan
    // 47e §3.1). The legacy contour keeps Dapr's client as the publisher, unchanged.
    if (string.Equals(
          Environment.GetEnvironmentVariable("TAVMS_ROLE"), "node", StringComparison.OrdinalIgnoreCase))
    {
      var singletonAppId = Environment.GetEnvironmentVariable("DAPR_SINGLETON_APP_ID");
      if (string.IsNullOrWhiteSpace(singletonAppId))
        throw new InvalidOperationException(
          "Required environment variable 'DAPR_SINGLETON_APP_ID' is not set: a Node's integration " +
          "records device facts in its local VmsSingleton reactions journal");
      services.TryAddSingleton<IEventPublisher>(sp => new NodeIngressEventPublisher(
        new DaprDeviceIngressJournal(new Vms.Reactions.ReactionsService.ReactionsServiceClient(
          DaprInvocation.CreateInvoker(singletonAppId!.Trim()))),
        new DaprEventPublisher(sp.GetRequiredService<DaprClient>()),
        sp.GetRequiredService<ILogger<NodeIngressEventPublisher>>()));
    }
    else
    {
      services.TryAddSingleton<IEventPublisher>(sp =>
        new DaprEventPublisher(sp.GetRequiredService<DaprClient>()));
    }
    services.AddSingleton(sp => new DeviceStatePublisher(
      sp.GetRequiredService<IEventPublisher>(),
      sp.GetRequiredService<VmsIntegrationOptions>(),
      sp.GetRequiredService<ILogger<DeviceStatePublisher>>()));
    services.AddSingleton<IDeviceStatePublisher>(sp =>
      sp.GetRequiredService<DeviceStatePublisher>());
    services.AddSingleton<IntegrationDeviceSource>();
    services.AddHostedService(sp => sp.GetRequiredService<IntegrationDeviceSource>());

    return services;
  }

  /// <summary>
  /// Registers the instance with the registry and keeps its heartbeat: options, the config
  /// service client over Dapr invocation, the manifest loader and the registration hosted service.
  /// No pub/sub client, no device publisher and no device polling are added.
  /// </summary>
  public static IServiceCollection AddVmsIntegrationRegistration(
    this IServiceCollection services,
    Action<VmsIntegrationOptions> configure)
  {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(configure);

    var options = new VmsIntegrationOptions();
    configure(options);
    options.Validate();

    services.AddSingleton(options);

    // TryAdd: a test (or a host that routes the call another way) registers its own client before
    // this call and keeps it. Production gets the Dapr invocation invoker for the registry's app
    // id, so nothing here knows a URL. The invoker owns its Dapr client; no DaprClient is exposed
    // to DI for invocation alone.
    services.TryAddSingleton(_ => new CfgService.CfgServiceClient(
      DaprInvocation.CreateInvoker(options.CfgAppId)));

    services.AddSingleton<IntegrationManifestLoader>();
    services.AddHostedService<IntegrationRegistrationService>();

    return services;
  }
}
