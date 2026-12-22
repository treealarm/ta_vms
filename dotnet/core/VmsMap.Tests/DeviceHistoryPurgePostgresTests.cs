using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.Grpc;
using MapProto = Vms.Map;

namespace VmsMap.Tests;

// A device's history leaves ta_map in bounded batches: journal rows and props, then closed alarms,
// device_info and finally the accumulated subject. Only the target device is touched, the purge is
// idempotent, and it will not begin while the device still has a live node in the tree.
[Collection("postgis")]
public class DeviceHistoryPurgePostgresTests
{
  private const string Kind = "camera";
  private const string EventName = "device_state";
  private const string SensorSource = "sensor";
  private const string DedupKey = "part:1";
  private const string WarningSeverity = "warning";
  private const string SystemUser = "system";
  private const string Manufacturer = "acme";
  private const int BatchSize = 2;
  private const int MaxPurgeCalls = 20;

  [Fact]
  public async Task PurgeRemovesOnlyThisDevicesHistoryInBatchesAndIsIdempotent()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var deviceId = Guid.NewGuid().ToString();
    var otherId = Guid.NewGuid().ToString();
    var canonical = Guid.Parse(DeviceObjectId.For(
      Kind, deviceId, DeviceObjectId.DevicePart, string.Empty));
    var part = Guid.NewGuid();
    var otherNode = Guid.Parse(DeviceObjectId.For(
      Kind, otherId, DeviceObjectId.DevicePart, string.Empty));

    var gate = new DeviceHistoryGate(db);
    await gate.RecordSubjectAsync(Kind, deviceId, [canonical, part], default);
    await gate.RecordSubjectAsync(Kind, otherId, [otherNode], default);

    var deviceEventIds = new[]
    {
      AddEvent(db, canonical),
      AddEvent(db, part),
      AddEvent(db, canonical),
    };
    var otherEventId = AddEvent(db, otherNode, withProp: true);
    db.Alarms.AddRange(
      Alarm(canonical, AlarmStatus.Closed),
      Alarm(part, AlarmStatus.Closed),
      Alarm(otherNode, AlarmStatus.Closed));
    db.DeviceInfos.AddRange(
      new DBDeviceInfo { source_kind = Kind, source_id = deviceId, manufacturer = Manufacturer },
      new DBDeviceInfo { source_kind = Kind, source_id = otherId, manufacturer = Manufacturer });
    await db.SaveChangesAsync();

    var grpc = MapPostgres.Grpc(db);
    var first = await grpc.PurgeDeviceHistoryBatch(
      new MapProto.PurgeDeviceHistoryBatchRequest
      {
        SourceKind = Kind,
        SourceId = deviceId,
        BatchSize = BatchSize,
      }, new TestContext());

    Assert.True(first.Remaining);
    Assert.Equal(1, await db.Events.AsNoTracking()
      .CountAsync(e => e.object_id == canonical || e.object_id == part));
    var remainingEventId = await db.Events.AsNoTracking()
      .Where(e => e.object_id == canonical || e.object_id == part)
      .Select(e => e.id)
      .SingleAsync();
    Assert.Equal(1, await db.Set<EventProp>().AsNoTracking()
      .CountAsync(p => deviceEventIds.Contains(p.owner_id)));
    Assert.True(await db.Set<EventProp>().AsNoTracking()
      .AnyAsync(p => p.owner_id == remainingEventId && p.str_val == "open"));

    var calls = 1;
    var current = first;
    while (current.Remaining && calls < MaxPurgeCalls)
    {
      current = await grpc.PurgeDeviceHistoryBatch(
        new MapProto.PurgeDeviceHistoryBatchRequest
        {
          SourceKind = Kind,
          SourceId = deviceId,
          BatchSize = BatchSize,
        }, new TestContext());
      calls += 1;
    }

    Assert.False(current.Remaining);
    Assert.Equal(0, await db.Events.AsNoTracking()
      .CountAsync(e => e.object_id == canonical || e.object_id == part));
    Assert.Equal(0, await db.Set<EventProp>().AsNoTracking()
      .CountAsync(p => deviceEventIds.Contains(p.owner_id)));
    Assert.Equal(0, await db.Alarms.AsNoTracking()
      .CountAsync(a => a.object_id == canonical || a.object_id == part));
    Assert.Equal(0, await db.DeviceInfos.AsNoTracking()
      .CountAsync(i => i.source_kind == Kind && i.source_id == deviceId));

    Assert.Empty(await gate.SubjectObjectIdsAsync(Kind, deviceId, default));

