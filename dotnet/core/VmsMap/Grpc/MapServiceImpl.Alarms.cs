using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using VmsMap.Adapter;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.Domain.Arming;
using MapProto = Vms.Map;

namespace VmsMap.Grpc
{
  // The alarm half of MapService: two keyset pages of rows, and the three transitions an outside
  // caller may ask for. The rows themselves are the store's, and the state rule that says which
  // transition is legal lives there too; this layer decides visibility and who may act.
  public partial class MapServiceImpl
  {
    private const int DefaultAlarmPageSize = 100;
    private const int MaxAlarmPageSize = 500;
    private const int DefaultClosedWindowMinutes = 15;

    public override async Task<MapProto.AlarmList> GetAlarms(
      MapProto.GetAlarmsRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      var caller = ToCaller(request.Caller);
      var pageSize = request.PageSize <= 0
        ? DefaultAlarmPageSize
        : Math.Min(request.PageSize, MaxAlarmPageSize);
      var window = request.ClosedWindowMinutes <= 0
        ? DefaultClosedWindowMinutes
        : Math.Min(request.ClosedWindowMinutes, 24 * 60);
      var closedSince = DateTime.UtcNow.AddMinutes(-window);

      // No object id keeps the whole visible queue exactly as it was: it is what "All alarms"
      // reads, and the context filter must not change it.
      if (string.IsNullOrEmpty(request.ObjectId))
      {
        var open = await PageAsync(
          request.OpenAfter,
          (after, afterId) => _alarmStore.OpenPageAsync(after, afterId, pageSize + 1, ct),
          pageSize, caller, ct);

        var closed = await PageAsync(
          request.ClosedAfter,
          (after, afterId) => _alarmStore.ClosedPageAsync(closedSince, after, afterId, pageSize + 1, ct),
          pageSize, caller, ct);

        return new MapProto.AlarmList { Open = open, Closed = closed };
      }

      if (Utils.ConvertObjectIdToGuid(request.ObjectId) is not { } nodeId)
        throw new RpcException(new Status(StatusCode.InvalidArgument, "object_id must be a UUID"));

      async Task<MapProto.AlarmList> ReadContextAsync()
      {
        // The first query of GetVisibleNodesAsync is GetModeAsync, and on a relational provider
        // it fixes the repeatable-read snapshot's point: the area and the visible set then come
        // from one snapshot, so a node created after the scope was computed cannot slip through.
        var scope = await _rightsService.GetVisibleNodesAsync(caller, ct);

        var open = await PageAsync(
          request.OpenAfter,
          (after, afterId) => _alarmStore.OpenContextPageAsync(
            nodeId, request.IncludeDescendants, request.IncludeDevices, scope,
            after, afterId, pageSize + 1, ct),
          pageSize, caller, ct);

        var closed = await PageAsync(
          request.ClosedAfter,
          (after, afterId) => _alarmStore.ClosedContextPageAsync(
            nodeId, request.IncludeDescendants, request.IncludeDevices, scope,
            closedSince, after, afterId, pageSize + 1, ct),
          pageSize, caller, ct);

        return new MapProto.AlarmList { Open = open, Closed = closed };
      }

      if (!_db.Database.IsRelational())
        return await ReadContextAsync();

      await using var transaction = await _db.Database.BeginTransactionAsync(
        IsolationLevel.RepeatableRead, ct);
      await _db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
      var answer = await ReadContextAsync();
      await transaction.CommitAsync(ct);
      return answer;
    }

    public override async Task<MapProto.Alarm> GetAlarm(
      MapProto.GetAlarmRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      var caller = ToCaller(request.Caller);
      var alarm = await RequireVisibleAlarmAsync(request.Id, caller, ct);
      return await ToAlarmAsync(alarm, caller, ct);
    }

