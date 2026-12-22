using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Adapter
{
  /// <summary>
  /// The camera on the generic device path. The translation is the one the camera branch always
  /// did — parts, contact states, journal events, the cursor, absent parts as faults and the
  /// sensor rule — moved behind the same dispatcher every kind goes through.
  /// </summary>
  internal sealed class CameraDeviceTranslator(
    VmsMapDbContext db,
    CameraNodeService nodes,
    ObjectStateWriter states,
    EventsWriter events,
    DeviceEventTranslator translator,
    DeviceEventWriter eventWriter,
    SensorAlarmService sensorAlarms,
    DeviceFaultService faults,
    DeviceFeatureStore features)
  {
    /// <summary>
    /// A camera answered the sweep. Unreachable is not absent: only the visibility flag changes,
    /// and no alarm is closed. A manifest part that disappears keeps its node, its history and its
    /// condition alarm; only its presence flag and its fault change.
    /// </summary>
    public async Task ApplySnapshotAsync(
      DeviceContext context, DeviceSnapshotMessage message, CancellationToken ct)
    {
      var cameraId = context.Summary.Id;

      var camera = await nodes.CameraAsync(cameraId, ct);
      if (camera is null)
        return;

      // The model is stored before the parts and the diagram: both read it from here rather than
      // from the message, so a late or repeated snapshot cannot match a template by a model the
      // device has already stopped being.
      if (message.Device is not null)
        await SaveDeviceInfoAsync(cameraId, message.Device, ct);

      var partRefs = message.Parts
        .Where(p => !string.IsNullOrWhiteSpace(p.Kind) && !string.IsNullOrWhiteSpace(p.Token))
        .Where(p => DevicePayload.IsDigitalInput(p.Kind) || DevicePayload.IsRelay(p.Kind))
        .Select(p => (Kind: p.Kind!, Token: p.Token!))
        .Distinct()
        .ToList();

      var listed = partRefs.ToHashSet();

      // The alarm work is collected here and done after the transaction commits: the rule needs
      // the effective arming, which is a call to two other services, and a network call must not
      // happen with the camera's rows locked.
      var absent = new List<Guid>();
      var toReconcile = new List<(Guid ObjectId, string Kind, string Token, string? Contact)>();

      // The manifest is brought in line before the state transaction opens: one pass for the whole
      // camera, and no database lock is held across the network. It is idempotent, so a sweep that
      // dies here is completed by the next one.
      if (message.Reachable)
        await nodes.EnsureCameraPartsAsync(camera, partRefs, ct);

      var ownsTransaction = db.Database.IsRelational()
        && db.Database.CurrentTransaction is null;
      await using var tx = ownsTransaction
        ? await db.Database.BeginTransactionAsync(ct)
        : null;

      // The same device lock the generic path and removal take, first in the map's order: a
      // snapshot racing the removal cannot update rows that the removal is deleting, and its
      // history writes pass the gate in the same transaction.
      await MapLocks.AcquireDeviceNodeAsync(db, DeviceObjectId.CameraSource, cameraId, ct);

      var rows = await db.DeviceNodes
        .Where(n => n.source_kind == DeviceObjectId.CameraSource && n.source_id == cameraId)
        .ToListAsync(ct);

      if (!message.Reachable)
      {
        foreach (var row in rows)
          row.reachable = false;

        await db.SaveChangesAsync(ct);
        if (tx is not null)
          await tx.CommitAsync(ct);
        return;
      }

      foreach (var part in message.Parts)
      {
        if (part.Kind is null || part.Token is null)
          continue;

        var row = rows.FirstOrDefault(r =>
          string.Equals(r.part_kind, part.Kind, StringComparison.Ordinal)
          && string.Equals(r.part_token, part.Token, StringComparison.Ordinal));
        if (row is null)
          continue;

        row.reachable = true;

        // The same ordering guard as a state change: a snapshot from a dead process must not
        // mark a part absent after a newer one restored it.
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

        var synthetic = new DeviceEventMessage(
          SourceKind: DeviceObjectId.CameraSource,
          SourceId: cameraId,
          PartKind: part.Kind,
          Token: part.Token,
          Contact: part.Contact,
          Active: part.Active,
          Previous: null,
          Initialized: false,
          ObservedAt: message.ObservedAt,
          Epoch: message.Epoch,
          Seq: 0,
          PolarityKnown: DevicePayload.IsRelay(part.Kind)
                         || DevicePayload.Text(part.Contact) is not null);

        var change = translator.Translate(synthetic);
        if (change is not null)
        {
          // Every listed part is reconciled, changed or not: the state on record may already be
          // this one while the alarm is missing (or stale), and the rule is idempotent.
          toReconcile.Add((row.object_id, part.Kind!, part.Token!, DevicePayload.Text(part.Contact)));

          if (await states.SetStatesAsync(objectId, [change.State], ct))
          {
            await events.WriteAsync([
              new EventDTO
              {
                id = EventIds.ForSnapshot(
                  DeviceObjectId.CameraSource,
                  cameraId,
                  part.Kind,
                  part.Token,
                  message.Epoch!,
                  message.ObservedAt),
                object_id = objectId,
                event_name = change.EventName,
                event_priority = 0,
                timestamp = DateTime.UtcNow,
                param0 = change.Param0,
                extra_props = [.. change.ExtraProps],
              }
            ], ct);
          }
        }

        AdvanceCursor(row, message);
      }

      // Everything the camera no longer lists is absent, but its node and history stay. The
      // camera's own row is not a part of the manifest: it answered, so it is present — this also
      // heals rows the old sweep marked absent.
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

      // The fault alarm and the presence flag are one fact: both are written in this transaction,
      // so a committed snapshot never leaves a part marked absent without its fault (or the
      // reverse). The camera's own row is not a part of the manifest and carries no fault.
      await faults.ApplyAsync(
        rows.Where(r => !string.Equals(
          r.part_kind, DeviceObjectId.DevicePart, StringComparison.Ordinal)).ToList(),
        ct);

      if (message.Features is not null)
        await features.ReplaceAsync(context.CanonicalObjectId, message.Features, ct);

      await db.SaveChangesAsync(ct);
      if (tx is not null)
        await tx.CommitAsync(ct);

      foreach (var objectId in absent)
        await ClearContactStateAsync(objectId, ct);

      foreach (var part in toReconcile)
        await sensorAlarms.ReconcileAsync(
          part.ObjectId, cameraId, part.Kind, part.Token, part.Contact, part.Contact, ct);
    }

    /// <summary>One camera transition: ensure the part's node, then the shared event writer.</summary>
    public async Task ApplyEventAsync(
      DeviceContext context, DeviceEventMessage message, CancellationToken ct)
    {
      if (string.IsNullOrWhiteSpace(message.PartKind) || string.IsNullOrWhiteSpace(message.Token))
        return;

      var objectId = await nodes.EnsureAsync(
        context.Summary.Kind, context.Summary.Id, message.PartKind!, message.Token!, ct);
      if (objectId is null)
        return;

      await eventWriter.ApplyAsync(objectId, message, ct);
    }

    public Task RefreshPartNamesAsync(string cameraId, CancellationToken ct) =>
      nodes.RefreshPartNamesAsync(cameraId, ct);

    private Task ClearContactStateAsync(Guid objectId, CancellationToken ct) =>
      states.ChangeAsync(
        Utils.ConvertGuidToObjectId(objectId),
        add: [],
        remove:
        [
          DeviceEventTranslator.SensorOpen,
          DeviceEventTranslator.SensorClosed,
          DeviceEventTranslator.RelayActive,
          DeviceEventTranslator.RelayInactive,
        ],
        ct);

    private static void AdvanceCursor(DBDeviceNode row, DeviceSnapshotMessage message) =>
      DeviceCursor.Advance(
        lastEpoch: row.last_epoch,
        setEpoch: value => row.last_epoch = value,
        setSeq: value => row.last_seq = value,
        setObservedAt: value => row.last_observed_at = value,
        epoch: message.Epoch!,
        seq: null,
        observedAt: message.ObservedAt);

    /// <summary>
    /// Stores what the device said about itself. Called only for a snapshot that carries an
    /// answer: a sweep that could not ask leaves the row alone, and a row that would not change
    /// is not rewritten — the sweep runs for every camera every minute.
    /// </summary>
    private async Task SaveDeviceInfoAsync(
      string cameraId, DeviceInfoMessage device, CancellationToken ct)
    {
      var manufacturer = device.Manufacturer ?? string.Empty;
      var model = device.Model ?? string.Empty;
      var firmware = device.Firmware ?? string.Empty;

      var row = await db.DeviceInfos.FirstOrDefaultAsync(
        d => d.source_kind == DeviceObjectId.CameraSource && d.source_id == cameraId, ct);

      if (row is null)
      {
        db.DeviceInfos.Add(new DBDeviceInfo
        {
          source_kind = DeviceObjectId.CameraSource,
          source_id = cameraId,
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
  }
}
