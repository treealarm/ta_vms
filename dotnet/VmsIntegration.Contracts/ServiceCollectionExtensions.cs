using Dapr.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
    return services;
  }
}
