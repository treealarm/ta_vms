using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.Domain.Arming;

namespace VmsMap.Adapter
{
  /// <summary>
  /// The map's one configuration pass for every device kind. A signal from
  /// <c>device-config-changed</c> is the main path; the version key and a periodic full pass are
  /// the backstop for a message this replica never received — all replicas of VmsMap share one app
  /// id, so an event reaches exactly one of them.
  /// </summary>
  /// <remarks>
  /// Signals collapse: a named device is re-read on its own, a kind-wide signal walks the registry
  /// once. The full pass walks it in waves with bounded parallelism, creates or refreshes every
  /// canonical node and removes the devices the registry no longer lists. It never fetches a
  /// device's configuration: the generic path works from the summary and the descriptor, and the
  /// camera adapter fetches what geometry and presence need when they need it.
  /// </remarks>
  internal sealed class DeviceResyncService : BackgroundService
  {
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FullInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(10);
    private const int BatchSize = 500;
    private const int Parallelism = 4;

    private readonly IServiceScopeFactory _scopes;
    private readonly IDeviceCatalog _catalog;
    private readonly CameraDeviceRemovalHandler _cameraRemoval;
    private readonly ILogger<DeviceResyncService> _logger;

    // One pass at a time, and the signal that wakes it. A semaphore with a bounded wait is what
    // makes "wait five seconds or until something changed" one call.
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly ConcurrentQueue<(string Kind, string Id)> _pending = new();
    private int _fullRequested;
    // The last enabled flag this replica wrote a state for, so a full pass does not rewrite the
    // same state for every device every five minutes. The generation is part of the key: a new
    // incarnation has had its states cleared by the snapshot gate and needs the flag applied again
    // even when the flag itself did not change.
    private readonly ConcurrentDictionary<string, (Guid? Generation, bool Enabled)> _enabled =
      new(StringComparer.Ordinal);