    public override async Task<MapProto.Alarm> AcknowledgeAlarm(
      MapProto.AcknowledgeAlarmRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      var caller = ToCaller(request.Caller);

      var alarm = await RequireVisibleAlarmAsync(request.Id, caller, ct);
      await RequireActionAsync(alarm, RightActions.Acknowledge, caller, ct);

      var outcome = await _alarmStore.AcknowledgeAsync(
        alarm.id, ActorOf(caller), NullIfEmpty(request.Comment), ct);

      return await ToAlarmAsync(await ResolveAsync(outcome, ct), caller, ct);
    }

    public override async Task<MapProto.Alarm> CloseAlarm(
      MapProto.CloseAlarmRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      var caller = ToCaller(request.Caller);

      if (request.Reason is not (AlarmCloseReason.FalseAlarm or AlarmCloseReason.Other
                                 or AlarmCloseReason.Reset))
        throw new RpcException(new Status(
          StatusCode.InvalidArgument, "reason must be 'false_alarm', 'other' or 'reset'"));

      var alarm = await RequireVisibleAlarmAsync(request.Id, caller, ct);

      // A fault is reset, not closed: the operator's reason is the reset, and the store refuses it
      // while the part is still absent. A condition alarm keeps its two close reasons.
      if (alarm.source == AlarmSource.Fault && request.Reason != AlarmCloseReason.Reset)
        throw new RpcException(new Status(
          StatusCode.InvalidArgument, "a fault is closed by 'reset'"));
      if (alarm.source != AlarmSource.Fault && request.Reason == AlarmCloseReason.Reset)
        throw new RpcException(new Status(
          StatusCode.InvalidArgument, "'reset' is only a fault's reason"));

      await RequireActionAsync(alarm, RightActions.Acknowledge, caller, ct);

      var outcome = await _alarmStore.CloseAsync(
        alarm.id, ActorOf(caller), request.Reason, NullIfEmpty(request.Comment), ct);

      return await ToAlarmAsync(await ResolveAsync(outcome, ct), caller, ct);
    }

    // The system's own raise. Other services raise through their adapters inside VmsMap; this is
    // the contract that lets the entity be driven from outside and replayed in a test. It carries
    // no right check for the same reason UpdateStates carries none: Dapr invocation is the
    // boundary, and the caller is the deployment's own code.
    public override async Task<MapProto.Alarm> RaiseAlarm(
      MapProto.RaiseAlarmRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;

      if (request.Source is not (AlarmSource.Sensor or AlarmSource.Retention or AlarmSource.Subscription))
        throw new RpcException(new Status(
          StatusCode.InvalidArgument, "source must be 'sensor', 'retention' or 'subscription'"));
      if (string.IsNullOrWhiteSpace(request.DedupKey))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "dedup_key must not be empty"));
      if (Utils.ConvertObjectIdToGuid(request.ObjectId) is not { } objectId)
        throw new RpcException(new Status(StatusCode.InvalidArgument, "object_id must be a UUID"));
      if (!await _db.Markers.AsNoTracking().AnyAsync(m => m.id == objectId, ct))
        throw new RpcException(new Status(StatusCode.NotFound, "no such node"));

      Guid? subscriptionId = null;
      if (!string.IsNullOrEmpty(request.SubscriptionId))
      {
        if (!Guid.TryParse(request.SubscriptionId, out var parsed))
          throw new RpcException(new Status(StatusCode.InvalidArgument, "subscription_id must be a UUID"));
        subscriptionId = parsed;
      }

      var outcome = await _alarmStore.RaiseAsync(new RaiseAlarmSpec(
        ObjectId: objectId,
        Source: request.Source,
        DedupKey: request.DedupKey,
        ExpectedEndTs: request.ExpectedEndTs?.ToDateTime(),
        Severity: NullIfEmpty(request.Severity),
        SubscriptionId: subscriptionId), ct);

