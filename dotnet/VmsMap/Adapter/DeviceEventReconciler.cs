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
  /// Dispatches a device message to the translator of its kind. A camera keeps its camera
  /// translator; a manifest-driven kind goes to the generic one; BACnet keeps its own branch
  /// unchanged until D3 moves it onto the platform as well.
  /// </summary>
  internal sealed class DeviceEventReconciler
  {
    private readonly VmsMapDbContext _db;
    private readonly DeviceNodeService _nodes;
    private readonly ObjectStateWriter _stateWriter;
    private readonly EventsWriter _eventsWriter;
    private readonly CameraDeviceTranslator _cameraTranslator;
    private readonly GenericDeviceTranslator _genericTranslator;
    private readonly DeviceFaultService _faults;
    private readonly FireStateTranslator _fireStates;
    private readonly FireAlarmService _fireAlarms;
    private readonly ILogger<DeviceEventReconciler> _logger;

    public DeviceEventReconciler(
      VmsMapDbContext db,
      DeviceNodeService nodes,
      ObjectStateWriter stateWriter,
      EventsWriter eventsWriter,
      CameraDeviceTranslator cameraTranslator,
      GenericDeviceTranslator genericTranslator,
      DeviceFaultService faults,
      FireStateTranslator fireStates,
      FireAlarmService fireAlarms,
      ILogger<DeviceEventReconciler> logger)
    {
      _db = db;
      _nodes = nodes;
      _stateWriter = stateWriter;
      _eventsWriter = eventsWriter;
      _cameraTranslator = cameraTranslator;
      _genericTranslator = genericTranslator;
      _faults = faults;
      _fireStates = fireStates;
      _fireAlarms = fireAlarms;
      _logger = logger;
    }

    /// <summary>
    /// A snapshot applied without the gate. Only tests and the BACnet branch use this; production
    /// snapshots go through <see cref="DeviceSnapshotGate"/> and
    /// <see cref="ApplySnapshotAsync(DeviceContext, DeviceSnapshotMessage, CancellationToken)"/>.
    /// </summary>
    internal Task ApplySnapshotUncheckedAsync(
      DeviceSnapshotMessage message, CancellationToken ct)
    {
      if (string.IsNullOrWhiteSpace(message.SourceId))
        return Task.CompletedTask;

      var kind = string.IsNullOrWhiteSpace(message.SourceKind)
        ? DeviceObjectId.CameraSource
        : message.SourceKind;

      if (string.Equals(kind, DeviceObjectId.BacnetSource, StringComparison.Ordinal))
        return ApplyBacnetAsync(message, ct);

      var summary = new Clients.DeviceSummaryInfo(
        message.SourceId!, kind, string.Empty, message.Name ?? message.SourceId!,
        Enabled: true, Generation: null, ConfigRevision: 0, ContainerId: string.Empty);
      var descriptor = new Vms.Cfg.DeviceKindDescriptor { Kind = kind, Integration = string.Empty };
      var context = new DeviceContext(
        summary, descriptor,
        Domain.DeviceObjectId.For(kind, message.SourceId!, Domain.DeviceObjectId.DevicePart, string.Empty));
      return ApplySnapshotAsync(context, message, ct);
    }

    /// <summary>A snapshot whose gate has already accepted it, routed by kind.</summary>
    public Task ApplySnapshotAsync(
      DeviceContext context, DeviceSnapshotMessage message, CancellationToken ct) =>
      string.Equals(context.Summary.Kind, DeviceObjectId.CameraSource, StringComparison.Ordinal)
        ? _cameraTranslator.ApplySnapshotAsync(context, message, ct)
        : _genericTranslator.ApplySnapshotAsync(context, message, ct);

    /// <summary>An event whose gate has already accepted it, routed by kind.</summary>
    public Task ApplyEventAsync(
      DeviceContext context, DeviceEventMessage message, CancellationToken ct) =>
      string.Equals(context.Summary.Kind, DeviceObjectId.CameraSource, StringComparison.Ordinal)
        ? _cameraTranslator.ApplyEventAsync(context, message, ct)
        : _genericTranslator.ApplyEventAsync(context, message, ct);

    /// <summary>
    /// Reconciles a BACnet panel: its zones are the manifest parts, their state is the panel's
    /// <c>Present_Value</c>, and the panel's own connection is a state of its root node. Losing the
    /// connection is not the condition clearing: zone states and alarms stay, only the panel goes
    /// offline. A zone that vanished from a successful manifest is a fault, not a deleted node.
    /// </summary>
    public async Task ApplyBacnetAsync(DeviceSnapshotMessage message, CancellationToken ct)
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
          new DeviceNodeSpec(
            DeviceObjectId.BacnetSource, panelId, message.Name ?? panelId, string.Empty),
          partRefs
            .Select(part => new DevicePartSpec(part.Kind, part.Token, part.Name))
            .ToList(),
          generation: null,
          ct);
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

  }
}
