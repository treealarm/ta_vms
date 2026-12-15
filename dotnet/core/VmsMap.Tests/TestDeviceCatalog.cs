using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vms.Cfg;
using VmsMap.Clients;

namespace VmsMap.Tests;

/// <summary>A registry the map tests can hold: summaries by id and the descriptors they declare.</summary>
internal sealed class TestDeviceCatalog : IDeviceCatalog
{
  public Dictionary<string, DeviceSummaryInfo> Summaries { get; } = new(StringComparer.Ordinal);
  public List<DeviceKindDescriptor> Kinds { get; } = [];

  public Task<DeviceInfo?> GetAsync(string deviceId, CancellationToken ct) =>
    Task.FromResult(Summaries.TryGetValue(deviceId, out var summary)
      ? new DeviceInfo(summary, null, null)
      : null);

  public Task<DeviceSummaryInfo?> GetSummaryAsync(string deviceId, CancellationToken ct) =>
    Task.FromResult(Summaries.GetValueOrDefault(deviceId));

  public Task<List<DeviceSummaryInfo>> ListAsync(
    string? kind, string? integration, string? containerId, CancellationToken ct) =>
    Task.FromResult(Summaries.Values
      .Where(summary => string.IsNullOrEmpty(kind) || summary.Kind == kind)
      .Where(summary => string.IsNullOrEmpty(containerId) || summary.ContainerId == containerId)
      .ToList());

  public Task<IReadOnlyList<DeviceKindDescriptor>> ListKindsAsync(CancellationToken ct) =>
    Task.FromResult<IReadOnlyList<DeviceKindDescriptor>>(Kinds);

  public Task<IntegrationRoute?> ResolveRouteAsync(
    string integrationId, string deviceId, CancellationToken ct) =>
    Task.FromResult<IntegrationRoute?>(null);

  public Task<string?> VersionAsync(CancellationToken ct) =>
    Task.FromResult<string?>(string.Empty);

  public void Invalidate(string deviceId) { }

  public void InvalidateKinds() { }

  public void InvalidateAll() { }
}
