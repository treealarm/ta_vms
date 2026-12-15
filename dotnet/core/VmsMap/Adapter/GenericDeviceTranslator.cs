using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Adapter
{
  /// <summary>
  /// Applies a manifest-driven device's snapshot and events. Nothing here knows a kind: parts and
  /// their nesting come from the snapshot, states from the descriptor, and the only special-cases
  /// are the states every device shares — connected, the kind's connection-loss state, UNKNOWN and
  /// DISABLED.
  /// </summary>
  internal sealed class GenericDeviceTranslator(
    VmsMapDbContext db,
    DeviceNodeService nodes,
    ObjectStateWriter states,
    EventsWriter events,
    DeviceFaultService faults,
    DeviceFeatureStore features,
    DeviceStateDictionary dictionary,
    ILogger<GenericDeviceTranslator> logger)
  {
    public const string EventName = "device_state";

    /// <summary>
    /// Applies one observation of a device and answers whether it was applied. A snapshot the
    /// cursor rejects — older than what the tree already holds — changes nothing and answers
    /// false; a translator with semantics of its own on top of this one must not act on it.
    /// </summary>
    public async Task<bool> ApplySnapshotAsync(
      DeviceContext context, DeviceSnapshotMessage message, CancellationToken ct)
    {
      if (message.Parts is null)
      {
        logger.LogWarning(
          "Dropped a device-snapshot for {DeviceId} without a parts list", message.SourceId);
        return false;
      }

      var kind = context.Summary.Kind;
      var id = context.Summary.Id;
      var spec = new DeviceNodeSpec(kind, id, context.Summary.Name, context.Summary.ContainerId);
      var canonicalId = context.CanonicalObjectId;

      if (message.Device is not null)
        await SaveDeviceInfoAsync(kind, id, message.Device, ct);

      var partSpecs = message.Parts
        .Where(part => !string.IsNullOrWhiteSpace(part.Kind) && !string.IsNullOrWhiteSpace(part.Token))
        .Select(part => new DevicePartSpec(part.Kind!, part.Token!, part.Name, part.ParentToken))
        .ToList();

      // One snapshot is one observation of the whole device. A late one must not rename, add or
      // restore a part, or flip the connection state before anything is brought into the tree.
      if (Utils.ConvertObjectIdToGuid(canonicalId) is { } canonicalGuid)
      {
        var cursor = await db.DeviceNodes.AsNoTracking()
          .Where(node => node.object_id == canonicalGuid)
          .Select(node => new { node.last_epoch, node.last_seq, node.last_observed_at })
          .FirstOrDefaultAsync(ct);
        if (cursor is not null
            && !DeviceCursor.Accept(
              cursor.last_epoch, cursor.last_seq, cursor.last_observed_at,
              message.Epoch, seq: null, message.ObservedAt))
        {
          logger.LogDebug(
            "Dropped a stale device-snapshot for {Kind}/{DeviceId} observed at {ObservedAt}",
            kind, id, message.ObservedAt);
          return false;
        }
      }

      if (message.Reachable)
      {
        await dictionary.MaterializeAsync(context.Descriptor, ct);
        await nodes.EnsureDeviceAsync(spec, partSpecs, null, ct);
      }

      var ownsTransaction = db.Database.IsRelational()
        && db.Database.CurrentTransaction is null;
      await using var tx = ownsTransaction
        ? await db.Database.BeginTransactionAsync(ct)
        : null;

      // The check above ran before the tree was touched, which is what keeps a late snapshot from
      // adding a part. This lock is what makes that check and the writes below one step: a
      // concurrent snapshot or event of the same device waits here instead of advancing the cursor
      // between the two.
      await MapLocks.AcquireDeviceNodeAsync(db, kind, id, ct);

      var rows = await db.DeviceNodes
        .Where(node => node.source_kind == kind && node.source_id == id)
        .ToListAsync(ct);
      var canonicalRow = rows.FirstOrDefault(row =>
        string.Equals(row.part_kind, DeviceObjectId.DevicePart, StringComparison.Ordinal));

      // The cursor is authoritative here, under the lock. The row may already be tracked by
      // EnsureDeviceAsync from before the lock, so it is re-read rather than trusted.
      if (canonicalRow is not null)
      {
        await db.Entry(canonicalRow).ReloadAsync(ct);
        if (!DeviceCursor.Accept(
              canonicalRow.last_epoch, canonicalRow.last_seq, canonicalRow.last_observed_at,
              message.Epoch, seq: null, message.ObservedAt))
        {
          logger.LogDebug(
            "Dropped a device-snapshot for {Kind}/{DeviceId} observed at {ObservedAt} that a newer one overtook",
            kind, id, message.ObservedAt);
          return false;
        }
      }

      if (!message.Reachable)
      {
        // Unreachable is not absent: only the connection state and the visibility flag change.
        foreach (var row in rows)
          row.reachable = false;

        if (canonicalRow is not null)
        {
          var loss = DeviceStateDictionary.ConnectionLoss(context.Descriptor);
          await states.ChangeAsync(
            canonicalId, add: [loss], remove: [DeviceStateDictionary.Connected], ct);
          AdvanceCursor(canonicalRow, message);
        }

        await db.SaveChangesAsync(ct);
        if (tx is not null)
          await tx.CommitAsync(ct);
        return true;
      }

      if (canonicalRow is not null)
      {
        canonicalRow.reachable = true;
        canonicalRow.present = true;
        var loss = DeviceStateDictionary.ConnectionLoss(context.Descriptor);
        await states.ChangeAsync(
          canonicalId,
          add: [DeviceStateDictionary.Connected],
          remove: [loss, DeviceStateDictionary.Disabled],
          ct);
        AdvanceCursor(canonicalRow, message);
      }

      var listed = partSpecs.Select(part => (part.Kind, part.Token)).ToHashSet();
      var absent = new List<Guid>();

      foreach (var part in message.Parts)
      {
        if (part.Kind is null || part.Token is null)
          continue;

        var row = rows.FirstOrDefault(candidate =>
          string.Equals(candidate.part_kind, part.Kind, StringComparison.Ordinal)
          && string.Equals(candidate.part_token, part.Token, StringComparison.Ordinal));
        if (row is null)
          continue;

        row.reachable = true;

        if (!DeviceCursor.Accept(
              row.last_epoch, row.last_seq, row.last_observed_at,
              message.Epoch, seq: null, message.ObservedAt))
        {
          continue;
        }

        if (!part.Present)
        {
          row.present = false;
          absent.Add(row.object_id);
          AdvanceCursor(row, message);
          continue;
        }

        row.present = true;
        var objectId = Utils.ConvertGuidToObjectId(row.object_id);
        var code = ResolveState(context, part.State, part.Kind, part.Token);
        await ApplyStateAsync(context, row, objectId, code,
          EventIds.ForSnapshot(kind, id, part.Kind, part.Token, message.Epoch!, message.ObservedAt), ct);

        AdvanceCursor(row, message);
      }

      foreach (var row in rows)
      {
        row.reachable = true;

        if (string.Equals(row.part_kind, DeviceObjectId.DevicePart, StringComparison.Ordinal))
        {
          row.present = true;
          continue;
        }

        if (listed.Contains((row.part_kind, row.part_token)))
          continue;

        if (!DeviceCursor.Accept(
              row.last_epoch, row.last_seq, row.last_observed_at,
              message.Epoch, seq: null, message.ObservedAt))
        {
          continue;
        }

        row.present = false;
        absent.Add(row.object_id);
        AdvanceCursor(row, message);
      }

      await faults.ApplyAsync(
        rows.Where(row => !string.Equals(
          row.part_kind, DeviceObjectId.DevicePart, StringComparison.Ordinal)).ToList(),
        ct);

      // Features describe the whole device; a snapshot carries the reported set or none at all.
      if (message.Features is not null && canonicalRow is not null)
        await features.ReplaceAsync(canonicalId, message.Features, ct);

      await db.SaveChangesAsync(ct);
      if (tx is not null)
        await tx.CommitAsync(ct);
      return true;
    }

    /// <summary>
    /// Applies one device event and answers whether it was applied. An out-of-order event changes
    /// nothing and answers false.
    /// </summary>
    public async Task<bool> ApplyEventAsync(
      DeviceContext context, DeviceEventMessage message, CancellationToken ct)
    {
      if (string.IsNullOrWhiteSpace(message.PartKind) || string.IsNullOrWhiteSpace(message.Token))
        return false;

      var kind = context.Summary.Kind;
      var id = context.Summary.Id;
      var spec = new DeviceNodeSpec(kind, id, context.Summary.Name, context.Summary.ContainerId);

      var objectId = await nodes.EnsureDeviceAsync(
        spec, [new DevicePartSpec(message.PartKind!, message.Token!)], null, ct);
      if (objectId is null)
        return false;

      var partId = DeviceObjectId.For(kind, id, message.PartKind!, message.Token!);
      var partGuid = Utils.ConvertObjectIdToGuid(partId);
      if (partGuid is null)
        return false;

      var ownsTransaction = db.Database.IsRelational()
        && db.Database.CurrentTransaction is null;
      await using var tx = ownsTransaction
        ? await db.Database.BeginTransactionAsync(ct)
        : null;

      // The same key a snapshot takes: the event's cursor and the row it writes must not be
      // overtaken by a snapshot of the same device, and the two must not take their locks in
      // opposite orders.
      await MapLocks.AcquireDeviceNodeAsync(db, kind, id, ct);

      var row = await LockNodeAsync(partGuid.Value, ct);
      if (row is null)
      {
        logger.LogWarning(
          "device-event for {Kind}/{DeviceId} has no device_node row — dropped", kind, id);
        return false;
      }

      if (!DeviceCursor.Accept(
            row.last_epoch, row.last_seq, row.last_observed_at,
            message.Epoch, message.Seq, message.ObservedAt))
      {
        logger.LogWarning(
          "Dropped out-of-order device-event for {Kind}/{DeviceId} part {Token}: seq {Seq}",
          kind, id, message.Token, message.Seq);
        if (tx is not null)
          await tx.CommitAsync(ct);
        return false;
      }

      row.reachable = true;
      row.present = true;

      if (!string.IsNullOrWhiteSpace(message.State))
      {
        var code = ResolveState(context, message.State, message.PartKind!, message.Token!);
        await ApplyStateAsync(context, row, Utils.ConvertGuidToObjectId(row.object_id), code,
          EventIds.ForDeviceEvent(
            kind, id, message.PartKind!, message.Token!, message.Epoch!, message.Seq), ct);
      }

      DeviceCursor.Advance(
        lastEpoch: row.last_epoch,
        setEpoch: value => row.last_epoch = value,
        setSeq: value => row.last_seq = value,
        setObservedAt: value => row.last_observed_at = value,
        message.Epoch!,
        message.Seq,
        message.ObservedAt);

      await db.SaveChangesAsync(ct);
      if (tx is not null)
        await tx.CommitAsync(ct);
      return true;
    }

    private async Task ApplyStateAsync(
      DeviceContext context,
      DBDeviceNode row,
      string objectId,
      string code,
      string eventId,
      CancellationToken ct)
    {
      if (!await states.SetStatesAsync(objectId, [code], ct))
        return;

      await events.WriteAsync([
        new EventDTO
        {
          id = eventId,
          object_id = objectId,
          event_name = EventName,
          event_priority = 0,
          timestamp = DateTime.UtcNow,
          param0 = code,
          extra_props =
          [
            new ObjExtraPropertyDTO
              { prop_name = "source_kind", str_val = context.Summary.Kind },
            new ObjExtraPropertyDTO
              { prop_name = "source_id", str_val = context.Summary.Id },
            new ObjExtraPropertyDTO
              { prop_name = "part_kind", str_val = row.part_kind },
            new ObjExtraPropertyDTO
              { prop_name = "token", str_val = row.part_token },
            new ObjExtraPropertyDTO
              { prop_name = "state", str_val = code },
          ],
        }
      ], ct);
    }

    private string ResolveState(
      DeviceContext context, string? reported, string partKind, string token)
    {
      var code = DeviceStateDictionary.Resolve(context.Descriptor, reported);
      if (!string.IsNullOrWhiteSpace(reported)
          && !string.Equals(code, reported, StringComparison.Ordinal))
      {
        logger.LogWarning(
          "Device {Kind}/{DeviceId} part {PartKind}/{Token} reported undeclared state '{State}'; showing UNKNOWN",
          context.Summary.Kind, context.Summary.Id, partKind, token, reported);
      }

      return code;
    }

    private async Task<DBDeviceNode?> LockNodeAsync(Guid objectId, CancellationToken ct)
    {
      if (!db.Database.IsRelational())
        return await db.DeviceNodes.FirstOrDefaultAsync(n => n.object_id == objectId, ct);

      return await db.DeviceNodes
        .FromSqlInterpolated($"SELECT * FROM device_node WHERE object_id = {objectId} FOR UPDATE")
        .FirstOrDefaultAsync(ct);
    }

    private async Task SaveDeviceInfoAsync(
      string kind, string id, DeviceInfoMessage device, CancellationToken ct)
    {
      var manufacturer = device.Manufacturer ?? string.Empty;
      var model = device.Model ?? string.Empty;
      var firmware = device.Firmware ?? string.Empty;

      var row = await db.DeviceInfos.FirstOrDefaultAsync(
        d => d.source_kind == kind && d.source_id == id, ct);

      if (row is null)
      {
        db.DeviceInfos.Add(new DBDeviceInfo
        {
          source_kind = kind,
          source_id = id,
          manufacturer = manufacturer,
          model = model,
          firmware = firmware,
        });
        return;
      }

      if (row.manufacturer == manufacturer && row.model == model && row.firmware == firmware)
        return;

      row.manufacturer = manufacturer;
      row.model = model;
      row.firmware = firmware;
    }

    private static void AdvanceCursor(DBDeviceNode row, DeviceSnapshotMessage message) =>
      DeviceCursor.Advance(
        lastEpoch: row.last_epoch,
        setEpoch: value => row.last_epoch = value,
        setSeq: value => row.last_seq = value,
        setObservedAt: value => row.last_observed_at = value,
        epoch: message.Epoch!,
        seq: null,
        observedAt: message.ObservedAt);
  }
}