      return await ToAlarmAsync(
        await ResolveAsync(outcome, ct), ToCaller(request.Caller), ct);
    }

    // ── The zone's alarms ────────────────────────────────────────────────────────────────────────

    public override async Task<MapProto.AcknowledgeSubtreeAlarmsResponse> AcknowledgeSubtreeAlarms(
      MapProto.AcknowledgeSubtreeAlarmsRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      var caller = ToCaller(request.Caller);

      if (Utils.ConvertObjectIdToGuid(request.ObjectId) is null)
        throw new RpcException(new Status(StatusCode.InvalidArgument, "object_id must be a UUID"));

      var nodeId = request.ObjectId;
      if (!await _rightsService.IsAllowedAsync(nodeId, RightActions.Acknowledge, caller, ct))
        throw new RpcException(new Status(
          StatusCode.PermissionDenied, "no 'acknowledge' right on the node"));

      // The same area the alarm list describes: parent-only descendants plus the device families
      // of the cameras whose reference replica stands inside it. A device's canonical node hangs
      // under its camera's server, so the tree alone would not reach it. An unknown id simply
      // resolves to the empty scope, which has no alarms.
      var scope = Utils.ConvertObjectIdToGuid(nodeId) is { } nodeGuid
        ? await _contextScope.ResolveAsync(
          nodeGuid, includeDescendants: true, includeDevices: true, ct)
        : [];

      // Open alarms are few — the condition leaving closes them — so the table is read once and
      // filtered against that reach here, rather than pushing a hundred thousand ids into an IN.
      var open = await _db.Alarms.AsNoTracking()
        .Where(a => a.status != AlarmStatus.Closed)
        .ToListAsync(ct);

      var actor = ActorOf(caller);
      var comment = NullIfEmpty(request.Comment);
      var response = new MapProto.AcknowledgeSubtreeAlarmsResponse();

      foreach (var alarm in open)
      {
        if (!scope.Contains(alarm.object_id))
          continue;

        // A fault is the operator's separate task: "accept the zone" is about condition alarms,
        // and a returned fault is reset, not acknowledged.
        if (alarm.source == AlarmSource.Fault)
          continue;

        // The store keeps the one gate that matters: a live condition on an armed node is refused.
        var outcome = await _alarmStore.AcknowledgeAsync(alarm.id, actor, comment, ct);
        switch (outcome.Move)
        {
          case AlarmMove.Applied:
            response.Acknowledged += 1;
            break;
          case AlarmMove.Unchanged:
            response.Rejected.Add(new MapProto.AlarmRejection
            {
              AlarmId = alarm.id.ToString(),
              Reason = "already_acknowledged",
            });
            break;
          case AlarmMove.NotFound:
            response.Rejected.Add(new MapProto.AlarmRejection
            {
              AlarmId = alarm.id.ToString(),
              Reason = "not_found",
            });
            break;
          default:
            // Refused: either the row closed under us, or its live condition sits on an armed node
            // and the request carried no comment. Asking the row is sturdier than reading the
            // store's message text.
            var fresh = await _alarmStore.FindAsync(alarm.id, ct);
            response.Rejected.Add(new MapProto.AlarmRejection
            {
              AlarmId = alarm.id.ToString(),
              Reason = fresh?.status == AlarmStatus.Closed ? "closed"
                : fresh?.source == AlarmSource.Fault ? "reset_required"
                : "comment_required",
            });
            break;
        }
      }

      return response;
    }

    // ── Internals ────────────────────────────────────────────────────────────────────────────────

    private delegate Task<List<DBAlarm>> PageReader(DateTime? after, Guid? afterId);

    private async Task<MapProto.AlarmPage> PageAsync(
      MapProto.AlarmCursor? cursor,
      PageReader read,
      int pageSize,
      CallerContext caller,
      CancellationToken ct)
    {
      // A cursor needs both halves: the pair is the key, and accepting one without the other
      // would start a page somewhere arbitrary.
      DateTime? after = cursor?.After is not null && !string.IsNullOrEmpty(cursor.AfterId)
        ? cursor.After.ToDateTime()
        : null;
      Guid? afterId = after is not null && Guid.TryParse(cursor!.AfterId, out var id) ? id : null;
      if (afterId is null)
        after = null;

      // One row more than the page tells whether there is another page without a second query.
      var rows = await read(after, afterId);
      var hasMore = rows.Count > pageSize;
      var page = hasMore ? rows.Take(pageSize).ToList() : rows;

      // Visibility is one batch for the page, and the acknowledgement right another: no row of a
      // list may cost its own walk up the tree.
      var ids = page.Select(a => Utils.ConvertGuidToObjectId(a.object_id)).ToList();
      var visible = await _rightsService.VisibleAsync(ids, caller, ct);
      var ackable = await _rightsService.AllowedAsync(ids, RightActions.Acknowledge, caller, ct);

      var visibleRows = page
        .Where(a => visible.Contains(Utils.ConvertGuidToObjectId(a.object_id)))
        .ToList();

      var meta = await MetadataAsync(visibleRows, ct);
      var zones = await ArmingZonesAsync(visibleRows, ct);

      var result = new MapProto.AlarmPage { HasMore = hasMore };
      foreach (var row in visibleRows)
      {
        result.Alarms.Add(await ToAlarmAsync(
          row, caller, ct, ackable.Contains(Utils.ConvertGuidToObjectId(row.object_id)), meta, zones));
      }

      if (hasMore && page.Count > 0)
      {
        var last = page[^1];
        var at = last.status == AlarmStatus.Closed ? last.closed_at : last.raised_at;
        if (at is not null)
        {
          result.Next = new MapProto.AlarmCursor
          {
            After = Timestamp.FromDateTime(DateTime.SpecifyKind(at.Value, DateTimeKind.Utc)),
            AfterId = last.id.ToString(),
          };
        }
      }

      return result;
    }

    /// <summary>
    /// The names, device family and absent marks of a page's nodes, in one query each. A camera id
    /// is filled only for a camera; a BACnet panel's source id travels as the device id.
    /// </summary>
    private async Task<Dictionary<Guid, (string Name, string? CameraId, bool DeviceAbsent,
      string SourceKind, string? DeviceId)>>
      MetadataAsync(IReadOnlyCollection<DBAlarm> alarms, CancellationToken ct)
    {
      if (alarms.Count == 0)
        return [];

      var ids = alarms.Select(a => a.object_id).Distinct().ToList();

      var names = await _db.Markers.AsNoTracking()
        .Where(m => ids.Contains(m.id))
        .Select(m => new { m.id, m.name })
        .ToDictionaryAsync(m => m.id, m => m.name, ct);

      // A camera that answered is present; only a part can be absent, and only while its device
      // does not list it.
      var devices = await _db.DeviceNodes.AsNoTracking()
        .Where(n => ids.Contains(n.object_id))
        .Select(n => new { n.object_id, n.source_kind, n.source_id, n.part_kind, n.present })
        .ToDictionaryAsync(n => n.object_id, ct);

      return ids.ToDictionary(
        id => id,
        id =>
        {
          devices.TryGetValue(id, out var device);
          var absent = device is not null
            && !string.Equals(device.part_kind, DeviceObjectId.DevicePart, StringComparison.Ordinal)
            && !device.present;
          var sourceKind = device?.source_kind ?? string.Empty;
          var deviceId = device?.source_id;
          var cameraId = string.Equals(
            sourceKind, DeviceObjectId.CameraSource, StringComparison.Ordinal)
            ? deviceId
            : null;
          return (
            names.GetValueOrDefault(id) ?? id.ToString(),
            cameraId,
            absent,
            sourceKind,
            deviceId);
        });
    }

    private async Task<MapProto.Alarm> ToAlarmAsync(
      DBAlarm alarm,
      CallerContext caller,
      CancellationToken ct,
      bool? mayAcknowledge = null,
      Dictionary<Guid, (string Name, string? CameraId, bool DeviceAbsent,
        string SourceKind, string? DeviceId)>? metadata = null,
      Dictionary<string, string>? armingZones = null)
    {
      var permitted = mayAcknowledge
        ?? await _rightsService.IsAllowedAsync(
          Utils.ConvertGuidToObjectId(alarm.object_id), RightActions.Acknowledge, caller, ct);

      // The row's own state decides availability; the arming no longer blocks it, it asks for a
      // comment. A fault has no arming gate and never asks for that comment.
      var armed = alarm.status == AlarmStatus.Active && alarm.condition_active
        && alarm.source != AlarmSource.Fault
        && await _alarmStore.IsArmedAsync(alarm.object_id, ct);

      var canAck = permitted && alarm.status != AlarmStatus.Closed;
      var ackBlockedReason =
        alarm.status == AlarmStatus.Closed ? "closed"
        : !permitted ? "no_right"
        : alarm.source == AlarmSource.Fault && alarm.status == AlarmStatus.Returned
          ? "reset_required"
        : string.Empty;

      string? name = null;
      string? cameraId = null;
      bool deviceAbsent = false;
      string sourceKind = string.Empty;
      string? deviceId = null;
      if (metadata is null)
      {
        var meta = await MetadataAsync([alarm], ct);
        (name, cameraId, deviceAbsent, sourceKind, deviceId) =
          meta.GetValueOrDefault(alarm.object_id);
        name ??= Utils.ConvertGuidToObjectId(alarm.object_id);
      }
      else
      {
        (name, cameraId, deviceAbsent, sourceKind, deviceId) =
          metadata.GetValueOrDefault(alarm.object_id);
        name ??= Utils.ConvertGuidToObjectId(alarm.object_id);
      }

      return new MapProto.Alarm
      {
        Id = alarm.id.ToString(),
        ObjectId = Utils.ConvertGuidToObjectId(alarm.object_id),
        DefinitionId = alarm.definition_id?.ToString() ?? string.Empty,
        SubscriptionId = alarm.subscription_id?.ToString() ?? string.Empty,
        Source = alarm.source,
        DedupKey = alarm.dedup_key,
        ConditionActive = alarm.condition_active,
        Status = alarm.status,
        Severity = alarm.severity,
        RaisedAt = ToTimestamp(alarm.raised_at),
        ClearedAt = ToTimestamp(alarm.cleared_at),
        ExpectedEndTs = ToTimestamp(alarm.expected_end_ts),
        AcknowledgedAt = ToTimestamp(alarm.acknowledged_at),
        AcknowledgedBy = alarm.acknowledged_by ?? string.Empty,
        AckComment = alarm.ack_comment ?? string.Empty,
        ClosedAt = ToTimestamp(alarm.closed_at),
        CloseReason = alarm.close_reason ?? string.Empty,
        CloseComment = alarm.close_comment ?? string.Empty,
        ClosedBy = alarm.closed_by ?? string.Empty,
        SourceEventId = alarm.source_event_id?.ToString() ?? string.Empty,
        CanAck = canAck,
        AckBlockedReason = ackBlockedReason,
        AckRequiresComment = canAck && alarm.condition_active && armed,
        DeviceAbsent = deviceAbsent,
        ObjectName = name ?? string.Empty,
        CameraId = cameraId ?? string.Empty,
        SourceKind = sourceKind ?? string.Empty,
        DeviceId = deviceId ?? string.Empty,
        // The zone the alarm is accepted by: the node whose armed property settles this device's
        // arming; empty while nothing above the device is armed.
        ArmingSourceObjectId = armingZones?.GetValueOrDefault(
          Utils.ConvertGuidToObjectId(alarm.object_id)) ?? string.Empty,
      };
    }

    /// <summary>The zone each alarm of a page belongs to: the node whose arming row settles the
    /// device's arming, resolved for the whole page at once. A camera and a sensor answer the same
    /// scheme; a retention alarm has no zone to belong to.</summary>
    private async Task<Dictionary<string, string>> ArmingZonesAsync(
      IReadOnlyCollection<DBAlarm> alarms, CancellationToken ct)
    {
      var result = new Dictionary<string, string>(StringComparer.Ordinal);
      var objectIds = alarms.Select(a => a.object_id).Distinct().ToList();
      if (objectIds.Count == 0)
        return result;

      // Cameras answer the same scheme as their sensors: an alarm on either belongs to the zone
      // that settled it.
      var parts = await _db.DeviceNodes.AsNoTracking()
        .Where(n => objectIds.Contains(n.object_id)
                    && (n.part_kind == DeviceObjectId.DigitalInputPart
                        || n.part_kind == DeviceObjectId.DevicePart))
        .Select(n => new { n.object_id, n.source_id, n.part_kind, n.part_token })
        .ToListAsync(ct);
      if (parts.Count == 0)
        return result;

      var resolved = await _armingResolver.ResolveManyAsync(
        parts.Select(p => new ArmingSubject(
          Utils.ConvertGuidToObjectId(p.object_id), p.source_id, p.part_kind, p.part_token)).ToList(),
        ct);

      foreach (var arming in resolved.Values)
      {
        // An inherited answer names the zone that settled it; a bypassed device names the armed
        // zone it is excluded from. Both belong to the zone the operator accepts alarms by —
        // `AcknowledgeSubtreeAlarms` already reaches a bypassed device through its reference
        // replica, so leaving it in the unguarded bucket would disagree with the bulk action.
        if ((arming.Source == EffectiveArmingResolver.Space || arming.Bypassed)
            && !string.IsNullOrEmpty(arming.SourceObjectId))
        {
          result[arming.ObjectId] = arming.SourceObjectId;
        }
      }

      return result;
    }

    private async Task<DBAlarm> RequireVisibleAlarmAsync(
      string id, CallerContext caller, CancellationToken ct)
    {
      var alarm = Guid.TryParse(id, out var guid) ? await _alarmStore.FindAsync(guid, ct) : null;
      if (alarm is null)
        throw new RpcException(new Status(StatusCode.NotFound, "no such alarm"));

      var objectId = Utils.ConvertGuidToObjectId(alarm.object_id);
      var visible = await _rightsService.VisibleAsync([objectId], caller, ct);
      if (!visible.Contains(objectId))
        throw new RpcException(new Status(StatusCode.NotFound, "no such alarm"));

      return alarm;
    }

    private async Task RequireActionAsync(
      DBAlarm alarm, string action, CallerContext caller, CancellationToken ct)
    {
      var allowed = await _rightsService.IsAllowedAsync(
        Utils.ConvertGuidToObjectId(alarm.object_id), action, caller, ct);
      if (!allowed)
        throw new RpcException(new Status(
          StatusCode.PermissionDenied, $"no '{action}' right on the alarm's node"));
    }

    private static async Task<DBAlarm> ResolveAsync(AlarmOutcome outcome, CancellationToken ct) =>
      outcome.Move switch
      {
        AlarmMove.NotFound => throw new RpcException(new Status(StatusCode.NotFound, "no such alarm")),
        AlarmMove.Refused => throw new RpcException(new Status(
          StatusCode.FailedPrecondition, outcome.Reason ?? "the transition is not allowed")),
        _ => outcome.Alarm ?? throw new RpcException(
          new Status(StatusCode.Internal, "the store returned no alarm")),
      };

    private static string ActorOf(CallerContext caller) =>
      string.IsNullOrWhiteSpace(caller.Username) ? "operator" : caller.Username!;

    private static string? NullIfEmpty(string? value) =>
      string.IsNullOrWhiteSpace(value) ? null : value;

    private static Timestamp? ToTimestamp(DateTime? value) =>
      value is null
        ? null
        : Timestamp.FromDateTime(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc));
  }
}
