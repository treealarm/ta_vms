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
  /// Reconciles a camera from a <c>device-snapshot</c>: the manifest of its parts and their state,
  /// which is also how a transition the map lost while it was down is found again.
  /// </summary>
  /// <remarks>
  /// The snapshot passes the same ordering guard as an event. It has no sequence number, so within
  /// one epoch it is accepted as the newest thing that process said; across epochs only its own
  /// <c>observed_at</c> decides. A snapshot that disagrees with the stored state is exactly a lost
  /// event: the state is written and the journal gets one, with a deterministic id derived from the
  /// snapshot so a redelivery is a no-op.
  /// <para>
  /// A part that disappears from the manifest is marked <c>present=false</c> and loses its live
  /// contact state — it must not read as open or closed when the device no longer reports it. Its
  /// node and history stay, and its condition alarm stays too: a part vanishing from a manifest is
  /// a fault an operator resolves, not the condition going away. The fault itself is a separate
  /// <c>source='fault'</c> alarm, raised in this transaction from the same manifest; a returning
  /// part clears its condition but the alarm waits for an operator's reset. A camera that did not
  /// answer at all only has <c>reachable</c> changed — nothing is marked absent by an unanswered
  /// call.
  /// </para>
  /// </remarks>
  internal sealed class DeviceEventReconciler
  {
    private readonly VmsMapDbContext _db;
    private readonly DeviceNodeService _nodes;
    private readonly ObjectStateWriter _stateWriter;
    private readonly EventsWriter _eventsWriter;
    private readonly DeviceEventTranslator _translator;
    private readonly SensorAlarmService _sensorAlarms;
    private readonly DeviceFaultService _faults;
    private readonly FireStateTranslator _fireStates;
    private readonly FireAlarmService _fireAlarms;
    private readonly ILogger<DeviceEventReconciler> _logger;

    public DeviceEventReconciler(
      VmsMapDbContext db,
      DeviceNodeService nodes,
      ObjectStateWriter stateWriter,
      EventsWriter eventsWriter,
      DeviceEventTranslator translator,
      SensorAlarmService sensorAlarms,
      DeviceFaultService faults,
      FireStateTranslator fireStates,
      FireAlarmService fireAlarms,
      ILogger<DeviceEventReconciler> logger)
    {
      _db = db;
      _nodes = nodes;
      _stateWriter = stateWriter;
      _eventsWriter = eventsWriter;
      _translator = translator;
      _sensorAlarms = sensorAlarms;
      _faults = faults;
      _fireStates = fireStates;
      _fireAlarms = fireAlarms;
      _logger = logger;
    }

    public async Task ApplyAsync(DeviceSnapshotMessage message, CancellationToken ct)
    {
      if (string.IsNullOrWhiteSpace(message.SourceId))
        return;

      // A message without a parts list is malformed; treating it as "no parts" would mark every one
      // of them absent.
      if (message.Parts is null)
      {
        _logger.LogWarning(
          "Dropped a device-snapshot for {SourceId} without a parts list", message.SourceId);
        return;
      }

      var sourceKind = message.SourceKind ?? DeviceObjectId.CameraSource;
      if (string.Equals(sourceKind, DeviceObjectId.CameraSource, StringComparison.Ordinal))
      {
        await ApplyCameraAsync(message, ct);
        return;
      }

      if (string.Equals(sourceKind, DeviceObjectId.BacnetSource, StringComparison.Ordinal))
        await ApplyPanelAsync(message, ct);
    }

    private async Task ApplyCameraAsync(DeviceSnapshotMessage message, CancellationToken ct)
    {
      var cameraId = message.SourceId!;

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
      // camera (two calls to VmsCfg, not per part), and no database lock is held across the network.
      // It is idempotent, so a sweep that dies here is completed by the next one.
      if (message.Reachable)
        await _nodes.EnsurePartsAsync(cameraId, partRefs, ct);

      var ownsTransaction = _db.Database.IsRelational()
        && _db.Database.CurrentTransaction is null;
      await using var tx = ownsTransaction
        ? await _db.Database.BeginTransactionAsync(ct)
        : null;

      var rows = await _db.DeviceNodes
        .Where(n => n.source_kind == DeviceObjectId.CameraSource && n.source_id == cameraId)
        .ToListAsync(ct);

      if (!message.Reachable)
      {
        // Unreachable is not absent: only the visibility flag changes, and no alarm is closed.
        foreach (var row in rows)
          row.reachable = false;

        await _db.SaveChangesAsync(ct);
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
          // A successful answer that no longer lists the part. Its node and history stay, but it
          // is no longer live, and its alarm is left alone: a part vanishing from a manifest is a
          // fault for an operator to resolve, not the condition clearing.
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

        var change = _translator.Translate(synthetic);
        if (change is not null)
        {
          // Every listed part is reconciled, changed or not: the state on record may already be
          // this one while the alarm is missing (or stale), and the rule is idempotent.
          toReconcile.Add((row.object_id, part.Kind!, part.Token!, DevicePayload.Text(part.Contact)));

          if (await _stateWriter.SetStatesAsync(objectId, [change.State], ct))
          {
            await _eventsWriter.WriteAsync([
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

        // Listed parts already had their own flag set from the manifest above.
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
      await _faults.ApplyAsync(
        rows.Where(r => !string.Equals(
          r.part_kind, DeviceObjectId.DevicePart, StringComparison.Ordinal)).ToList(),
        ct);

      await _db.SaveChangesAsync(ct);
      if (tx is not null)
        await tx.CommitAsync(ct);

      foreach (var objectId in absent)
        await ClearContactStateAsync(objectId, ct);

      foreach (var part in toReconcile)
        await _sensorAlarms.ReconcileAsync(
          part.ObjectId, cameraId, part.Kind, part.Token, part.Contact, part.Contact, ct);
    }

    /// <summary>
    /// Reconciles a BACnet panel: its zones are the manifest parts, their state is the panel's
    /// <c>Present_Value</c>, and the panel's own connection is a state of its root node. Losing the
    /// connection is not the condition clearing: zone states and alarms stay, only the panel goes
    /// offline. A zone that vanished from a successful manifest is a fault, not a deleted node.
    /// </summary>
    private async Task ApplyPanelAsync(DeviceSnapshotMessage message, CancellationToken ct)
    {
      var panelId = message.SourceId!;
      if (!Guid.TryParse(message.Epoch, out _))
      {
        _logger.LogWarning(
          "Dropped a BACnet snapshot for panel {PanelId} without a valid epoch", panelId);
        return;
      }

      var parts = message.Parts!
        .Where(p => !string.IsNullOrWhiteSpace(p.Kind) && !string.IsNullOrWhiteSpace(p.Token))
        .Where(p => DevicePayload.IsZone(p.Kind))
        .GroupBy(p => (Kind: p.Kind!, Token: p.Token!))
        .Select(group => group.Last())
        .ToList();
      var listed = parts.Select(p => (p.Kind!, p.Token!)).ToHashSet();
      var partRefs = parts
        .Select(p => (Kind: p.Kind!, Token: p.Token!, Name: p.Name))
        .ToList();

      // The panel's own cursor orders the whole snapshot: an older one must not rename anything,
      // add a zone to the manifest, or flip the connection state. The check runs before
      // EnsureDeviceAsync for exactly that reason; the per-zone cursors below stay as a second
      // guard.
      var lastPanel = await _db.DeviceNodes.AsNoTracking()
        .Where(n => n.source_kind == DeviceObjectId.BacnetSource
                    && n.source_id == panelId
                    && n.part_kind == DeviceObjectId.DevicePart)
        .Select(n => new { n.last_epoch, n.last_seq, n.last_observed_at })
        .FirstOrDefaultAsync(ct);
      if (lastPanel is not null
          && !DeviceCursor.Accept(
            lastPanel.last_epoch, lastPanel.last_seq, lastPanel.last_observed_at,
            message.Epoch, seq: null, message.ObservedAt))
      {
        _logger.LogDebug(
          "Dropped a stale BACnet snapshot for panel {PanelId} observed at {ObservedAt}",
          panelId, message.ObservedAt);
        return;
      }

      if (message.Reachable)
      {
        await _nodes.EnsureDeviceAsync(
          DeviceObjectId.BacnetSource, panelId, message.Name, partRefs, ct);
      }

      var ownsTransaction = _db.Database.IsRelational()
        && _db.Database.CurrentTransaction is null;
      await using var tx = ownsTransaction
        ? await _db.Database.BeginTransactionAsync(ct)
        : null;

      var rows = await _db.DeviceNodes
        .Where(n => n.source_kind == DeviceObjectId.BacnetSource && n.source_id == panelId)
        .ToListAsync(ct);
      var panelRow = rows.FirstOrDefault(r =>
        string.Equals(r.part_kind, DeviceObjectId.DevicePart, StringComparison.Ordinal));
      var zoneRows = rows
        .Where(r => DevicePayload.IsZone(r.part_kind))
        .ToList();

      if (!message.Reachable)
      {
        // Unreachable is not absent: only the connection state changes. The zones keep their last
        // fire state and their alarms; no fault is raised and no alarm is closed.
        foreach (var row in rows)
          row.reachable = false;

        if (panelRow is not null)
        {
          var changed = await _stateWriter.ChangeAsync(
            Utils.ConvertGuidToObjectId(panelRow.object_id),
            add: [FireStateTranslator.PanelOffline],
            remove: [CameraStateWriter.Connected],
            ct);
          if (changed)
            await WriteConnectionEventAsync(panelRow, "offline", message, ct);

          // The outage is a statement about the panel, so it orders future snapshots like any
          // other: a late online sweep must not undo it.
          AdvanceCursor(panelRow, message);
        }

        await _db.SaveChangesAsync(ct);
        if (tx is not null)
          await tx.CommitAsync(ct);
        return;
      }

      if (panelRow is not null)
      {
        panelRow.reachable = true;
        panelRow.present = true;
        var changed = await _stateWriter.ChangeAsync(
          Utils.ConvertGuidToObjectId(panelRow.object_id),
          add: [CameraStateWriter.Connected],
          remove: [FireStateTranslator.PanelOffline],
          ct);
        if (changed)
          await WriteConnectionEventAsync(panelRow, "online", message, ct);

        AdvanceCursor(panelRow, message);
      }

      var absent = new List<Guid>();
      var toReconcile = new List<(Guid ObjectId, string? State)>();

      foreach (var part in parts)
      {
        var row = zoneRows.FirstOrDefault(r =>
          string.Equals(r.part_kind, part.Kind, StringComparison.Ordinal)
          && string.Equals(r.part_token, part.Token, StringComparison.Ordinal));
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
        var change = _fireStates.Translate(part.State);
        if (change is not null)
        {
          // Every listed zone is reconciled, changed or not: the alarm may be missing while the
          // state already matches, and the rule is idempotent.
          toReconcile.Add((row.object_id, change.State));

          if (await _stateWriter.SetStatesAsync(objectId, [change.State], ct))
            await WriteFireEventAsync(row, part, change, message, ct);
        }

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

      // The zone fault is the manifest fault: a zone the panel no longer lists, still open in the
      // tree and reset by an operator. The panel's own FIRE_FAULT is a different source.
      await _faults.ApplyAsync(zoneRows, ct);

      await _db.SaveChangesAsync(ct);
      if (tx is not null)
        await tx.CommitAsync(ct);

      foreach (var objectId in absent)
        await ClearFireStateAsync(objectId, ct);

      await _fireAlarms.ApplyAsync(toReconcile, ct);
    }

    private Task WriteFireEventAsync(
      DBDeviceNode row,
      DeviceSnapshotPartMessage part,
      DeviceStateChange change,
      DeviceSnapshotMessage message,
      CancellationToken ct) =>
      _eventsWriter.WriteAsync([
        new EventDTO
        {
          id = EventIds.ForSnapshot(
            DeviceObjectId.BacnetSource, message.SourceId!, part.Kind!, part.Token!,
            message.Epoch!, message.ObservedAt),
          object_id = Utils.ConvertGuidToObjectId(row.object_id),
          event_name = change.EventName,
          event_priority = 0,
          timestamp = DateTime.UtcNow,
          param0 = change.Param0,
          extra_props = [
            .. change.ExtraProps,
            new ObjExtraPropertyDTO
              { prop_name = "source_kind", str_val = DeviceObjectId.BacnetSource },
            new ObjExtraPropertyDTO
              { prop_name = "source_id", str_val = message.SourceId! },
            new ObjExtraPropertyDTO
              { prop_name = "part_kind", str_val = part.Kind! },
            new ObjExtraPropertyDTO
              { prop_name = "token", str_val = part.Token! },
          ],
        }
      ], ct);

    private Task WriteConnectionEventAsync(
      DBDeviceNode row, string state, DeviceSnapshotMessage message, CancellationToken ct) =>
      _eventsWriter.WriteAsync([
        new EventDTO
        {
          id = EventIds.ForSnapshot(
            DeviceObjectId.BacnetSource, message.SourceId!, "connection", state,
            message.Epoch!, message.ObservedAt),
          object_id = Utils.ConvertGuidToObjectId(row.object_id),
          event_name = "connection",
          event_priority = 0,
          timestamp = DateTime.UtcNow,
          param0 = state,
          extra_props = [
            new ObjExtraPropertyDTO
              { prop_name = "source_kind", str_val = DeviceObjectId.BacnetSource },
            new ObjExtraPropertyDTO
              { prop_name = "source_id", str_val = message.SourceId! },
          ],
        }
      ], ct);

    private Task ClearFireStateAsync(Guid objectId, CancellationToken ct) =>
      _stateWriter.ChangeAsync(
        Utils.ConvertGuidToObjectId(objectId),
        add: [],
        remove: [
          FireStateTranslator.FireAlarm,
          FireStateTranslator.FirePrealarm,
          FireStateTranslator.FireFault,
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
    /// Takes the live contact off a part the device no longer reports: it must not read as open or
    /// closed when nobody is saying so. The condition alarm and its ALARM state stay — the
    /// condition did not go away, it stopped being observable. The part's fault alarm is its own
    /// row.
    /// </summary>
    private Task ClearContactStateAsync(Guid objectId, CancellationToken ct) =>
      _stateWriter.ChangeAsync(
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

      var row = await _db.DeviceInfos.FirstOrDefaultAsync(
        d => d.source_kind == DeviceObjectId.CameraSource && d.source_id == cameraId, ct);

      if (row is null)
      {
        _db.DeviceInfos.Add(new DBDeviceInfo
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
