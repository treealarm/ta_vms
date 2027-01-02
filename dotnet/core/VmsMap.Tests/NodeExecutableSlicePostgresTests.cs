using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Xunit;
using VmsJournal;
using VmsMap.Adapter;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.Domain.Arming;

namespace VmsMap.Tests;

/// <summary>
/// Plan 47d §1 executable map slice publication: one revision maps to one immutable byte set,
/// a losing replica returns the saved descriptor, a conflicting byte set is refused, and a newer
/// revision prunes older bytes so a fetcher of a vanished version starts over with the new one.
/// Needs PostgreSQL; skipped unless VMS_MAP_TEST_DSN is set.
/// </summary>
public class NodeExecutableSlicePostgresTests
{
  private static readonly IReadOnlyList<MapSliceInputVersion> Inputs =
    [new MapSliceInputVersion("device:camera-1", "1")];

  [Fact]
  public async Task PublishIsCasPerRevisionConflictsAreRefusedAndNewerRevisionPrunesOldBytes()
  {
    await using var connection = await MapPostgres.OpenAsync();
    if (connection is null)
      return;
    var serverId = "slice-node-" + Guid.NewGuid().ToString("N")[..10];
    var store = new NodeExecutableSliceStore(connection.Db);
    var revision1 = Encoding.UTF8.GetBytes("{\"slice\":1}");
    var revision1Again = Encoding.UTF8.GetBytes("{\"slice\":1}");
    var different = Encoding.UTF8.GetBytes("{\"slice\":\"different\"}");
    var revision2 = Encoding.UTF8.GetBytes("{\"slice\":2}");

    var published = await store.PublishAsync(serverId, 1, Inputs, revision1, CancellationToken.None);
    Assert.Equal(1UL, published.Revision);
    Assert.Equal(revision1.LongLength, published.Length);

    // A second replica loses the CAS and returns the saved descriptor and bytes.
    var loser = await store.PublishAsync(serverId, 1, Inputs, revision1Again, CancellationToken.None);
    Assert.Equal(published.Sha256, loser.Sha256);
    Assert.Equal(published.Length, loser.Length);
    var stored1 = await store.GetAsync(serverId, 1, CancellationToken.None);
    Assert.NotNull(stored1);
    Assert.Equal(revision1, stored1!.Payload);

    var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      store.PublishAsync(serverId, 1, Inputs, different, CancellationToken.None));
    Assert.Contains("already exists", conflict.Message);

    var second = await store.PublishAsync(serverId, 2, Inputs, revision2, CancellationToken.None);
    Assert.Equal(2UL, second.Revision);
    Assert.Null(await store.GetAsync(serverId, 1, CancellationToken.None));
    var stored2 = await store.GetAsync(serverId, 2, CancellationToken.None);
    Assert.Equal(revision2, stored2!.Payload);

