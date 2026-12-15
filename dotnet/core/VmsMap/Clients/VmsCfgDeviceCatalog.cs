using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapr.Client;
using Vms.Cfg;

namespace VmsMap.Clients
{
  /// <summary>
  /// The registry as the map reads it. One app id is a deployment fact the map never stores: the
  /// catalog answers what exists, which kind it is and where a command goes.
  /// </summary>
  /// <remarks>
  /// Summaries are cached for a short interval so the snapshot gate does not make a cross-service
  /// call per message. The cache is a hint, not the truth: the resync re-lists the registry on
  /// every declarative change and walks it periodically, and a summary that is a minute stale can
  /// only make the gate accept a snapshot of a device that is being removed anyway. Descriptors
  /// change only on registration, so they get a longer TTL.
  /// </remarks>
  internal sealed class VmsCfgDeviceCatalog : IDeviceCatalog
  {
    private const int PageSize = 500;
    private static readonly TimeSpan SummaryTtl = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DescriptorTtl = TimeSpan.FromMinutes(5);

    private readonly CfgService.CfgServiceClient _cfg;
    private readonly DaprClient _dapr;
    private readonly string _stateStoreName;
    private readonly ConcurrentDictionary<string, (DeviceSummaryInfo Summary, DateTime At)> _summaries =
      new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _descriptorGate = new(1, 1);
    private IReadOnlyList<DeviceKindDescriptor>? _descriptors;
    private DateTime _descriptorsAt = DateTime.MinValue;

    public VmsCfgDeviceCatalog(
      CfgService.CfgServiceClient cfg, DaprClient dapr, string stateStoreName)
    {
      _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
      _dapr = dapr ?? throw new ArgumentNullException(nameof(dapr));
      _stateStoreName = stateStoreName;
    }

    public async Task<DeviceInfo?> GetAsync(string deviceId, CancellationToken ct)
    {
      if (string.IsNullOrWhiteSpace(deviceId))
        return null;

      var response = await _cfg.GetDeviceAsync(
        new GetDeviceRequest { Id = deviceId }, cancellationToken: ct);
      if (!response.Found || response.Device?.Summary is null)
        return null;

      var summary = ToSummary(response.Device.Summary);
      _summaries[summary.Id] = (summary, DateTime.UtcNow);
      return new DeviceInfo(summary, response.Device.Camera, response.Device.Generic?.Fields);
    }

    public async Task<DeviceSummaryInfo?> GetSummaryAsync(
      string deviceId, CancellationToken ct)
    {
      if (string.IsNullOrWhiteSpace(deviceId))
        return null;

      if (_summaries.TryGetValue(deviceId, out var cached)
          && DateTime.UtcNow - cached.At < SummaryTtl)
        return cached.Summary;

      var device = await GetAsync(deviceId, ct);
      return device?.Summary;
    }

    public async Task<List<DeviceSummaryInfo>> ListAsync(
      string? kind, string? integration, string? containerId, CancellationToken ct)
    {
      var devices = new List<DeviceSummaryInfo>();
      var token = string.Empty;

      do
      {
        var page = await _cfg.ListDevicesAsync(new ListDevicesRequest
        {
          Kind = kind ?? string.Empty,
          Integration = integration ?? string.Empty,
          ContainerId = containerId ?? string.Empty,
          OrderBy = "id",
          PageSize = PageSize,
          PageToken = token,
        }, cancellationToken: ct);

        foreach (var summary in page.Devices)
        {
          var info = ToSummary(summary);
          _summaries[info.Id] = (info, DateTime.UtcNow);
          devices.Add(info);
        }

        token = page.NextPageToken;
      }
      while (!string.IsNullOrEmpty(token));

      return devices;
    }

    public async Task<IReadOnlyList<DeviceKindDescriptor>> ListKindsAsync(CancellationToken ct)
    {
      if (_descriptors is { } cached && DateTime.UtcNow - _descriptorsAt < DescriptorTtl)
        return cached;

      await _descriptorGate.WaitAsync(ct);
      try
      {
        if (_descriptors is { } again && DateTime.UtcNow - _descriptorsAt < DescriptorTtl)
          return again;

        var response = await _cfg.ListDeviceKindsAsync(
          new ListDeviceKindsRequest(), cancellationToken: ct);
        _descriptors = response.Kinds.ToList();
        _descriptorsAt = DateTime.UtcNow;
        return _descriptors;
      }
      finally
      {
        _descriptorGate.Release();
      }
    }

    public async Task<IntegrationRoute?> ResolveRouteAsync(
      string integrationId, string deviceId, CancellationToken ct)
    {
      try
      {
        return await _cfg.ResolveIntegrationRouteAsync(new IntegrationRouteRequest
        {
          IntegrationId = integrationId,
          DeviceId = deviceId,
        }, cancellationToken: ct);
      }
      catch (global::Grpc.Core.RpcException ex)
        when (ex.StatusCode == global::Grpc.Core.StatusCode.NotFound)
      {
        return null;
      }
    }

    public async Task<string?> VersionAsync(CancellationToken ct)
    {
      try
      {
        return await _dapr.GetStateAsync<string>(
          _stateStoreName, "device-config-version", cancellationToken: ct) ?? string.Empty;
      }
      catch (Exception)
      {
        // The version is a recovery signal, not the truth: a state store outage must not stop a
        // resync, and it must not read as a change that triggers a full pass on every tick.
        return null;
      }
    }

    public void Invalidate(string deviceId) => _summaries.TryRemove(deviceId, out _);

    public void InvalidateKinds() => _descriptors = null;

    public void InvalidateAll()
    {
      _summaries.Clear();
      _descriptors = null;
    }

    internal static DeviceSummaryInfo ToSummary(DeviceSummary summary) => new(
      summary.Id,
      summary.Kind,
      summary.Integration,
      summary.Name,
      summary.Enabled,
      Guid.TryParse(summary.Generation, out var generation) ? generation : null,
      summary.ConfigRevision,
      summary.ContainerId);
  }
}
