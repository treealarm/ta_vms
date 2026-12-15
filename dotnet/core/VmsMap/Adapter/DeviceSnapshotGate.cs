using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Vms.Cfg;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Adapter
{
  /// <summary>What a translator needs about the device a message belongs to.</summary>
  internal sealed record DeviceContext(
    DeviceSummaryInfo Summary,
    DeviceKindDescriptor Descriptor,
    string CanonicalObjectId);

  /// <summary>
  /// Decides whether a snapshot or an event may touch the tree at all. The gate is the one place
  /// that keeps a device the catalog does not know, a disabled device, a stale snapshot and a
  /// recreated device ("a new generation") apart from ordinary traffic.
  /// </summary>
  /// <remarks>
  /// A snapshot never creates a device: the canonical node is created by the configuration path
  /// from the same catalog, and a message that arrives before it exists is dropped. A message
  /// without a generation or a revision (the camera path before D2 sends none, and BACnet) is not
  /// checked against them — the fields are additions to the wire, not a precondition for every
  /// publisher. A message from a generation the registry has already replaced is stale and dropped;
  /// a message from the registry's current generation that the node has not seen yet is a new
  /// incarnation: it clears the node's cursor, its states and its alarms, and keeps the journal —
  /// the previous incarnation's events are history, not the current device's state.
  /// </remarks>
  internal sealed class DeviceSnapshotGate(
    VmsMapDbContext db,
    IDeviceCatalog catalog,
    ObjectStateWriter states,
    ILogger<DeviceSnapshotGate> logger)
  {
    public Task<DeviceContext?> AcceptSnapshotAsync(
      DeviceSnapshotMessage message, CancellationToken ct) =>
      AcceptAsync(
        message.SourceKind, message.SourceId, message.Generation, message.ConfigRevision, ct);

    public Task<DeviceContext?> AcceptEventAsync(
      DeviceEventMessage message, CancellationToken ct) =>
      AcceptAsync(
        message.SourceKind, message.SourceId, message.Generation, message.ConfigRevision, ct);

    private async Task<DeviceContext?> AcceptAsync(
      string? sourceKind,
      string? sourceId,
      string? generation,
      ulong configRevision,
      CancellationToken ct)
    {
      var kind = string.IsNullOrWhiteSpace(sourceKind)
        ? DeviceObjectId.CameraSource
        : sourceKind;

      if (!Guid.TryParse(sourceId, out _))
      {
        logger.LogWarning("Dropped a device message for '{SourceId}': not a device id", sourceId);
        return null;
      }

      var summary = await catalog.GetSummaryAsync(sourceId!, ct);
      if (summary is null)
      {
        logger.LogDebug("Dropped a device message for '{DeviceId}': not in the catalog", sourceId);
        return null;
      }

      if (!summary.Enabled)
      {
        logger.LogDebug("Dropped a device message for disabled device '{DeviceId}'", sourceId);
        return null;
      }

      if (!string.Equals(summary.Kind, kind, StringComparison.Ordinal))
      {
        logger.LogWarning(
          "Dropped a device message for '{DeviceId}': source kind '{Kind}' is not its kind '{Known}'",
          sourceId, kind, summary.Kind);
        return null;
      }

      // The descriptor is the pair's: the same kind may be served by more than one integration,
      // and the one that sent the message is the one whose behaviour applies.
      var descriptors = await catalog.ListKindsAsync(ct);
      if (!DeviceKindIndex.Build(descriptors).TryGet(kind, summary.Integration, out var descriptor))
      {
        logger.LogDebug(
          "Dropped a device message for kind '{Kind}' of integration '{Integration}': not registered",
          kind, summary.Integration);
        return null;
      }

      // A manifest-driven device on the platform publishes the identity of its configuration.
      // Without it there is no way to tell a late message from the previous incarnation from the
      // current one, and the camera's older wire shape does not become a licence for new kinds.
      if (string.Equals(descriptor.ConfigStorage, "generic", StringComparison.Ordinal)
          && (configRevision == 0
              || string.IsNullOrWhiteSpace(generation)
              || !Guid.TryParse(generation, out _)))
      {
        logger.LogWarning(
          "Dropped a device message for '{DeviceId}': a generic kind must carry a generation and a config revision",
          sourceId);
        return null;
      }

      if (configRevision != 0 && configRevision < summary.ConfigRevision)
      {
        logger.LogDebug(
          "Dropped a stale device message for '{DeviceId}': revision {Revision} < {Known}",
          sourceId, configRevision, summary.ConfigRevision);
        return null;
      }

      var canonicalId = DeviceObjectId.For(kind, sourceId!, DeviceObjectId.DevicePart, string.Empty);
      var canonicalGuid = Utils.ConvertObjectIdToGuid(canonicalId);
      if (canonicalGuid is null)
        return null;

      var canonicalRow = await db.DeviceNodes.FirstOrDefaultAsync(
        node => node.object_id == canonicalGuid.Value, ct);
      if (canonicalRow is null)
      {
        // The configuration path owns creation. A message that arrives first is retried by the
        // publisher's next snapshot, and the periodical resync would create the node anyway.
        logger.LogDebug(
          "Dropped a device message for '{DeviceId}': the canonical node does not exist yet", sourceId);
        return null;
      }

      if (!string.IsNullOrWhiteSpace(generation) && Guid.TryParse(generation, out var incoming))
      {
        // A late message from the previous incarnation must not touch the new one: the registry's
        // summary is the current generation, the row is only what the map last applied.
        if (summary.Generation is not null && summary.Generation != incoming)
        {
          logger.LogDebug(
            "Dropped a stale device message for '{DeviceId}': generation {Generation} is not {Known}",
            sourceId, incoming, summary.Generation);
          return null;
        }

        if (canonicalRow.generation != incoming)
        {
          if (canonicalRow.generation is not null)
          {
            logger.LogInformation(
              "Device '{DeviceId}' is a new generation; clearing its cursor, states and alarms",
              sourceId);
            await ClearGenerationAsync(kind, sourceId!, incoming, ct);
          }
          else
          {
            canonicalRow.generation = incoming;
            await db.SaveChangesAsync(ct);
          }
        }
      }

      return new DeviceContext(summary, descriptor, canonicalId);
    }

    private async Task ClearGenerationAsync(
      string sourceKind, string sourceId, Guid generation, CancellationToken ct)
    {
      var rows = await db.DeviceNodes
        .Where(node => node.source_kind == sourceKind && node.source_id == sourceId)
        .ToListAsync(ct);

      var objectIds = rows.Select(row => Utils.ConvertGuidToObjectId(row.object_id)).ToList();

      // The state is cleared through the ordinary writer: it is what recomputes the parents' alarm
      // counters, and a row deleted behind its back would leave them wrong.
      foreach (var objectId in objectIds)
        await states.SetStatesAsync(objectId, [], ct);

      if (db.Database.IsRelational())
      {
        await db.Alarms
          .Where(alarm => rows.Select(row => row.object_id).Contains(alarm.object_id)
                          && alarm.status != AlarmStatus.Closed)
          .ExecuteDeleteAsync(ct);
      }
      else
      {
        db.Alarms.RemoveRange(db.Alarms.Where(alarm =>
          rows.Select(row => row.object_id).Contains(alarm.object_id)
          && alarm.status != AlarmStatus.Closed));
      }

      foreach (var row in rows)
      {
        row.generation = generation;
        row.last_epoch = null;
        row.last_seq = 0;
        row.last_observed_at = null;
      }

      await db.SaveChangesAsync(ct);
    }
  }
}
