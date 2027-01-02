using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using VmsMap.Adapter;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Journal;
using VmsJournal;
using ProtoJournal = Vms.Journal;

namespace VmsMap.Tests;

[Collection("postgis")]
public sealed class OutboundJournalIngressPostgresTests
{
  private const string Producer = "vmsfs";
  private const string Origin = "vmsfs/vms-east";
  private const string CameraName = "camera for journal";
  private const ulong LiveSession = 7;
  private const ulong AssignmentRevision = 3;
  private const ulong ConfigGeneration = 11;

  private sealed class KnownCameras : ICameraCatalog
  {
    public Task<CameraInfo?> GetAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult<CameraInfo?>(new CameraInfo(cameraId, CameraName, "vms-east"));

    public Task<List<CameraInfo>> ListAsync(string? serverId, CancellationToken ct) =>
      Task.FromResult(new List<CameraInfo>());
  }

  private sealed class NoRetention : IRetentionEventSource
  {
    public Task<RetentionEpisode?> FindAsync(string cameraId, DateTime alarmStartTs, CancellationToken ct) =>
      Task.FromResult<RetentionEpisode?>(null);
  }

  private sealed class World : IAsyncDisposable
  {
    public required NpgsqlDataSource DataSource { get; init; }
    public required ServiceProvider Provider { get; init; }
    public required OutboundInboxStore Store { get; init; }
    public required OutboundProjectionService Projections { get; init; }
    public required OutboundJournalIngressService Ingress { get; init; }
    public required string MembershipId { get; init; }
    public required ProtoJournal.JournalStream Stream { get; init; }

    public async ValueTask DisposeAsync()
    {
      await Provider.DisposeAsync();
      await DataSource.DisposeAsync();
    }
  }

  private static async Task<World?> OpenAsync()
  {
    if (string.IsNullOrWhiteSpace(MapPostgres.Dsn))
      return null;
    await using (var migrationSource = new NpgsqlDataSourceBuilder(MapPostgres.Dsn).Build())
    {
      await new VmsDb.VmsDbMigrator(migrationSource, "VmsMapTest", AppContext.BaseDirectory, "7743512881")
        .MigrateAsync();
    }
    var dataSourceBuilder = new NpgsqlDataSourceBuilder(MapPostgres.Dsn);
    dataSourceBuilder.EnableDynamicJson();
    dataSourceBuilder.UseNetTopologySuite();
    var dataSource = dataSourceBuilder.Build();
    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseNpgsql(dataSource, o => o.UseNetTopologySuite()).Options;

    await using (var db = new VmsMapDbContext(options))
    {
      await db.Database.ExecuteSqlRawAsync("""
        TRUNCATE outbound_barrier, outbound_stream_inbox, outbound_inbox, outbound_fact_part,
                 outbound_incomplete, accepted_fact, journal_tombstone, retention_episode,
                 source_outage, outbound_quarantine, retention_sweep_unknown,
                 reaction_history, reaction_condition, events, alarms, map_outbox, objects CASCADE;
        """);
    }

    var services = new ServiceCollection();
    services.AddSingleton(dataSource);
    services.AddScoped(_ => new VmsMapDbContext(options));
    services.AddSingleton<ICameraCatalog>(new KnownCameras());
    services.AddSingleton<IDeviceCatalog>(TestWiring.DevicesForCameras());
    services.AddScoped(sp => BuildAlarmService(sp.GetRequiredService<VmsMapDbContext>()));
    services.AddScoped(sp =>
    {
      var db = sp.GetRequiredService<VmsMapDbContext>();
      var map = new MapDb(db);
      var stateService = new StateService(db);
      var states = new StatesUpdateService(stateService, map, db);
      return TestWiring.Alarms(db, map, states);
    });
    services.AddScoped(sp =>
    {
      var db = sp.GetRequiredService<VmsMapDbContext>();
      return new EventsWriter(db, new EventsService(db, new MapDb(db)));
    });
    services.AddScoped(sp => MapPostgres.Nodes(
      sp.GetRequiredService<VmsMapDbContext>(), sp.GetRequiredService<ICameraCatalog>()));
    var provider = services.BuildServiceProvider();

    var membershipId = "membership-" + Guid.NewGuid().ToString("N");
    var store = new OutboundInboxStore(dataSource);
    var signal = new OutboundProjectionSignal();
    var ingress = new OutboundJournalIngressService(
      store, signal, NullLogger<OutboundJournalIngressService>.Instance);
    var projections = new OutboundProjectionService(
      store, provider.GetRequiredService<IServiceScopeFactory>(),
      NullLogger<OutboundProjectionService>.Instance);
    return new World
    {
      DataSource = dataSource,
      Provider = provider,
      Store = store,
      Projections = projections,
      Ingress = ingress,
      MembershipId = membershipId,
      Stream = new ProtoJournal.JournalStream
      {
        MembershipId = membershipId,
        Producer = Producer,
        Receiver = JournalReceivers.Map,
        Partition = JournalStreamKey.DefaultPartition,
        TargetParent = "site-1",
      },
    };
  }

  private static AlarmService BuildAlarmService(VmsMapDbContext db)
  {
    var map = new MapDb(db);
    var stateService = new StateService(db);
    var states = new StatesUpdateService(stateService, map, db);
    return new AlarmService(
      db, TestWiring.Alarms(db, map, states),
      new EventsWriter(db, new EventsService(db, map)),
      new NoRetention(), NullLogger<AlarmService>.Instance,
      new DbAcceptedRetentionJournal(db));
  }

  private static JournalTestCallContext TestContext() => new();

  private static async Task InstallBarrierAsync(
    World w, ulong session, bool allowed, string? membershipId = null)
  {
    var result = await w.Ingress.InstallBarrier(new ProtoJournal.InstallJournalBarrierRequest
    {
      MembershipId = membershipId ?? w.MembershipId,
      SessionNumber = session,
      Allowed = allowed,
    }, TestContext());
    Assert.True(result.Success, result.Detail);
  }

  private static RetentionEpisodeSnapshot EpisodeSnapshot(
    Guid cameraId, Guid eventUuid, long revision, DateTime expectedEnd,
    DateTime? alarmStart = null, DateTime? alarmEnd = null, bool raiseAlarm = true,
    string trigger = "motion", string? objectId = null)
  {
    const int post = 30;
    var end = alarmEnd ?? expectedEnd.AddSeconds(-post);
    return new RetentionEpisodeSnapshot(
      eventUuid.ToString("D"),
      "group-" + cameraId.ToString("N"),
      cameraId.ToString("D"),
      "main",
      alarmStart ?? DateTime.UtcNow.AddSeconds(-5),
      end,
      expectedEnd,
      objectId,
      trigger,
      raiseAlarm,
      30,
      post,
      revision);
  }