    public DeviceResyncService(
      IServiceScopeFactory scopes,
      IDeviceCatalog catalog,
      CameraDeviceRemovalHandler cameraRemoval,
      ILogger<DeviceResyncService> logger)
    {
      _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
      _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
      _cameraRemoval = cameraRemoval ?? throw new ArgumentNullException(nameof(cameraRemoval));
      _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>One declarative change, addressed. An empty list means a full walk.</summary>
    public void Request(string? kind, IReadOnlyList<string> deviceIds, bool full)
    {
      if (full || deviceIds.Count == 0)
        Interlocked.Exchange(ref _fullRequested, 1);

      foreach (var id in deviceIds)
        _pending.Enqueue((kind ?? string.Empty, id));

      // Coalesced: one wake-up per pass is enough, and a full semaphore means one is pending.
      try
      {
        _signal.Release();
      }
      catch (SemaphoreFullException)
      {
      }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
      var nextFullAt = DateTime.MinValue;
      var version = string.Empty;

      while (!stoppingToken.IsCancellationRequested)
      {
        var period = Tick;
        try
        {
          var current = await _catalog.VersionAsync(stoppingToken);
          var versionChanged = current is not null
                               && !string.Equals(current, version, StringComparison.Ordinal);
          if (current is not null)
            version = current;

          var full = Interlocked.Exchange(ref _fullRequested, 0) == 1
                     || versionChanged
                     || DateTime.UtcNow >= nextFullAt;

          var pending = DrainPending();

          if (full)
          {
            await FullPassAsync(stoppingToken);
            nextFullAt = DateTime.UtcNow.Add(FullInterval);
          }
          else if (pending.Count > 0)
          {
            await AddressedPassAsync(pending, stoppingToken);
          }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
          return;
        }
        catch (Exception ex)
        {
          period = RetryInterval;
          Interlocked.Exchange(ref _fullRequested, 1);
          _logger.LogWarning(ex,
            "Map device resync failed, retrying in {Seconds}s", RetryInterval.TotalSeconds);
        }

        try
        {
          await _signal.WaitAsync(period, stoppingToken);
        }
        catch (OperationCanceledException)
        {
          return;
        }
      }
    }

    private List<(string Kind, string Id)> DrainPending()
    {
      var drained = new List<(string, string)>();
      while (_pending.TryDequeue(out var item))
        drained.Add(item);
      return drained;
    }

    private async Task FullPassAsync(CancellationToken ct)
    {
      var devices = await _catalog.ListAsync(null, null, null, ct);
      var descriptors = await _catalog.ListKindsAsync(ct);
      var byKind = descriptors.ToDictionary(d => d.Kind, StringComparer.Ordinal);

      // The catalog's kinds, plus the built-in camera when its descriptor was not returned. BACnet
      // is deliberately absent: its devices are not in the registry and are never removed here.
      var catalogKinds = byKind.Keys.ToHashSet(StringComparer.Ordinal);
      catalogKinds.Add(DeviceObjectId.CameraSource);
      catalogKinds.Remove(DeviceObjectId.BacnetSource);

      for (var offset = 0; offset < devices.Count; offset += BatchSize)
      {
        var batch = devices.GetRange(offset, Math.Min(BatchSize, devices.Count - offset));
        await Parallel.ForEachAsync(
          batch,
          new ParallelOptions
          {
            MaxDegreeOfParallelism = Parallelism,
            CancellationToken = ct,
          },
          async (summary, token) =>
          {
            await using var scope = _scopes.CreateAsyncScope();
            try
            {
              byKind.TryGetValue(summary.Kind, out var descriptor);
              await EnsureAsync(scope, summary, descriptor, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
              _logger.LogWarning(ex,
                "Map resync failed for device '{DeviceId}'; it stays in the tree as it was",
                summary.Id);
            }
          });
      }

      await LegacyCameraPassAsync(
        devices
          .Where(device => string.Equals(
            device.Kind, DeviceObjectId.CameraSource, StringComparison.Ordinal))
          .Select(device => device.Id)
          .ToList(),
        ct);

      // A device deleted while this replica was down has no event left to deliver.
      await using (var scope = _scopes.CreateAsyncScope())
      {
        var nodes = scope.ServiceProvider.GetRequiredService<DeviceNodeService>();
        await nodes.RemoveUnknownAsync(
          devices.Select(d => (d.Kind, d.Id)).ToHashSet(),
          catalogKinds,
          [_cameraRemoval],
          ct);
      }

      _logger.LogInformation(
        "Map device resync completed: {Count} device(s)", devices.Count);
    }

    private async Task AddressedPassAsync(
      IReadOnlyList<(string Kind, string Id)> pending, CancellationToken ct)
    {
      var descriptors = await _catalog.ListKindsAsync(ct);
      var byKind = descriptors.ToDictionary(d => d.Kind, StringComparer.Ordinal);

      foreach (var (kind, id) in pending)
      {
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(id))
          continue;

        await using var scope = _scopes.CreateAsyncScope();
        try
        {
          var summary = await _catalog.GetSummaryAsync(id, ct);
          if (summary is null)
          {
            IDeviceRemovalHandler handler = _cameraRemoval.Handles(kind)
              ? _cameraRemoval
              : GenericDeviceRemovalHandler.Instance;
            var nodes = scope.ServiceProvider.GetRequiredService<DeviceNodeService>();
            await nodes.RemoveDeviceAsync(kind, id, handler, ct);
            _enabled.TryRemove(id, out _);
            continue;
          }

          byKind.TryGetValue(summary.Kind, out var descriptor);
          await EnsureAsync(scope, summary, descriptor, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
          _logger.LogWarning(ex,
            "Map resync failed for device '{DeviceId}'; it stays in the tree as it was", id);
        }
      }
    }

    private async Task EnsureAsync(
      IServiceScope scope,
      DeviceSummaryInfo summary,
      Vms.Cfg.DeviceKindDescriptor? descriptor,
      CancellationToken ct)
    {
      var nodes = scope.ServiceProvider.GetRequiredService<DeviceNodeService>();
      await nodes.EnsureDeviceAsync(
        new DeviceNodeSpec(summary.Kind, summary.Id, summary.Name, summary.ContainerId),
        parts: null,
        generation: summary.Generation,
        ct);

      // The camera keeps its own disabled behaviour (presence clears its video state); the flag is
      // made visible on the generic kinds, which have no streams to stop.
      if (string.Equals(summary.Kind, DeviceObjectId.CameraSource, StringComparison.Ordinal))
        return;

      var applied = (summary.Generation, summary.Enabled);
      var changed = !_enabled.TryGetValue(summary.Id, out var previous)
                    || previous != applied;
      if (!changed)
        return;

      var writer = scope.ServiceProvider.GetRequiredService<ObjectStateWriter>();
      var dictionary = scope.ServiceProvider.GetRequiredService<DeviceStateDictionary>();
      if (descriptor is not null)
        await dictionary.MaterializeAsync(descriptor, ct);

      var canonical = DeviceObjectId.For(
        summary.Kind, summary.Id, DeviceObjectId.DevicePart, string.Empty);
      var loss = descriptor is null
        ? DeviceStateDictionary.Offline
        : DeviceStateDictionary.ConnectionLoss(descriptor);

      await writer.ChangeAsync(
        canonical,
        add: summary.Enabled ? [] : [DeviceStateDictionary.Disabled],
        remove: summary.Enabled
          ? [DeviceStateDictionary.Disabled]
          : [DeviceStateDictionary.Connected, loss],
        ct);

      _enabled[summary.Id] = applied;
    }

    /// <summary>
    /// The camera-only start-of-life work: the arming columns still in VmsCfg move into the map
    /// once, and a zone armed while this replica was down is written into its cameras' flags.
    /// </summary>
    private async Task LegacyCameraPassAsync(
      IReadOnlyList<string> cameraIds, CancellationToken ct)
    {
      await using (var scope = _scopes.CreateAsyncScope())
      {
        try
        {
          var importer = scope.ServiceProvider.GetRequiredService<LegacyArmingImporter>();
          await importer.EnsureImportedAsync(cameraIds, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          _logger.LogWarning(ex, "Importing the arming settings from VmsCfg failed");
        }
      }

      await using (var scope = _scopes.CreateAsyncScope())
      {
        try
        {
          var arming = scope.ServiceProvider.GetRequiredService<CameraArmingReconciler>();
          await arming.SweepAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          _logger.LogWarning(ex, "Deriving the arming of the cameras in armed zones failed");
        }
      }
    }

    public override void Dispose()
    {
      _signal.Dispose();
      base.Dispose();
    }
  }
}