    var stale = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      store.PublishAsync(serverId, 1, Inputs, revision1, CancellationToken.None));
    Assert.Contains("older than current", stale.Message);
  }

  [Fact]
  public async Task ServicePublishesAssemblerResultAndStoresConfirmedInputVersions()
  {
    await using var connection = await MapPostgres.OpenAsync();
    if (connection is null)
      return;
    var serverId = "slice-service-" + Guid.NewGuid().ToString("N")[..10];
    var payload = Encoding.UTF8.GetBytes("""{"rules":"fixture"}""");
    var confirmed = new List<MapSliceInputVersion>
    {
      new("armed:camera-1", "true"),
      new("device:camera-1", "2"),
    };
    var assembler = new FixtureAssembler(payload, confirmed);
    var service = new NodeExecutableSliceService(
      new NodeExecutableSliceStore(connection.Db), assembler);

    var descriptor = await service.GetOrPublishAsync(
      serverId, [new MapSliceInputVersion("device:camera-1", "2")], CancellationToken.None);
    Assert.Equal(7UL, descriptor.Revision);
    Assert.Equal(confirmed, descriptor.InputVersions);
    var stored = await service.FindAsync(serverId, 7, CancellationToken.None);
    Assert.NotNull(stored);
    Assert.Equal(payload, stored!.Payload);
    Assert.Equal(1, assembler.Calls);
  }

  private sealed class FixtureAssembler(
    byte[] payload, IReadOnlyList<MapSliceInputVersion> confirmed) : INodeExecutableSliceAssembler
  {
    public int Calls { get; private set; }

    public Task<NodeExecutableSliceAssembly> AssembleAsync(
      string serverId, IReadOnlyList<MapSliceInputVersion> inputVersions, CancellationToken ct)
    {
      Calls++;
      return Task.FromResult(new NodeExecutableSliceAssembly(7, confirmed, payload));
    }
  }

  private const string CameraId = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";
  private const string InputToken = "input1";
  private const string BuildingName = "building";
  private const string FloorName = "floor";
  private static readonly DateTime Deadline = new(2026, 1, 2, 8, 0, 0, DateTimeKind.Utc);

  /// <summary>
  /// Plan 47e §2.1: the real assembler computes the initial effective arming and the ancestor
  /// deadline boundary for a node's slice, and a changed map state produces a new revision.
  /// </summary>
  [Fact]
  public async Task RealAssemblerComputesArmingPlanAndChangesWithTheMap()
  {
    await using var connection = await MapPostgres.OpenAsync();
    if (connection is null)
      return;
    var db = connection.Db;
    await db.Database.ExecuteSqlRawAsync(
      "TRUNCATE events, alarms, objects, diagram_types, device_info, device_history_subject CASCADE;");
    var (map, updates, _) = MapPostgres.Wire(db);
    var serverId = "slice-arming-" + Guid.NewGuid().ToString("N")[..10];

    var building = new BaseMarkerDTO { id = Guid.NewGuid().ToString(), name = BuildingName };
    await map.UpdateHierarchyAsync([building]);
    db.ObjectArming.Add(new DBObjectArming
    {
      object_id = Guid.Parse(building.id!), armed = true,
    });
    var floor = new BaseMarkerDTO
    {
      id = Guid.NewGuid().ToString(), name = FloorName, parent_id = building.id,
    };
    await map.UpdateHierarchyAsync([floor]);
    db.ObjectArming.Add(new DBObjectArming
    {
      object_id = Guid.Parse(floor.id!),
      armed = false,
      bypass_until = Deadline,
      restore_mode = ArmMode.Inherit,
    });

    var nodes = TestWiring.DeviceNodes(db, map, updates);
    var inputId = (await nodes.EnsureAsync(
      DeviceObjectId.CameraSource, CameraId, DeviceObjectId.DigitalInputPart, InputToken,
      CancellationToken.None))!;
    db.DeviceObjectSettings.Add(new DBDeviceObjectSettings
    {
      object_id = Guid.Parse(inputId),
      arm_mode = ArmMode.Inherit,
      trigger_on = SensorContacts.Closed,
      alarm_enabled = true,
    });
    var replica = new BaseMarkerDTO
    {
      id = Guid.NewGuid().ToString(),
      name = "camera",
      parent_id = floor.id,
      owner_id = DeviceObjectId.ForCamera(CameraId),
    };
    await map.UpdateHierarchyAsync([replica]);
    db.DevicePlacements.Add(new DBDevicePlacement
    {
      object_id = Guid.Parse(replica.id!), device_id = CameraId, is_reference = true,
    });
    await db.SaveChangesAsync();

    var assembler = new VmsMapExecutableSliceAssembler(db, new TestCameraState(false));
    var inputs = new List<MapSliceInputVersion>
    {
      new($"device:{CameraId}", "4"),
      new($"armed:{CameraId}", "false"),
      new($"parts:{CameraId}", "hash"),
    };
    var service = new NodeExecutableSliceService(
      new NodeExecutableSliceStore(db), assembler);
    var descriptor = await service.GetOrPublishAsync(serverId, inputs, CancellationToken.None);
    Assert.Equal(1UL, descriptor.Revision);

    var stored = await service.FindAsync(serverId, descriptor.Revision, CancellationToken.None);
    Assert.NotNull(stored);
    var document = MapSliceCodec.Deserialize(stored!.Payload);
    MapSliceCodec.Validate(document);
    Assert.Equal(serverId, document.ServerId);
    Assert.Equal(2, document.Arming.Subjects.Count);
    var camera = document.Arming.Subjects.Single(s => s.PartKind == DeviceObjectId.DevicePart);
    Assert.False(camera.Armed);
    Assert.Equal(floor.id, camera.SourceObjectId);
    var input = document.Arming.Subjects.Single(s => s.PartKind == DeviceObjectId.DigitalInputPart);
    Assert.Equal(inputId, input.ObjectId);
    Assert.False(input.Armed);
    Assert.Equal(floor.id, input.SourceObjectId);
    Assert.True(input.AlarmEnabled);
    Assert.Equal(SensorContacts.Closed, input.TriggerOn);
    Assert.Contains(document.Parts, p => p.ObjectId == inputId && p.PartKind == DeviceObjectId.DigitalInputPart);
    Assert.Contains(document.Parts, p => p.ObjectId == camera.ObjectId && p.PartKind == DeviceObjectId.DevicePart);

    var transition = Assert.Single(document.Arming.Transitions, t => t.ObjectId == camera.ObjectId);
    Assert.Equal(Deadline, transition.At);
    Assert.True(transition.Armed);
    Assert.Equal(building.id, transition.SourceObjectId);
    Assert.Equal([floor.id], transition.ReasonObjectIds);

    // Same map state and inputs: the same immutable revision comes back.
    var repeated = await service.GetOrPublishAsync(serverId, inputs, CancellationToken.None);
    Assert.Equal(descriptor.Revision, repeated.Revision);
    Assert.Equal(descriptor.Sha256, repeated.Sha256);

    // A different map state (the floor is explicitly disarmed without a deadline) is a new
    // revision and the old bytes are pruned.
    var floorRow = await db.ObjectArming.SingleAsync(a => a.object_id == Guid.Parse(floor.id!));
    floorRow.bypass_until = null;
    floorRow.restore_mode = null;
    await db.SaveChangesAsync();
    var changed = await service.GetOrPublishAsync(serverId, inputs, CancellationToken.None);
    Assert.Equal(2UL, changed.Revision);
    Assert.NotEqual(descriptor.Sha256, changed.Sha256);
    Assert.Null(await service.FindAsync(serverId, descriptor.Revision, CancellationToken.None));
    var changedDoc = MapSliceCodec.Deserialize(
      (await service.FindAsync(serverId, changed.Revision, CancellationToken.None))!.Payload);
    Assert.Empty(changedDoc.Arming.Transitions);
  }
}
