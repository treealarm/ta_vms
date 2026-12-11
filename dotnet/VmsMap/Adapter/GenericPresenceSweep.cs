using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Adapter
{
  /// <summary>
  /// The safety net behind a manifest-driven device's snapshots: a device that has not said
  /// anything for longer than the staleness window is shown with its kind's connection-loss state,
  /// and the next snapshot takes it away again. A disabled device is not polled and does not
  /// become "offline" — it shows DISABLED, which the resync wrote.
  /// </summary>
  /// <remarks>
  /// The query walks the partial index over canonical rows by last observation; only the stale
  /// ones are touched, in bounded batches. Camera presence is a source of its own and is skipped.
  /// </remarks>
  internal sealed class GenericPresenceSweep : BackgroundService
  {
    /// <summary>How old the last observation may be before a device reads as lost.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(90);

    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(10);
    private const int BatchSize = 1000;

    private readonly IServiceScopeFactory _scopes;
    private readonly IDeviceCatalog _catalog;
    private readonly IReadOnlyList<IDevicePresenceSource> _sources;
    private readonly ILogger<GenericPresenceSweep> _logger;

    public GenericPresenceSweep(
      IServiceScopeFactory scopes,
      IDeviceCatalog catalog,
      IEnumerable<IDevicePresenceSource> sources,
      ILogger<GenericPresenceSweep> logger)
    {
      _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
      _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
      _sources = sources?.ToList() ?? throw new ArgumentNullException(nameof(sources));
      _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
      try
      {
        await Task.Delay(StartupDelay, stoppingToken);

        using var timer = new PeriodicTimer(Tick);
        do
        {
          try
          {
            await RunPassAsync(stoppingToken);
          }
          catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
          {
            throw;
          }
          catch (Exception ex)
          {
            // A registry or a database that is briefly down must not stop the sweep for good.
            _logger.LogWarning(ex, "Generic device presence pass failed");
          }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
      }
      catch (OperationCanceledException)
      {
        // Shutting down.
      }
      catch (Exception ex)
      {
        _logger.LogError(ex, "Generic device presence sweep stopped");
      }
    }

    internal async Task RunPassAsync(CancellationToken ct)
    {
      var started = System.Diagnostics.Stopwatch.StartNew();
      var descriptors = (await _catalog.ListKindsAsync(ct))
        .Where(descriptor => !_sources.Any(source => source.Handles(descriptor.Kind)))
        .ToList();

      if (descriptors.Count == 0)
        return;

      var index = DeviceKindIndex.Build(descriptors);
      var kinds = descriptors
        .Select(descriptor => descriptor.Kind)
        .Distinct(StringComparer.Ordinal)
        .ToList();
      var cutoff = DateTime.UtcNow - StaleAfter;

      await using var scope = _scopes.CreateAsyncScope();
      var db = scope.ServiceProvider.GetRequiredService<VmsMapDbContext>();
      var writer = scope.ServiceProvider.GetRequiredService<ObjectStateWriter>();

      // A node that has never been observed is anchored to its creation: the sweep must not
      // overtake the adapter's own three failed sweeps and call a brand-new panel lost.
      var stale = await db.DeviceNodes.AsNoTracking()
        .Where(node => kinds.Contains(node.source_kind)
                       && node.part_kind == DeviceObjectId.DevicePart
                       && ((node.last_observed_at != null && node.last_observed_at < cutoff)
                           || (node.last_observed_at == null && node.created_at < cutoff)))
        .OrderBy(node => node.last_observed_at)
        .Take(BatchSize)
        .Select(node => new { node.object_id, node.source_kind, node.source_id })
        .ToListAsync(ct);

      if (stale.Count == 0)
        return;

      var ids = stale.Select(node => node.object_id).ToList();
      var states = await db.ObjectStates.AsNoTracking()
        .Where(state => ids.Contains(state.id))
        .Select(state => new
        {
          state.id,
          states = state.states.Select(value => value.state).ToList(),
        })
        .ToListAsync(ct);
      var byId = states.ToDictionary(state => state.id, state => state.states);
      var lookups = 0;

      foreach (var node in stale)
      {
        Vms.Cfg.DeviceKindDescriptor descriptor;
        if (!index.TryGetUnique(node.source_kind, out descriptor))
        {
          // The node names only the kind; when two integrations serve it, the device's summary is
          // what says whose descriptor applies. Bounded by the batch, and the count is logged.
          lookups++;
          var summary = await _catalog.GetSummaryAsync(node.source_id, ct);
          if (summary is null
              || !index.TryGet(node.source_kind, summary.Integration, out descriptor))
          {
            continue;
          }
        }

        var loss = DeviceStateDictionary.ConnectionLoss(descriptor);
        var current = byId.GetValueOrDefault(node.object_id) ?? [];
        if (current.Contains(DeviceStateDictionary.Disabled, StringComparer.Ordinal))
          continue; // disabled devices are not polled; DISABLED is the answer
        if (current.Contains(loss, StringComparer.Ordinal))
          continue;

        try
        {
          await writer.ChangeAsync(
            Utils.ConvertGuidToObjectId(node.object_id),
            add: [loss],
            remove: [DeviceStateDictionary.Connected],
            ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          _logger.LogWarning(ex,
            "Marking stale device node {ObjectId} as {State} failed", node.object_id, loss);
        }
      }

      _logger.LogInformation(
        "Generic device presence pass: {Stale} stale node(s), {Lookups} summary lookup(s), {Elapsed} ms",
        stale.Count, lookups, started.ElapsedMilliseconds);
    }
  }
}
