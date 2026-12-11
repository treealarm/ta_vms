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

    var options = new VmsIntegrationOptions();
    configure(options);
    options.Validate();

    services.AddSingleton(options);

    // TryAdd: a test (or a host that routes the call another way) registers its own client before
    // this call and keeps it. Production gets the Dapr invocation invoker for the registry's app
    // id, so nothing here knows a URL.
    services.TryAddSingleton(_ => new CfgService.CfgServiceClient(
      DaprClient.CreateInvocationInvoker(options.CfgAppId)));

    services.AddSingleton<IntegrationManifestLoader>();
    services.AddHostedService<IntegrationRegistrationService>();

    // The read side and the publishing side of the device platform. A test replaces either before
    // this call; production resolves Dapr from the sidecar's ordinary environment.
    services.TryAddSingleton(_ => new DaprClientBuilder().Build());
    services.TryAddSingleton(sp => new DaprPublishSubscribeClientBuilder(
      sp.GetRequiredService<IConfiguration>()).Build());
    services.TryAddSingleton<IEventPublisher>(sp =>
      new DaprEventPublisher(sp.GetRequiredService<DaprClient>()));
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
}