  private static IEnumerable<ProtoJournal.OutboundJournalEntry> Entries(
    World w, ulong firstSeq, string factKind, Guid factUuid, long revision, byte[] payload,
    Guid? changeUid = null, ulong sourceSession = LiveSession, ulong assignmentRevision = AssignmentRevision)
  {
    yield return Entry(w, firstSeq, factKind, factUuid, revision, payload,
      changeUid ?? Guid.NewGuid(), sourceSession, 0, 1, payload, null, assignmentRevision);
  }

  private static ProtoJournal.OutboundJournalEntry Entry(
    World w, ulong seq, string factKind, Guid factUuid, long revision, byte[] payload,
    Guid changeUid, ulong sourceSession, uint partIndex, uint partCount, byte[] fullPayload,
    string? changeOrigin, ulong assignmentRevision)
  {
    return new ProtoJournal.OutboundJournalEntry
    {
      Seq = seq,
      ChangeUid = changeUid.ToString("D"),
      FactKind = factKind,
      FactUuid = factUuid.ToString("D"),
      FactRevision = (ulong)revision,
      Payload = Google.Protobuf.ByteString.CopyFrom(payload),
      PartSha256 = JournalSha256.Hex(payload),
      PayloadSha256 = JournalSha256.Hex(fullPayload),
      TotalLength = (ulong)fullPayload.Length,
      PartIndex = partIndex,
      PartCount = partCount,
      OccurredAt = Timestamp.FromDateTime(DateTime.UtcNow),
      SourceSessionNumber = sourceSession,
      AssignmentRevision = assignmentRevision,
      ConfigGeneration = ConfigGeneration,
      TargetParent = "site-1",
      Epoch = w.MembershipId,
      Origin = changeOrigin ?? Origin,
    };
  }

  private static ProtoJournal.OutboundJournalBatch Batch(
    World w, ulong deliverySession, params ProtoJournal.OutboundJournalEntry[] entries)
  {
    var batch = new ProtoJournal.OutboundJournalBatch
    {
      Stream = w.Stream,
      DeliverySessionNumber = deliverySession,
    };
    batch.Entries.AddRange(entries);
    return batch;
  }

  private static ProtoJournal.OutboundJournalEntry RetentionEntry(
    World w, ulong seq, RetentionEpisodeSnapshot snapshot, ulong? sourceSession = null,
    string? origin = null, ProtoJournal.JournalStream? stream = null)
  {
    var payload = JournalSnapshots.SerializeRetention(snapshot);
    var entry = Entry(
      w, seq, JournalFactKinds.RetentionEpisode, Guid.Parse(snapshot.EventUuid),
      snapshot.Revision, payload, Guid.NewGuid(),
      sourceSession ?? LiveSession, 0, 1, payload, origin,
      AssignmentRevision);
    entry.Epoch = (stream ?? w.Stream).MembershipId;
    return entry;
  }

  private static ProtoJournal.OutboundJournalEntry TombstoneEntry(
    World w, ulong seq, string targetKind, Guid targetUuid, string result)
  {
    var kind = targetKind == JournalFactKinds.RetentionEpisode
      ? JournalFactKinds.RetentionTombstone
      : JournalFactKinds.SourceOutageTombstone;
    var payload = JournalSnapshots.SerializeTombstone(
      new JournalTombstoneSnapshot(targetKind, targetUuid.ToString("D"), result));
    return Entry(w, seq, kind, targetUuid, 1, payload, Guid.NewGuid(), LiveSession,
      0, 1, payload, null, AssignmentRevision);
  }

  private static ProtoJournal.OutboundJournalEntry ReactionEntry(
    World w, ulong seq, Guid factUuid, ReactionFactSnapshot snapshot, ulong? sourceSession = null)
  {
    var payload = JournalSnapshots.SerializeReaction(snapshot);
    return Entry(w, seq, JournalFactKinds.ReactionFact, factUuid, 1, payload,
      Guid.NewGuid(), sourceSession ?? LiveSession, 0, 1, payload, null, AssignmentRevision);
  }

