namespace VmsCfg.Tests;

internal sealed class NoPurgeNotifier : IDevicePurgeNotifier
{
  public Task NotifyAsync(string kind, string id, CancellationToken ct) => Task.CompletedTask;
}
