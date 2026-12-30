using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace VmsCfg.Demo;

/// Installs the demo's video wall at startup when `DEMO_CONFIG` names a world. The map world is
/// VmsMap's and is installed by it; this is the camera side of the same flag, so a standalone
/// install with the flag gets both without an administrator clicking anything.
public sealed class DemoInstallService(IServiceScopeFactory scopes, SiteBackupService backup, ILogger<DemoInstallService> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var key = Environment.GetEnvironmentVariable("DEMO_CONFIG");
        if (string.IsNullOrWhiteSpace(key))
            return;

        // A Node carries only the configuration applied from its Site; demo seeding is disabled.
        if (DeploymentProfile.FromEnvironment() is { NodeProfile: true })
        {
            log.LogWarning("DEMO_CONFIG names '{Key}', but demo seeding is disabled on a Node", key);
            return;
        }

        // The demo world's cameras hang off a local video node (DemoCameras requires OWN_SERVER_ID).
        // A new Site profile without one is a valid store, not a place that must fail its startup.
        if (DeploymentProfile.FromEnvironment() is { NewSiteProfile: true } &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OWN_SERVER_ID")))
        {
            log.LogWarning("DEMO_CONFIG names '{Key}', but this Site has no local video node (OWN_SERVER_ID); the demo is disabled", key);
            return;
        }

        if (!string.Equals(key, DemoMonitor.DemoKey, StringComparison.Ordinal))
        {
            // VmsMap owns the list of worlds; this service only knows the one it can show.
            log.LogError("DEMO_CONFIG names '{Key}', which is not a demo world VmsCfg knows", key);
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            // The demo writes ta_cfg like any other writer; it runs under the backup write gate.
            var installation = await backup.RunWriteAsync(
                () => scope.ServiceProvider.GetRequiredService<DemoInstaller>().InstallAsync(stoppingToken),
                stoppingToken);

            log.LogInformation(
                "Demo world installed: {Cameras} camera(s), wall '{Name}' with {Placed} placed " +
                "({Skipped} not provisioned yet), parts {Parts}, reaction installed: {Rule}, " +
                "slaves following: {Slaves}",
                installation.Cameras.Installed.Count, installation.Monitor.Name,
                installation.Monitor.Cameras.Count, installation.Monitor.Skipped.Count,
                string.Join(", ", installation.Devices.Configured),
                installation.Routing.Installed,
                string.Join(", ", installation.Bindings.Bound));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down; the next start installs the world.
        }
        catch (Exception ex)
        {
            log.LogError(ex, "The demo world could not be installed");
        }
    }
}