  [Fact]
  public async Task ReactionHistoryAndFreshConditionSurviveALateReplay()
  {
    await using var w = await OpenAsync();
    if (w is null) return;
    await InstallBarrierAsync(w, LiveSession, true);

    var cameraId = Guid.NewGuid().ToString("D");
    var live = new ReactionFactSnapshot(
      Kind: "device.fact",
      DeliveryKey: "fact-live",
      SourceKind: "camera",
      SourceId: cameraId,
      PartKind: "digital_input",
      PartToken: "input1",
      Contact: "closed",
      Active: null,
      Transition: "changed",
      OccurredAt: DateTime.UtcNow,
      ParametersJson: "{}",
      Scope: "local",
      State: "SENSOR_CLOSED",
      CameraId: cameraId);
    var liveFactUuid = Guid.Parse("00000000-0000-0000-0000-000000000001");
    var lateFactUuid = Guid.Parse("00000000-0000-0000-0000-000000000002");
    var first = await w.Ingress.DeliverBatch(
      Batch(w, LiveSession, ReactionEntry(w, 1, liveFactUuid, live)),
      TestContext());
    Assert.Equal(1UL, first.AckSeq);
    var late = live with
    {
      DeliveryKey = "fact-late",
      Contact = "open",
      State = "SENSOR_OPEN",
    };
    await w.Ingress.DeliverBatch(
      Batch(w, LiveSession, ReactionEntry(w, 2, lateFactUuid, late, sourceSession: 0)),
      TestContext());
    Assert.Equal(2, await w.Projections.ProcessPendingAsync(CancellationToken.None));

    Assert.Equal(2L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM reaction_history WHERE kind = 'device.fact';"));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM reaction_history WHERE fresh = true;"));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM reaction_history WHERE fresh = false;"));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM reaction_condition WHERE source_id = $1 AND contact = 'closed' AND state = 'SENSOR_CLOSED';",
      cameraId));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM accepted_fact WHERE processing_result = 'applied';"));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM accepted_fact WHERE processing_result = 'recorded_history';"));
  }

  [Fact]
  public async Task AFreshDeviceFactBecomesAJournalEventAndAReplayDoesNot()
  {
    await using var w = await OpenAsync();
    if (w is null) return;
    await InstallBarrierAsync(w, LiveSession, true);

    var cameraId = Guid.NewGuid().ToString("D");
    var inputId = Guid.NewGuid();
    var occurredAt = new DateTime(2026, 1, 2, 9, 0, 0, DateTimeKind.Utc);
    await using (var cmd = w.DataSource.CreateCommand(
      "INSERT INTO objects (id, parent_id, name) VALUES ($1, NULL, 'input');"))
    {
      cmd.Parameters.AddWithValue(inputId);
      await cmd.ExecuteNonQueryAsync();
    }
    await using (var cmd = w.DataSource.CreateCommand("""
      INSERT INTO device_node (object_id, source_kind, source_id, part_kind, part_token)
      VALUES ($1, 'camera', $2::uuid, 'digital_input', 'input1');
      """))
    {
      cmd.Parameters.AddWithValue(inputId);
      cmd.Parameters.AddWithValue(cameraId);
      await cmd.ExecuteNonQueryAsync();
    }

    ReactionFactSnapshot Device(string key, string contact, string state) => new(
      Kind: "device.fact",
      DeliveryKey: key,
      SourceKind: "camera",
      SourceId: cameraId,
      PartKind: "digital_input",
      PartToken: "input1",
      Contact: contact,
      Active: null,
      Transition: "changed",
      OccurredAt: occurredAt,
      ParametersJson: "{}",
      Scope: "local",
      State: state,
      CameraId: cameraId);

    await w.Ingress.DeliverBatch(Batch(w, LiveSession,
      ReactionEntry(w, 1, Guid.NewGuid(), Device("fact-live", "closed", "SENSOR_CLOSED"))),
      TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(CancellationToken.None));

    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM events WHERE event_name = 'sensor' AND param0 = 'closed' AND object_id = $1 AND \"timestamp\" = $2;",
      inputId, occurredAt));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM event_props p JOIN events e ON e.id = p.owner_id WHERE e.object_id = $1 AND p.prop_name = 'contact' AND p.str_val = 'closed';",
      inputId));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM map_outbox WHERE topic = 'map-event-created';"));

    // A historical replay of the opposite contact is history only: no journal event, no outbox.
    await w.Ingress.DeliverBatch(Batch(w, LiveSession,
      ReactionEntry(w, 2, Guid.NewGuid(), Device("fact-replay", "open", "SENSOR_OPEN"),
        sourceSession: 0)), TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(CancellationToken.None));

    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM events WHERE event_name = 'sensor';"));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM map_outbox WHERE topic = 'map-event-created';"));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM reaction_history WHERE fresh = false;"));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM reaction_condition WHERE source_id = $1 AND contact = 'closed';",
      cameraId));
  }

  [Fact]
  public async Task AFreshPanelZoneFactBecomesADeviceStateEvent()
  {
    await using var w = await OpenAsync();
    if (w is null) return;
    await InstallBarrierAsync(w, LiveSession, true);

    var panelId = Guid.NewGuid().ToString("D");
    var zoneId = Guid.NewGuid();
    var occurredAt = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc);
    await using (var cmd = w.DataSource.CreateCommand(
      "INSERT INTO objects (id, parent_id, name) VALUES ($1, NULL, 'zone');"))
    {
      cmd.Parameters.AddWithValue(zoneId);
      await cmd.ExecuteNonQueryAsync();
    }
    await using (var cmd = w.DataSource.CreateCommand("""
      INSERT INTO device_node (object_id, source_kind, source_id, part_kind, part_token)
      VALUES ($1, 'fire_panel', $2::uuid, 'zone', 'zone1');
      """))
    {
      cmd.Parameters.AddWithValue(zoneId);
      cmd.Parameters.AddWithValue(panelId);
      await cmd.ExecuteNonQueryAsync();
    }

    var fact = new ReactionFactSnapshot(
      Kind: "device.fact",
      DeliveryKey: "panel-fact",
      SourceKind: "fire_panel",
      SourceId: panelId,
      PartKind: "zone",
      PartToken: "zone1",
      Contact: null,
      Active: null,
      Transition: "changed",
      OccurredAt: occurredAt,
      ParametersJson: "{}",
      Scope: "local",
      State: "FIRE_ALARM",
      CameraId: null);
    await w.Ingress.DeliverBatch(Batch(w, LiveSession,
      ReactionEntry(w, 1, Guid.NewGuid(), fact)), TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(CancellationToken.None));

    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM events WHERE event_name = 'device_state' AND param0 = 'FIRE_ALARM' AND object_id = $1 AND \"timestamp\" = $2;",
      zoneId, occurredAt));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM event_props p JOIN events e ON e.id = p.owner_id WHERE e.object_id = $1 AND p.prop_name = 'state' AND p.str_val = 'FIRE_ALARM';",
      zoneId));
  }

  [Fact]
  public async Task AFreshLiveAlarmIsActiveThenReturnedAndAcknowledgedDistinctly()
  {
    await using var w = await OpenAsync();
    if (w is null) return;
    await InstallBarrierAsync(w, LiveSession, true);

    var objectId = Guid.NewGuid();
    var cameraId = Guid.NewGuid().ToString("D");
    await using (var cmd = w.DataSource.CreateCommand(
      "INSERT INTO objects (id, parent_id, name) VALUES ($1, NULL, 'sensor');"))
    {
      cmd.Parameters.AddWithValue(objectId);
      await cmd.ExecuteNonQueryAsync();
    }
    ReactionFactSnapshot Alarm(string key, string state) => new(
      Kind: "alarm.fact",
      DeliveryKey: key,
      SourceKind: "camera",
      SourceId: cameraId,
      PartKind: "digital_input",
      PartToken: "input1",
      Contact: "closed",
      Active: state == "started",
      Transition: state,
      OccurredAt: DateTime.UtcNow,
      ParametersJson: "{}",
      Scope: "local",
      AlarmKey: $"sensor:camera:{cameraId}/digital_input/input1",
      AlarmKind: "sensor",
      State: state,
      ObjectId: objectId.ToString("D"),
      CameraId: cameraId);

    await w.Ingress.DeliverBatch(Batch(w, LiveSession,
      ReactionEntry(w, 1, Guid.NewGuid(), Alarm("alarm-live", "started"))), TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(CancellationToken.None));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE object_id = $1 AND status = 'active' AND condition_active = true;",
      objectId));

    // The condition ends while the operator has not acknowledged: the row is returned, not live.
    await w.Ingress.DeliverBatch(Batch(w, LiveSession,
      ReactionEntry(w, 2, Guid.NewGuid(), Alarm("alarm-ended", "ended"))), TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(CancellationToken.None));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE object_id = $1 AND status = 'returned' AND condition_active = false;",
      objectId));

    // The condition comes back: the returned row is live again, not a second alarm.
    await w.Ingress.DeliverBatch(Batch(w, LiveSession,
      ReactionEntry(w, 3, Guid.NewGuid(), Alarm("alarm-live-again", "started"))), TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(CancellationToken.None));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE object_id = $1 AND status = 'active' AND condition_active = true;",
      objectId));

    // Once acknowledged it is neither live nor returned; the operator's mark is its own state.
    await using (var ack = w.DataSource.CreateCommand(
      "UPDATE alarms SET status = 'acknowledged', acknowledged_at = now(), acknowledged_by = 'operator-1' WHERE object_id = $1;"))
    {
      ack.Parameters.AddWithValue(objectId);
      await ack.ExecuteNonQueryAsync();
    }
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE object_id = $1 AND status = 'acknowledged' AND acknowledged_by = 'operator-1';",
      objectId));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE object_id = $1;", objectId));
  }

  [Fact]
  public async Task AReplayedAlarmEndDoesNotOverwriteTheOperatorsAcknowledgement()
  {
    await using var w = await OpenAsync();
    if (w is null) return;
    await InstallBarrierAsync(w, LiveSession, true);

    var objectId = Guid.NewGuid();
    var cameraId = Guid.NewGuid().ToString("D");
    await using (var cmd = w.DataSource.CreateCommand(
      "INSERT INTO objects (id, parent_id, name) VALUES ($1, NULL, 'sensor');"))
    {
      cmd.Parameters.AddWithValue(objectId);
      await cmd.ExecuteNonQueryAsync();
    }
    ReactionFactSnapshot Alarm(string key, string state) => new(
      Kind: "alarm.fact",
      DeliveryKey: key,
      SourceKind: "camera",
      SourceId: cameraId,
      PartKind: "digital_input",
      PartToken: "input1",
      Contact: "closed",
      Active: state == "started",
      Transition: state,
      OccurredAt: DateTime.UtcNow,
      ParametersJson: "{}",
      Scope: "local",
      AlarmKey: $"sensor:camera:{cameraId}/digital_input/input1",
      AlarmKind: "sensor",
      State: state,
      ObjectId: objectId.ToString("D"),
      CameraId: cameraId);

    await w.Ingress.DeliverBatch(Batch(w, LiveSession,
      ReactionEntry(w, 1, Guid.NewGuid(), Alarm("alarm-start", "started"))), TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(CancellationToken.None));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE object_id = $1 AND source = 'sensor' AND condition_active = true;",
      objectId));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM reaction_condition WHERE source_id = $1 AND alarm_active = true;", cameraId));

    await using (var ack = w.DataSource.CreateCommand(
      "UPDATE alarms SET status = 'acknowledged', acknowledged_at = now(), acknowledged_by = 'operator-1' WHERE object_id = $1;"))
    {
      ack.Parameters.AddWithValue(objectId);
      await ack.ExecuteNonQueryAsync();
    }

    // A historical replay of the condition clearing changes history only.
    await w.Ingress.DeliverBatch(Batch(w, LiveSession,
      ReactionEntry(w, 2, Guid.NewGuid(), Alarm("alarm-end-replay", "ended"), sourceSession: 0)),
      TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(CancellationToken.None));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE object_id = $1 AND status = 'acknowledged' AND acknowledged_by = 'operator-1' AND condition_active = true;",
      objectId));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM reaction_history WHERE fresh = false AND kind = 'alarm.fact';"));

    // A fresh repeat of the live condition leaves the acknowledgement in place.
    await w.Ingress.DeliverBatch(Batch(w, LiveSession,
      ReactionEntry(w, 3, Guid.NewGuid(), Alarm("alarm-start-repeat", "started"))), TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(CancellationToken.None));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE object_id = $1 AND status = 'acknowledged' AND acknowledged_by = 'operator-1';",
      objectId));

    // A fresh end is the normal clear: the acknowledged row closes under the operator's name.
    await w.Ingress.DeliverBatch(Batch(w, LiveSession,
      ReactionEntry(w, 4, Guid.NewGuid(), Alarm("alarm-end-live", "ended"))), TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(CancellationToken.None));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE object_id = $1 AND status = 'closed' AND acknowledged_by = 'operator-1' AND closed_by = 'operator-1';",
      objectId));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM reaction_condition WHERE source_id = $1 AND alarm_active = false;", cameraId));
  }

  private static async Task<long> ScalarAsync(NpgsqlDataSource source, string sql, params object[] args)
  {
    await using var cmd = source.CreateCommand(sql);
    foreach (var arg in args)
      cmd.Parameters.AddWithValue(arg);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L);
  }

  [Fact]
  public async Task GapMarkerIsAckedButIncompletenessPersistsUntilOperatorConfirmation()
  {
    await using var w = await OpenAsync();
    if (w is null) return;
    await InstallBarrierAsync(w, LiveSession, true);

    var firstAt = DateTime.UtcNow.AddSeconds(-2);
    var lastAt = DateTime.UtcNow.AddSeconds(-1);
    var gapSnapshot = new JournalGapSnapshot(
      w.MembershipId, Producer, JournalReceivers.Map, JournalStreamKey.DefaultPartition,
      FirstLocalChange: 2, LastLocalChange: 3, Count: 2, Reason: "storage_budget_exhausted",
      FirstAtUtc: firstAt, LastAtUtc: lastAt);
    var payload = JournalSnapshots.SerializeGap(gapSnapshot);
    var marker = Entry(w, 1, JournalFactKinds.JournalGap, Guid.NewGuid(), 3, payload,
      Guid.NewGuid(), LiveSession, 0, 1, payload, null, AssignmentRevision);
    var ack = await w.Ingress.DeliverBatch(Batch(w, LiveSession, marker), TestContext());
    Assert.Equal(1UL, ack.AckSeq);
    Assert.Equal(2UL, ack.ExpectedSeq);
    Assert.False(ack.SchemaError);
    // The marker itself is not a business fact; it is stored as incompleteness.
    Assert.Equal(0L, await ScalarAsync(w.DataSource, "SELECT count(*) FROM accepted_fact;"));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM outbound_incomplete WHERE gap_seq = 1 AND confirmed_at IS NULL;"));

    var state = await w.Ingress.GetStreamState(
      new ProtoJournal.GetJournalStreamStateRequest { Stream = w.Stream }, TestContext());
    Assert.True(state.Incomplete);
    Assert.Equal(1UL, state.IncompleteGapSeq);
    Assert.Equal(2UL, state.IncompleteFirstLocalChange);
    Assert.Equal(3UL, state.IncompleteLastLocalChange);
    Assert.Equal(2UL, state.IncompleteCount);
    Assert.Equal("storage_budget_exhausted", state.IncompleteReason);
    Assert.Contains("2..3", state.IncompleteDetail);

    // The dense stream continues without a hole after the acknowledged marker.
    var cameraId = Guid.NewGuid();
    var eventUuid = Guid.NewGuid();
    var snapshot = EpisodeSnapshot(cameraId, eventUuid, 1, DateTime.UtcNow.AddMinutes(5));
    var next = await w.Ingress.DeliverBatch(
      Batch(w, LiveSession, RetentionEntry(w, 2, snapshot)), TestContext());
    Assert.Equal(2UL, next.AckSeq);
    // Acknowledging later positions never clears the reported incompleteness.
    state = await w.Ingress.GetStreamState(
      new ProtoJournal.GetJournalStreamStateRequest { Stream = w.Stream }, TestContext());
    Assert.True(state.Incomplete);

    var refused = await w.Ingress.ConfirmIncomplete(
      new ProtoJournal.ConfirmJournalIncompleteRequest
      {
        Stream = w.Stream,
        OperatorId = "",
      }, TestContext());
    Assert.False(refused.Success);
    var confirmed = await w.Ingress.ConfirmIncomplete(
      new ProtoJournal.ConfirmJournalIncompleteRequest
      {
        Stream = w.Stream,
        OperatorId = "operator-1",
      }, TestContext());
    Assert.True(confirmed.Success);
    state = await w.Ingress.GetStreamState(
      new ProtoJournal.GetJournalStreamStateRequest { Stream = w.Stream }, TestContext());
    Assert.False(state.Incomplete);
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM outbound_incomplete WHERE confirmed_by = 'operator-1';"));

    // Repeating the already-confirmed marker does not reopen incompleteness.
    var repeat = await w.Ingress.DeliverBatch(Batch(w, LiveSession, marker), TestContext());
    Assert.Equal(2UL, repeat.AckSeq);
    await w.Ingress.DeliverBatch(Batch(w, LiveSession, marker), TestContext());
    state = await w.Ingress.GetStreamState(
      new ProtoJournal.GetJournalStreamStateRequest { Stream = w.Stream }, TestContext());
    Assert.False(state.Incomplete);
  }

  [Fact]
  public async Task AcceptedRetentionIsAckedDurablyAndProjectedThroughTheVerifiedEntry()
  {
    await using var w = await OpenAsync();
    if (w is null) return;
    await InstallBarrierAsync(w, LiveSession, true);

    var cameraId = Guid.NewGuid();
    var eventUuid = Guid.NewGuid();
    var expectedEnd = DateTime.UtcNow.AddMinutes(5);
    var snapshot = EpisodeSnapshot(cameraId, eventUuid, 1, expectedEnd);
    var ack = await w.Ingress.DeliverBatch(
      Batch(w, LiveSession, RetentionEntry(w, 1, snapshot)), TestContext());
    Assert.Equal(1UL, ack.AckSeq);
    Assert.Equal(2UL, ack.ExpectedSeq);
    Assert.False(ack.SchemaError);
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM accepted_fact WHERE processed_at IS NULL;"));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM outbound_inbox WHERE seq = 1;"));

    Assert.Equal(1, await w.Projections.ProcessPendingAsync(default));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT revision FROM retention_episode WHERE event_uuid = $1;", eventUuid));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM events WHERE id = $1 AND event_name = 'alarm';", eventUuid));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE source = 'retention' AND status <> 'closed';"));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM accepted_fact WHERE processed_at IS NOT NULL AND processing_result = 'applied';"));

    // A repeated batch is the previous ack: no new fact, no second effect.
    var repeat = await w.Ingress.DeliverBatch(
      Batch(w, LiveSession, RetentionEntry(w, 1, snapshot)), TestContext());
    Assert.Equal(1UL, repeat.AckSeq);
    Assert.Equal(0, await w.Projections.ProcessPendingAsync(default));

    // A renewal moves the projected end and keeps one journal record per event_uuid.
    var renewedEnd = expectedEnd.AddMinutes(5);
    var renewal = EpisodeSnapshot(cameraId, eventUuid, 2, renewedEnd,
      alarmEnd: renewedEnd.AddSeconds(-30));
    var renewalAck = await w.Ingress.DeliverBatch(
      Batch(w, LiveSession, RetentionEntry(w, 2, renewal)), TestContext());
    Assert.Equal(2UL, renewalAck.AckSeq);
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(default));
    Assert.Equal(2L, await ScalarAsync(w.DataSource,
      "SELECT revision FROM retention_episode WHERE event_uuid = $1;", eventUuid));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM events WHERE id = $1;", eventUuid));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE source = 'retention' AND status <> 'closed';"));
    var storedEnd = await DateTimeScalarAsync(w.DataSource,
      "SELECT expected_end_ts FROM alarms WHERE source = 'retention' ORDER BY raised_at DESC LIMIT 1;");
    Assert.Equal(renewedEnd, storedEnd, TimeSpan.FromMilliseconds(1));
  }

  private static async Task<DateTime> DateTimeScalarAsync(NpgsqlDataSource source, string sql)
  {
    await using var cmd = source.CreateCommand(sql);
    return DateTime.SpecifyKind((DateTime)(await cmd.ExecuteScalarAsync())!, DateTimeKind.Utc);
  }

  [Fact]
  public async Task ExpiredAndHistoricalFactsWriteHistoryWithoutALiveAlarm()
  {
    await using var w = await OpenAsync();
    if (w is null) return;
    await InstallBarrierAsync(w, LiveSession, true);

    // Expired revision: history event, no live alarm and no ALARM state.
    var expiredCamera = Guid.NewGuid();
    var expiredUuid = Guid.NewGuid();
    var expiredAlarmEnd = DateTime.UtcNow.AddMinutes(-6);
    var expired = EpisodeSnapshot(expiredCamera, expiredUuid, 1, expiredAlarmEnd.AddSeconds(30),
      alarmStart: DateTime.UtcNow.AddMinutes(-10), alarmEnd: expiredAlarmEnd);
    await w.Ingress.DeliverBatch(Batch(w, LiveSession, RetentionEntry(w, 1, expired)), TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(default));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM events WHERE id = $1;", expiredUuid));
    Assert.Equal(0L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE status <> 'closed';"));

    // Fact produced while no link was live: accepted as history, no live alarm.
    var offlineCamera = Guid.NewGuid();
    var offlineUuid = Guid.NewGuid();
    var offline = EpisodeSnapshot(offlineCamera, offlineUuid, 1, DateTime.UtcNow.AddMinutes(5));
    await w.Ingress.DeliverBatch(Batch(w, LiveSession,
      RetentionEntry(w, 2, offline, sourceSession: 0)), TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(default));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM events WHERE id = $1;", offlineUuid));
    Assert.Equal(0L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE status <> 'closed';"));

    // Accepted during the live session, but the session is no longer live when projected:
    // history only — a fact accepted before a barrier remains history, not a current command.
    var closedCamera = Guid.NewGuid();
    var closedUuid = Guid.NewGuid();
    var closed = EpisodeSnapshot(closedCamera, closedUuid, 1, DateTime.UtcNow.AddMinutes(5));
    await w.Ingress.DeliverBatch(Batch(w, LiveSession, RetentionEntry(w, 3, closed)), TestContext());
    await InstallBarrierAsync(w, LiveSession, false);
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(default));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM events WHERE id = $1;", closedUuid));
    Assert.Equal(0L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE status <> 'closed';"));
  }

  [Fact]
  public async Task TombstoneCutsLateRecordsOffWithAnExplicitResult()
  {
    await using var w = await OpenAsync();
    if (w is null) return;
    await InstallBarrierAsync(w, LiveSession, true);
    var cameraId = Guid.NewGuid();
    var eventUuid = Guid.NewGuid();
    var first = EpisodeSnapshot(cameraId, eventUuid, 1, DateTime.UtcNow.AddMinutes(5));
    await w.Ingress.DeliverBatch(Batch(w, LiveSession, RetentionEntry(w, 1, first)), TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(default));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM retention_episode WHERE event_uuid = $1;", eventUuid));

    await w.Ingress.DeliverBatch(Batch(w, LiveSession,
      TombstoneEntry(w, 2, JournalFactKinds.RetentionEpisode, eventUuid, "purged")), TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(default));
    Assert.Equal(0L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM retention_episode WHERE event_uuid = $1;", eventUuid));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM journal_tombstone WHERE target_uuid = $1 AND result = 'purged';", eventUuid));

    var late = EpisodeSnapshot(cameraId, eventUuid, 3, DateTime.UtcNow.AddMinutes(9));
    await w.Ingress.DeliverBatch(Batch(w, LiveSession, RetentionEntry(w, 3, late)), TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(default));
    Assert.Equal(0L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM retention_episode WHERE event_uuid = $1;", eventUuid));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM accepted_fact WHERE fact_revision = 3 AND processing_result = 'tombstoned';"));
  }

  [Fact]
  public async Task GapRepeatContentSubstitutionAndSchemaErrorAreSeparated()
  {
    await using var w = await OpenAsync();
    if (w is null) return;
    await InstallBarrierAsync(w, LiveSession, true);
    var cameraId = Guid.NewGuid();
    var eventUuid = Guid.NewGuid();
    var snapshot = EpisodeSnapshot(cameraId, eventUuid, 1, DateTime.UtcNow.AddMinutes(5));
    var entry1 = RetentionEntry(w, 1, snapshot);

    // A missing first position is a gap and accepts nothing.
    var gap = await w.Ingress.DeliverBatch(Batch(w, LiveSession, RetentionEntry(w, 2, snapshot)),
      TestContext());
    Assert.True(gap.Gap);
    Assert.Equal(0UL, gap.AckSeq);
    Assert.Equal(0L, await ScalarAsync(w.DataSource, "SELECT count(*) FROM accepted_fact;"));

    var accepted = await w.Ingress.DeliverBatch(Batch(w, LiveSession, entry1), TestContext());
    Assert.Equal(1UL, accepted.AckSeq);
    Assert.False(accepted.Quarantined);

    // Repeat of the same position is answered with the previous ack.
    var repeat = await w.Ingress.DeliverBatch(Batch(w, LiveSession, entry1), TestContext());
    Assert.Equal(1UL, repeat.AckSeq);
    Assert.False(repeat.Quarantined);

    // Different bytes at an accepted key are quarantined with diagnostics, not substituted.
    var changed = JournalSnapshots.SerializeRetention(
      EpisodeSnapshot(cameraId, eventUuid, 1, DateTime.UtcNow.AddMinutes(50), trigger: "tampered"));
    var substitution = RetentionEntry(w, 1, EpisodeSnapshot(cameraId, eventUuid, 1,
      DateTime.UtcNow.AddMinutes(50), trigger: "tampered"));
    substitution.ChangeUid = entry1.ChangeUid;
    var quarantined = await w.Ingress.DeliverBatch(Batch(w, LiveSession, substitution), TestContext());
    Assert.True(quarantined.Quarantined);
    Assert.Equal(1UL, quarantined.AckSeq);
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM outbound_quarantine WHERE reason = 'content_substitution';"));

    // A malformed snapshot stops only that stream; another stream keeps accepting.
    var badStream = new ProtoJournal.JournalStream
    {
      MembershipId = w.MembershipId,
      Producer = Producer,
      Receiver = JournalReceivers.Map,
      Partition = "second",
      TargetParent = "site-1",
    };
    var badBatch = Batch(w, LiveSession);
    badBatch.Stream = badStream;
    var badEntry = RetentionEntry(w, 1, EpisodeSnapshot(cameraId, Guid.NewGuid(), 1,
      DateTime.UtcNow.AddMinutes(5)));
    badEntry.Payload = Google.Protobuf.ByteString.CopyFromUtf8("{\"not\":\"a snapshot\"}");
    badEntry.PartSha256 = JournalSha256.Hex(badEntry.Payload.ToByteArray());
    badEntry.PayloadSha256 = badEntry.PartSha256;
    badEntry.TotalLength = (ulong)badEntry.Payload.Length;
    badBatch.Entries.Add(badEntry);
    var schema = await w.Ingress.DeliverBatch(badBatch, TestContext());
    Assert.True(schema.SchemaError);
    Assert.Equal(0UL, schema.AckSeq);
    var afterSchema = Batch(w, LiveSession, badEntry);
    afterSchema.Stream = badStream;
    var stillStopped = await w.Ingress.DeliverBatch(afterSchema, TestContext());
    Assert.True(stillStopped.SchemaError);

    var goodAgain = RetentionEntry(w, 2, EpisodeSnapshot(Guid.NewGuid(), Guid.NewGuid(), 1,
      DateTime.UtcNow.AddMinutes(5)));
    var ok = await w.Ingress.DeliverBatch(Batch(w, LiveSession, goodAgain), TestContext());
    Assert.Equal(2UL, ok.AckSeq);
    Assert.False(ok.SchemaError);
  }

  [Fact]
  public async Task ReorderedGapAndRepeatKeepTheAcceptedSetAndEffectCount()
  {
    await using var w = await OpenAsync();
    if (w is null) return;
    await InstallBarrierAsync(w, LiveSession, true);
    var cameraId = Guid.NewGuid();
    var firstUuid = Guid.NewGuid();
    var secondUuid = Guid.NewGuid();
    var first = RetentionEntry(w, 1,
      EpisodeSnapshot(cameraId, firstUuid, 1, DateTime.UtcNow.AddMinutes(5)));
    var second = RetentionEntry(w, 2,
      EpisodeSnapshot(cameraId, secondUuid, 1, DateTime.UtcNow.AddMinutes(5)));

    // A packet that arrives before its predecessor is a gap: nothing is accepted and the
    // expected position stays at the first missing slot.
    var reordered = await w.Ingress.DeliverBatch(Batch(w, LiveSession, second), TestContext());
    Assert.True(reordered.Gap);
    Assert.Equal(0UL, reordered.AckSeq);
    Assert.Equal(1UL, reordered.ExpectedSeq);
    Assert.Equal(0L, await ScalarAsync(w.DataSource, "SELECT count(*) FROM accepted_fact;"));

    var firstAck = await w.Ingress.DeliverBatch(Batch(w, LiveSession, first), TestContext());
    Assert.Equal(1UL, firstAck.AckSeq);
    Assert.False(firstAck.Gap);

    // Retransmission from the expected position fills the gap without duplicating the first fact.
    var secondAck = await w.Ingress.DeliverBatch(Batch(w, LiveSession, second), TestContext());
    Assert.Equal(2UL, secondAck.AckSeq);

    // A lost response after commit repeats the same acknowledgement; neither accepted facts nor
    // projections grow.
    var repeatedSecond = await w.Ingress.DeliverBatch(Batch(w, LiveSession, second), TestContext());
    Assert.Equal(2UL, repeatedSecond.AckSeq);
    Assert.False(repeatedSecond.Quarantined);
    var repeatedFirst = await w.Ingress.DeliverBatch(Batch(w, LiveSession, first), TestContext());
    Assert.Equal(2UL, repeatedFirst.AckSeq);
    Assert.False(repeatedFirst.Quarantined);

    Assert.Equal(2L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM accepted_fact WHERE origin = $1;", Origin));
    Assert.Equal(2L, await ScalarAsync(w.DataSource, """
      SELECT count(*) FROM accepted_fact
      WHERE origin = $1 AND fact_uuid IN ($2, $3);
      """, Origin, firstUuid, secondUuid));
    Assert.Equal(2L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM outbound_inbox WHERE seq IN (1, 2);"));
    Assert.Equal(2L, await ScalarAsync(w.DataSource,
      "SELECT checkpoint_seq FROM outbound_stream_inbox WHERE membership_id = $1;",
      w.MembershipId));

    Assert.Equal(2, await w.Projections.ProcessPendingAsync(default));
    Assert.Equal(2L, await ScalarAsync(w.DataSource, "SELECT count(*) FROM retention_episode;"));
    Assert.Equal(2L, await ScalarAsync(w.DataSource, """
      SELECT count(*) FROM retention_episode WHERE event_uuid IN ($1, $2);
      """, firstUuid, secondUuid));
    Assert.Equal(2L, await ScalarAsync(w.DataSource, """
      SELECT count(*) FROM events WHERE id IN ($1, $2) AND event_name = 'alarm';
      """, firstUuid, secondUuid));

    // Replaying both positions after projection still causes no second effect.
    var replay = await w.Ingress.DeliverBatch(Batch(w, LiveSession, first, second), TestContext());
    Assert.Equal(2UL, replay.AckSeq);
    Assert.Equal(0, await w.Projections.ProcessPendingAsync(default));
    Assert.Equal(2L, await ScalarAsync(w.DataSource, "SELECT count(*) FROM retention_episode;"));
  }

  [Fact]
  public async Task MultiPartFactIsAssembledAndDeduplicatedByOriginAndUuidAcrossMemberships()
  {
    await using var w = await OpenAsync();
    if (w is null) return;
    await InstallBarrierAsync(w, LiveSession, true);
    var cameraId = Guid.NewGuid();
    var eventUuid = Guid.NewGuid();
    var big = EpisodeSnapshot(cameraId, eventUuid, 1, DateTime.UtcNow.AddMinutes(5),
      objectId: new string('x', JournalLimits.MaxPartBytes + 512));
    var full = JournalSnapshots.SerializeRetention(big);
    var parts = JournalFactParts.Split(
      new JournalFactMetadata(
        JournalFactKinds.RetentionEpisode, eventUuid, 1, DateTime.UtcNow, LiveSession,
        AssignmentRevision, ConfigGeneration, "site-1", w.MembershipId, Origin), full);
    Assert.Equal(2, parts.Count);

    var batch = Batch(w, LiveSession);
    for (var i = 0; i < parts.Count; i++)
    {
      batch.Entries.Add(Entry(w, (ulong)(i + 1), JournalFactKinds.RetentionEpisode, eventUuid,
        1, parts[i].Payload, parts[i].ChangeUid, LiveSession, parts[i].PartIndex,
        parts[i].PartCount, full, null, AssignmentRevision));
    }
    var ack = await w.Ingress.DeliverBatch(batch, TestContext());
    Assert.Equal(2UL, ack.AckSeq);
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM accepted_fact WHERE fact_uuid = $1 AND fact_revision = 1;", eventUuid));
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(default));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM retention_episode WHERE event_uuid = $1;", eventUuid));
    Assert.Equal(1L, await ScalarAsync(w.DataSource, "SELECT count(*) FROM events;"));

    // A new membership epoch re-imports the same fact at a new transport position: deduplication
    // is by immutable origin + UUID + revision, so there is still one effect.
    var newMembership = "membership-" + Guid.NewGuid().ToString("N");
    var newStream = new ProtoJournal.JournalStream
    {
      MembershipId = newMembership,
      Producer = Producer,
      Receiver = JournalReceivers.Map,
      Partition = JournalStreamKey.DefaultPartition,
      TargetParent = "site-1",
    };
    await InstallBarrierAsync(w, 8, true, newMembership);
    var reimport = Batch(w, 8, Entry(w, 1, JournalFactKinds.RetentionEpisode, eventUuid, 1,
      full, Guid.NewGuid(), 0, 0, 1, full, Origin, AssignmentRevision));
    reimport.Stream = newStream;
    reimport.Entries[0].Epoch = newMembership;
    var imported = await w.Ingress.DeliverBatch(reimport, TestContext());
    Assert.Equal(1UL, imported.AckSeq);
    Assert.False(imported.Quarantined);
    Assert.Equal(0, await w.Projections.ProcessPendingAsync(default));
    Assert.Equal(1L, await ScalarAsync(w.DataSource, "SELECT count(*) FROM events;"));

    // Different content for the same immutable fact key is a substitution, not a new revision.
    var otherPayload = JournalSnapshots.SerializeRetention(
      EpisodeSnapshot(cameraId, eventUuid, 1, DateTime.UtcNow.AddMinutes(50)));
    var other = Batch(w, 8, Entry(w, 2, JournalFactKinds.RetentionEpisode, eventUuid, 1,
      otherPayload, Guid.NewGuid(), 0, 0, 1, otherPayload, Origin, AssignmentRevision));
    other.Stream = newStream;
    other.Entries[0].Epoch = newMembership;
    var substituted = await w.Ingress.DeliverBatch(other, TestContext());
    Assert.True(substituted.Quarantined);
  }

  [Fact]
  public async Task SweepReadsAcceptedRevisionsAndKeepsUnknownTailsSeparate()
  {
    await using var w = await OpenAsync();
    if (w is null) return;
    await InstallBarrierAsync(w, LiveSession, true);
    var cameraId = Guid.NewGuid();
    var eventUuid = Guid.NewGuid();
    var expectedEnd = DateTime.UtcNow.AddMinutes(5);
    await w.Ingress.DeliverBatch(Batch(w, LiveSession,
      RetentionEntry(w, 1, EpisodeSnapshot(cameraId, eventUuid, 1, expectedEnd))), TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(default));

    // The alarm's projection is moved into the past; the accepted revision still says it runs.
    await using (var setPast = w.DataSource.CreateCommand("""
      UPDATE alarms SET expected_end_ts = now() - interval '1 minute' WHERE source = 'retention';
      """))
    {
      await setPast.ExecuteNonQueryAsync();
    }
    using (var scope = w.Provider.CreateScope())
    {
      await scope.ServiceProvider.GetRequiredService<AlarmService>().SweepAsync(default);
    }
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE source = 'retention' AND status <> 'closed';"));
    Assert.Equal(expectedEnd, await DateTimeScalarAsync(w.DataSource,
      "SELECT expected_end_ts FROM alarms WHERE source = 'retention' ORDER BY raised_at DESC LIMIT 1;"),
      TimeSpan.FromMilliseconds(1));

    // The accepted revision has now ended: the alarm closes.
    await using (var expire = w.DataSource.CreateCommand("""
      UPDATE retention_episode SET expected_end_ts = now() - interval '1 minute' WHERE event_uuid = $1;
      """))
    {
      expire.Parameters.AddWithValue(eventUuid);
      await expire.ExecuteNonQueryAsync();
    }
    await using (var setPast = w.DataSource.CreateCommand("""
      UPDATE alarms SET expected_end_ts = now() - interval '1 minute' WHERE source = 'retention';
      """))
    {
      await setPast.ExecuteNonQueryAsync();
    }
    using (var scope = w.Provider.CreateScope())
    {
      await scope.ServiceProvider.GetRequiredService<AlarmService>().SweepAsync(default);
    }
    Assert.Equal(0L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE source = 'retention' AND status <> 'closed';"));

    // Unknown tail: an alarm whose accepted revision is gone is not a confirmed end.
    var secondUuid = Guid.NewGuid();
    await w.Ingress.DeliverBatch(Batch(w, LiveSession,
      RetentionEntry(w, 2, EpisodeSnapshot(cameraId, secondUuid, 1, DateTime.UtcNow.AddMinutes(5)))),
      TestContext());
    Assert.Equal(1, await w.Projections.ProcessPendingAsync(default));
    await using (var deleteEpisode = w.DataSource.CreateCommand(
      "DELETE FROM retention_episode WHERE event_uuid = $1;"))
    {
      deleteEpisode.Parameters.AddWithValue(secondUuid);
      await deleteEpisode.ExecuteNonQueryAsync();
    }
    await using (var setPast = w.DataSource.CreateCommand("""
      UPDATE alarms SET expected_end_ts = now() - interval '1 minute'
      WHERE source = 'retention' AND status <> 'closed';
      """))
    {
      await setPast.ExecuteNonQueryAsync();
    }
    using (var scope = w.Provider.CreateScope())
    {
      await scope.ServiceProvider.GetRequiredService<AlarmService>().SweepAsync(default);
    }
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM alarms WHERE source = 'retention' AND status <> 'closed';"));
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM retention_sweep_unknown WHERE event_uuid = $1;", secondUuid));
  }

  [Fact]
  public async Task OldSessionPacketAfterTheNewBarrierIsRejectedAndNextPositionContinuesWithoutGap()
  {
    await using var w = await OpenAsync();
    if (w is null) return;
    const ulong newSession = LiveSession + 1;
    await InstallBarrierAsync(w, LiveSession, true);
    var cameraId = Guid.NewGuid();
    var first = Guid.NewGuid();
    var firstSnapshot = EpisodeSnapshot(cameraId, first, 1, DateTime.UtcNow.AddMinutes(5));
    var accepted = await w.Ingress.DeliverBatch(
      Batch(w, LiveSession, RetentionEntry(w, 1, firstSnapshot)), TestContext());
    Assert.Equal(1UL, accepted.AckSeq);

    // A reconnect replaces the session barrier; the old session can no longer write, repeat or
    // restart the flow.
    await InstallBarrierAsync(w, newSession, true);
    var second = Guid.NewGuid();
    var secondEntry = RetentionEntry(w, 2,
      EpisodeSnapshot(cameraId, second, 1, DateTime.UtcNow.AddMinutes(6)));
    var oldSession = await Assert.ThrowsAsync<RpcException>(() =>
      w.Ingress.DeliverBatch(Batch(w, LiveSession, secondEntry), TestContext()));
    Assert.Equal(StatusCode.FailedPrecondition, oldSession.StatusCode);
    var oldRepeat = await Assert.ThrowsAsync<RpcException>(() =>
      w.Ingress.DeliverBatch(Batch(w, LiveSession, RetentionEntry(w, 1, firstSnapshot)), TestContext()));
    Assert.Equal(StatusCode.FailedPrecondition, oldRepeat.StatusCode);

    // The new session continues from the receiver cursor; a purge marker takes its own position
    // and the following fact has no hole.
    var survived = await w.Ingress.DeliverBatch(
      Batch(w, newSession, secondEntry), TestContext());
    Assert.Equal(2UL, survived.AckSeq);
    var tombstone = TombstoneEntry(w, 3, JournalFactKinds.RetentionEpisode, second, "purged");
    var markerAck = await w.Ingress.DeliverBatch(Batch(w, newSession, tombstone), TestContext());
    Assert.Equal(3UL, markerAck.AckSeq);
    var third = Guid.NewGuid();
    var thirdAck = await w.Ingress.DeliverBatch(Batch(w, newSession,
      RetentionEntry(w, 4, EpisodeSnapshot(cameraId, third, 1, DateTime.UtcNow.AddMinutes(7)))),
      TestContext());
    Assert.Equal(4UL, thirdAck.AckSeq);
    Assert.Equal(1L, await ScalarAsync(w.DataSource,
      "SELECT count(*) FROM accepted_fact WHERE fact_kind = $1 AND fact_uuid = $2;",
      JournalFactKinds.RetentionEpisode, first));

    // A late packet from the old session at an earlier position still cannot restore history.
    var late = await Assert.ThrowsAsync<RpcException>(() =>
      w.Ingress.DeliverBatch(Batch(w, LiveSession,
        RetentionEntry(w, 1, EpisodeSnapshot(cameraId, first, 1, DateTime.UtcNow.AddMinutes(5),
          trigger: "tampered"))), TestContext()));
    Assert.Equal(StatusCode.FailedPrecondition, late.StatusCode);
    Assert.Equal(4L, await ScalarAsync(w.DataSource,
      "SELECT checkpoint_seq FROM outbound_stream_inbox WHERE membership_id = $1;",
      w.MembershipId));
  }
}

internal sealed class JournalTestCallContext : ServerCallContext
{
  protected override string MethodCore => "test";
  protected override string HostCore => "localhost";
  protected override string PeerCore => "peer";
  protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(1);
  protected override Metadata RequestHeadersCore => [];
  protected override CancellationToken CancellationTokenCore => CancellationToken.None;
  protected override Metadata ResponseTrailersCore => [];
  protected override Status StatusCore { get; set; }
  protected override WriteOptions? WriteOptionsCore { get; set; }
  protected override AuthContext AuthContextCore => null!;
  protected override ContextPropagationToken CreatePropagationTokenCore(
    ContextPropagationOptions? options) => throw new NotSupportedException();
  protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
    Task.CompletedTask;

}