    // Another device's history is untouched throughout.
    Assert.Equal(1, await db.Events.AsNoTracking().CountAsync(e => e.object_id == otherNode));
    Assert.True(await db.Set<EventProp>().AsNoTracking()
      .AnyAsync(p => p.owner_id == otherEventId && p.str_val == "open"));
    Assert.Equal(1, await db.Alarms.AsNoTracking().CountAsync(a => a.object_id == otherNode));
    Assert.True(await db.DeviceInfos.AsNoTracking()
      .AnyAsync(i => i.source_kind == Kind && i.source_id == otherId));
    Assert.Contains(otherNode, await gate.SubjectObjectIdsAsync(Kind, otherId, default));

    var repeat = await grpc.PurgeDeviceHistoryBatch(
      new MapProto.PurgeDeviceHistoryBatchRequest
      {
        SourceKind = Kind,
        SourceId = deviceId,
        BatchSize = BatchSize,
      }, new TestContext());
    Assert.False(repeat.Remaining);

    // The subject is gone, but the purge left a tombstone: a late writer for any of these object
    // ids is still rejected until a live node with the id exists again.
    await using (var tx = await db.Database.BeginTransactionAsync())
    {
      Assert.False(await gate.AllowAsync(canonical));
      Assert.False(await gate.AllowAsync(part));
      await tx.CommitAsync();
    }
  }

  [Fact]
  public async Task PurgeWaitsUntilTheDeviceNodeIsRemoved()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var map = new MapDb(db);
    var node = new BaseMarkerDTO { name = "camera" };
    await map.UpdateHierarchyAsync([node]);
    var nodeId = Guid.Parse(node.id!);
    var deviceId = Guid.NewGuid().ToString();

    db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = nodeId,
      source_kind = Kind,
      source_id = deviceId,
      part_kind = DeviceObjectId.DevicePart,
      part_token = string.Empty,
    });
    await db.SaveChangesAsync();
    var gate = new DeviceHistoryGate(db);
    await gate.RecordSubjectAsync(Kind, deviceId, [nodeId], default);
    AddEvent(db, nodeId);
    await db.SaveChangesAsync();

    var grpc = MapPostgres.Grpc(db);
    var request = new MapProto.PurgeDeviceHistoryBatchRequest
    {
      SourceKind = Kind,
      SourceId = deviceId,
      BatchSize = BatchSize,
    };
    var blocked = await grpc.PurgeDeviceHistoryBatch(request, new TestContext());
    Assert.True(blocked.Remaining);
    Assert.Equal(1, await db.Events.AsNoTracking().CountAsync(e => e.object_id == nodeId));

    db.DeviceNodes.RemoveRange(await db.DeviceNodes.ToListAsync());
    await db.SaveChangesAsync();

    var calls = 0;
    var current = blocked;
    while (current.Remaining && calls < MaxPurgeCalls)
    {
      current = await grpc.PurgeDeviceHistoryBatch(request, new TestContext());
      calls += 1;
    }
    Assert.False(current.Remaining);
    Assert.Equal(0, await db.Events.AsNoTracking().CountAsync(e => e.object_id == nodeId));
  }

  private static Guid AddEvent(VmsMapDbContext db, Guid objectId, bool withProp = true)
  {
    var eventId = Guid.NewGuid();
    var evt = new DBEvent
    {
      id = eventId,
      object_id = objectId,
      event_name = EventName,
      timestamp = DateTime.UtcNow,
    };
    if (withProp)
    {
      evt.extra_props.Add(new EventProp
      {
        id = Guid.NewGuid(),
        owner_id = eventId,
        prop_name = "state",
        str_val = "open",
      });
    }
    db.Events.Add(evt);
    return eventId;
  }

  private static DBAlarm Alarm(Guid nodeId, string status)
  {
    var closed = status == AlarmStatus.Closed;
    return new DBAlarm
    {
      id = Guid.NewGuid(),
      object_id = nodeId,
      source = SensorSource,
      dedup_key = DedupKey + ":" + Guid.NewGuid().ToString("N"),
      condition_active = !closed,
      status = status,
      severity = WarningSeverity,
      raised_at = DateTime.UtcNow,
      cleared_at = closed ? DateTime.UtcNow : null,
      closed_at = closed ? DateTime.UtcNow : null,
      closed_by = closed ? SystemUser : null,
    };
  }

  private sealed class TestContext : ServerCallContext
  {
    protected override string MethodCore => "test";
    protected override string HostCore => "localhost";
    protected override string PeerCore => "peer";
    protected override DateTime DeadlineCore => DateTime.MaxValue;
    protected override Metadata RequestHeadersCore => [];
    protected override CancellationToken CancellationTokenCore => CancellationToken.None;
    protected override Metadata ResponseTrailersCore => [];
    protected override Status StatusCore { get; set; }
    protected override WriteOptions? WriteOptionsCore { get; set; }
    protected override AuthContext AuthContextCore => new(null, new Dictionary<string, List<AuthProperty>>());

    protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
      throw new NotSupportedException();

    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
  }
}
