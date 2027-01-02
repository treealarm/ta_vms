using System.Security.Cryptography;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using VmsCfg;
using VmsDb;
using VmsJournal;

namespace VmsCfg.Tests;

/// <summary>
/// Plan 47e §2: the executable arming plan materialized from a map slice, its due boundaries
/// applied once and never re-applied after a clock rollback or a restart, and a newer revision
/// replacing the transition set without resurrecting an executed boundary.
/// </summary>
public class NodeArmingPlanPostgresTests
{
  private const string CameraId = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";
  private const string CameraObjectId = "camera-object";
  private const string InputObjectId = "input-object";
  private const string InputToken = "input1";
  private const string ServerId = "node-arming";

  private sealed class TempDatabase : IAsyncDisposable
  {
    private TempDatabase(string name, NpgsqlDataSource source,
      IDbContextFactory<VmsCfgDbContext> factory)
    {
      Name = name;
      Source = source;
      Factory = factory;
    }

    public string Name { get; }
    public NpgsqlDataSource Source { get; }
    public IDbContextFactory<VmsCfgDbContext> Factory { get; }

    public static async Task<TempDatabase> CreateAsync()
    {
      var baseBuilder = new NpgsqlConnectionStringBuilder(
        Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN")!);
      var name = "ta_arming_test_" + Guid.NewGuid().ToString("N")[..12];
      var adminBuilder = new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString)
      {
        Database = "postgres", Pooling = false,
      };
      await using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
      {
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {name};", admin);
        await create.ExecuteNonQueryAsync();
      }
      var dbBuilder = new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString)
      {
        Database = name, Pooling = false,
      };
      await using (var migrationSource = new NpgsqlDataSourceBuilder(dbBuilder.ConnectionString).Build())
      {
        await new VmsDbMigrator(migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
          "hashtext('ta_vms_schema_migrations')").MigrateAsync();
      }
      var source = new NpgsqlDataSourceBuilder(dbBuilder.ConnectionString).Build();
      var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
      return new TempDatabase(name, source, new PooledDbContextFactory<VmsCfgDbContext>(options));
    }

    public async ValueTask DisposeAsync()
    {
      await Source.DisposeAsync();
      var baseBuilder = new NpgsqlConnectionStringBuilder(
        Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN")!);
      var adminBuilder = new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString)
      {
        Database = "postgres", Pooling = false,
      };
      await using var admin = new NpgsqlConnection(adminBuilder.ConnectionString);
      await admin.OpenAsync();
      await using var drop = new NpgsqlCommand(
        $"DROP DATABASE IF EXISTS {Name} WITH (FORCE);", admin);
      await drop.ExecuteNonQueryAsync();
    }
  }

  private static NodeConfigMapSlice Slice(ulong revision, MapSliceDocument document)
  {
    MapSliceCodec.Validate(document with { ServerId = ServerId });
    var payload = MapSliceCodec.Serialize(document with { ServerId = ServerId });
    return new NodeConfigMapSlice
    {
      Revision = (long)revision,
      Length = payload.LongLength,
      Sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(),
      PayloadBase64 = Convert.ToBase64String(payload),
    };
  }

  private static MapSliceDocument Document(
    bool cameraArmed, DateTime? transitionAt, bool transitionArmed = false, bool includeInput = true,
    string? cameraSource = null, string? cameraSourceObjectId = null,
    IReadOnlyList<string>? transitionReasons = null, string? transitionSource = null,
    string? transitionSourceObjectId = null)
  {
    var subjects = new List<MapSliceArmingSubject>
    {
      new()
      {
        ObjectId = CameraObjectId,
        SourceKind = "camera",
        SourceId = CameraId,
        PartKind = "device",
        PartToken = string.Empty,
        Armed = cameraArmed,
        Mode = cameraArmed ? "armed" : "disarmed",
        Source = cameraSource ?? "explicit",
        SourceObjectId = cameraSourceObjectId ?? string.Empty,
      },
    };
    if (includeInput)
    {
      subjects.Add(new MapSliceArmingSubject
      {
        ObjectId = InputObjectId,
        SourceKind = "camera",
        SourceId = CameraId,
        PartKind = "digital_input",
        PartToken = InputToken,
        Armed = false,
        Mode = "inherit",
        Source = "none",
        AlarmEnabled = true,
        TriggerOn = SensorContacts.Closed,
      });
    }
    var transitions = new List<MapSliceArmingTransition>();
    if (transitionAt is { } at)
    {
      transitions.Add(new MapSliceArmingTransition
      {
        ObjectId = CameraObjectId,
        SourceKind = "camera",
        SourceId = CameraId,
        PartKind = "device",
        PartToken = string.Empty,
        At = at,
        Armed = transitionArmed,
        Mode = transitionArmed ? "armed" : "disarmed",
        Source = transitionSource ?? "explicit",
        SourceObjectId = transitionSourceObjectId ?? string.Empty,
        ReasonObjectIds = transitionReasons is null ? [CameraObjectId] : [.. transitionReasons],
      });
    }
    var parts = new List<MapSliceDevicePart>
    {
      new()
      {
        ObjectId = CameraObjectId,
        SourceKind = "camera",
        SourceId = CameraId,
        PartKind = "device",
        PartToken = string.Empty,
      },
    };
    if (includeInput)
    {
      parts.Add(new MapSliceDevicePart
      {
        ObjectId = InputObjectId,
        SourceKind = "camera",
        SourceId = CameraId,
        PartKind = "digital_input",
        PartToken = InputToken,
      });
    }
    return new MapSliceDocument
    {
      ServerId = ServerId,
      Parts = parts,
      Arming = new MapSliceArmingPlan { Subjects = subjects, Transitions = transitions },
    };
  }

  private sealed class FixedClock(DateTime utcNow) : TimeProvider
  {
    public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
  }

  private static async Task<bool> CameraArmedAsync(TempDatabase db)
  {
    await using var ctx = await db.Factory.CreateDbContextAsync();
    return await ctx.CameraStates.AsNoTracking()
      .AnyAsync(s => s.CameraId == CameraId && s.Armed);
  }

  private static async Task SeedCameraAsync(TempDatabase db)
  {
    foreach (var sql in new[]
             {
               "INSERT INTO device (id, kind, integration, name, enabled, generation, config_revision) VALUES ($1::uuid, 'camera', 'onvif', 'camera', true, gen_random_uuid(), 1);",
               "INSERT INTO camera_setup (camera_id, server_id) VALUES ($1::uuid, $2);",
             })
    {
      await using var seed = db.Source.CreateCommand(sql);
      seed.Parameters.AddWithValue(CameraId);
      if (sql.Contains("$2"))
        seed.Parameters.AddWithValue(ServerId);
      await seed.ExecuteNonQueryAsync();
    }
  }

  [PostgresFact]
  public async Task ADueBoundaryIsAppliedOnceAndStaysAppliedAfterRestartAndClockRollback()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var deadline = new DateTime(2026, 1, 2, 8, 0, 0, DateTimeKind.Utc);
    var slice = Slice(1, Document(cameraArmed: false, transitionAt: deadline, transitionArmed: true));
    await SeedCameraAsync(db);

    await using (var ctx = await db.Factory.CreateDbContextAsync())
    await using (var tx = await ctx.Database.BeginTransactionAsync())
    {
      await NodeArmingPlanStore.SyncAsync(
        ctx, slice, ServerId, deadline.AddMinutes(-1), tracker: null, CancellationToken.None);
      await tx.CommitAsync();
    }

    Assert.False(await CameraArmedAsync(db));
    await using (var ctx = await db.Factory.CreateDbContextAsync())
    {
      var result = await NodeArmingPlanStore.ApplyDueAsync(
        ctx, 1, deadline.AddMinutes(-1), CancellationToken.None);
      Assert.True(result.Applied);
      Assert.Empty(result.Boundaries);
    }

    // The deadline arrives: one boundary, applied and recorded.
    await using (var ctx = await db.Factory.CreateDbContextAsync())
    {
      var result = await NodeArmingPlanStore.ApplyDueAsync(
        ctx, 1, deadline, CancellationToken.None);
      Assert.True(result.Applied);
      var applied = Assert.Single(result.Boundaries);
      Assert.Equal(CameraObjectId, applied.ObjectId);
      Assert.True(applied.Armed);
      Assert.Equal([CameraObjectId], applied.ReasonObjectIds);
    }
    Assert.True(await CameraArmedAsync(db));

    // A clock rollback (a fresh context simulates a restart) must not restore the expired
    // exclusion: the stored boundary is already executed.
    await using (var ctx = await db.Factory.CreateDbContextAsync())
    {
      var result = await NodeArmingPlanStore.ApplyDueAsync(
        ctx, 1, deadline.AddHours(-2), CancellationToken.None);
      Assert.True(result.Applied);
      Assert.Empty(result.Boundaries);
    }
    Assert.True(await CameraArmedAsync(db));

    await using (var ctx = await db.Factory.CreateDbContextAsync())
    {
      var service = new NodeArmingPlanService(db.Factory);
      var plan = await service.GetPlanAsync(ServerId, CancellationToken.None);
      Assert.Equal(1UL, plan.Revision);
      var camera = plan.Subjects.Single(s => s.ObjectId == CameraObjectId);
      Assert.True(camera.Armed);
      Assert.Equal(Timestamp.FromDateTime(deadline), camera.LastExecutedBoundary);
      Assert.True(Assert.Single(plan.Transitions).Executed);
    }

    // A stale revision is refused without touching anything; a newer revision replaces the plan.
    await using (var ctx = await db.Factory.CreateDbContextAsync())
    {
      var stale = await NodeArmingPlanStore.ApplyDueAsync(
        ctx, 7, deadline.AddHours(1), CancellationToken.None);
      Assert.False(stale.Applied);
      Assert.Equal(1, stale.Revision);
    }
    var newer = Slice(2, Document(cameraArmed: true, transitionAt: null));
    await using (var ctx = await db.Factory.CreateDbContextAsync())
    await using (var tx = await ctx.Database.BeginTransactionAsync())
    {
      Assert.True(await NodeArmingPlanStore.SyncAsync(
        ctx, newer, ServerId, deadline.AddHours(-5), tracker: null, CancellationToken.None));
      await tx.CommitAsync();
    }
    Assert.True(await CameraArmedAsync(db));
    await using (var ctx = await db.Factory.CreateDbContextAsync())
    {
      var plan = await new NodeArmingPlanService(db.Factory)
        .GetPlanAsync(ServerId, CancellationToken.None);
      Assert.Equal(2UL, plan.Revision);
      Assert.Empty(plan.Transitions);
      Assert.Equal(1, await ctx.NodeArmingExecutions.CountAsync());
    }

    // An older revision can never replace the newer plan.
    await using (var ctx = await db.Factory.CreateDbContextAsync())
    await using (var tx = await ctx.Database.BeginTransactionAsync())
    {
      var older = Slice(1, Document(cameraArmed: false, transitionAt: deadline, transitionArmed: true));
      await Assert.ThrowsAsync<NodeConfigApplyRejectedException>(() =>
        NodeArmingPlanStore.SyncAsync(
          ctx, older, ServerId, deadline, tracker: null, CancellationToken.None));
    }
  }

  /// <summary>
  /// Plan 47e §2.1: a parent space's bypass deadline is carried in the slice as a boundary of the
  /// child device. The Node materialized it while connected; it then restarts (cold start) after
  /// the deadline has passed with no Site reachable. The local plan service applies the ancestor's
  /// boundary on its own clock and the camera ends up armed with the ancestor as its source.
  /// </summary>
  [PostgresFact]
  public async Task ColdStartWithoutSiteAppliesAnExpiredAncestorBypassBoundary()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    await SeedCameraAsync(db);
    const string floorObjectId = "floor";
    const string buildingObjectId = "building";
    var deadline = new DateTime(2026, 1, 2, 8, 0, 0, DateTimeKind.Utc);
    var slice = Slice(1, Document(
      cameraArmed: false,
      transitionAt: deadline,
      transitionArmed: true,
      cameraSource: "space",
      cameraSourceObjectId: floorObjectId,
      transitionReasons: [floorObjectId],
      transitionSource: "space",
      transitionSourceObjectId: buildingObjectId));

    // Materialized while the Node still had its slice: the parent's exclusion is in effect.
    await using (var ctx = await db.Factory.CreateDbContextAsync())
    await using (var tx = await ctx.Database.BeginTransactionAsync())
    {
      await NodeArmingPlanStore.SyncAsync(
        ctx, slice, ServerId, deadline.AddMinutes(-1), tracker: null, CancellationToken.None);
      await tx.CommitAsync();
    }
    Assert.False(await CameraArmedAsync(db));

    // Cold start after the deadline: a fresh local service with only the local ta_cfg and the
    // wall clock. Nothing here talks to Site.
    var restarted = new NodeArmingPlanService(
      db.Factory, new FixedClock(deadline.AddMinutes(1)));
    var plan = await restarted.GetPlanAsync(ServerId, CancellationToken.None);
    var camera = Assert.Single(plan.Subjects, s => s.ObjectId == CameraObjectId);
    Assert.False(camera.Armed);
    var pending = Assert.Single(plan.Transitions);
    Assert.False(pending.Executed);
    Assert.Equal([floorObjectId], pending.ReasonObjectIds);
    Assert.Equal(buildingObjectId, pending.SourceObjectId);

    // The first local evaluation drives the boundary on its own.
    var applied = await restarted.ApplyDueAsync(plan.Revision, CancellationToken.None);
    Assert.True(applied.Applied);
    var boundary = Assert.Single(applied.Boundaries);
    Assert.Equal(CameraObjectId, boundary.ObjectId);
    Assert.True(boundary.Armed);
    Assert.Equal(floorObjectId, Assert.Single(boundary.ReasonObjectIds));
    Assert.Equal(buildingObjectId, boundary.SourceObjectId);
    Assert.True(await CameraArmedAsync(db));

    var after = await restarted.GetPlanAsync(ServerId, CancellationToken.None);
    var armed = Assert.Single(after.Subjects, s => s.ObjectId == CameraObjectId);
    Assert.True(armed.Armed);
    Assert.Equal(buildingObjectId, armed.SourceObjectId);
    Assert.Equal(Timestamp.FromDateTime(deadline), armed.LastExecutedBoundary);
    Assert.True(Assert.Single(after.Transitions).Executed);
    Assert.Empty((await restarted.ApplyDueAsync(plan.Revision, CancellationToken.None)).Boundaries);
  }

  [PostgresFact]
  public async Task MaterializingAnArtifactAppliesThePlanAndAnnouncesItsSignal()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var deadline = new DateTime(2026, 1, 2, 8, 0, 0, DateTimeKind.Utc);
    var slice = Slice(4, Document(cameraArmed: false, transitionAt: deadline, transitionArmed: true));
    var content = new NodeConfigArtifactContent
    {
      SchemaVersion = 1,
      AuthorityId = "authority",
      MembershipId = "membership",
      ServerId = ServerId,
      Generation = 5,
      Node = new NodeConfigNode
      {
        ServerId = ServerId,
        FsId = "fs",
        OnvifId = "onvif",
        LoggerId = "logger",
      },
      Devices =
      [
        new NodeConfigDevice
        {
          Id = CameraId,
          Kind = "camera",
          Integration = "onvif",
          Name = "camera",
          Enabled = true,
          Generation = Guid.NewGuid(),
          ConfigRevision = 1,
        },
      ],
      Cameras =
      [
        new NodeConfigCamera
        {
          CameraId = CameraId,
          ServerId = ServerId,
          AssignmentRevision = 1,
          Name = "camera",
          Armed = true,
        },
      ],
      MapSlice = slice,
    };

    NodeConfigInvalidationPlan plan;
    await using (var ctx = await db.Factory.CreateDbContextAsync())
    await using (var tx = await ctx.Database.BeginTransactionAsync())
    {
      plan = await NodeConfigMaterializer.MaterializeAsync(
        ctx, content, ServerId, deadline.AddMinutes(-1), CancellationToken.None);
      await tx.CommitAsync();
    }

    Assert.Contains(plan.Signals, s =>
      s.Kind == NodeConfigInvalidationKinds.PubSub &&
      s.Target == NodeArmingPlanStore.PlanChangedTopic);
    Assert.Contains(plan.Signals, s => s.Target == "camera-state-changed");
    Assert.False(await CameraArmedAsync(db));
    await using (var ctx = await db.Factory.CreateDbContextAsync())
    {
      Assert.Equal(2, await ctx.NodeArmingSubjects.CountAsync());

      var applied = await NodeArmingPlanStore.ApplyDueAsync(
        ctx, 4, deadline, CancellationToken.None);
      var boundary = Assert.Single(applied.Boundaries);
      Assert.Equal(CameraObjectId, boundary.ObjectId);
    }
    Assert.True(await CameraArmedAsync(db));
  }

  [PostgresFact]
  public async Task MaterializerStoresComputedInputRulesPartsAndLocalReactions()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var deadline = new DateTime(2026, 1, 2, 8, 0, 0, DateTimeKind.Utc);
    var slice = Slice(4, Document(cameraArmed: true, transitionAt: null));
    var subscriptionId = Guid.NewGuid().ToString("D");
    var reaction = new LocalReaction
    {
      SubscriptionId = subscriptionId,
      Name = "local-sensor",
      Version = 2,
      EventName = LocalReactionEvents.Sensor,
      ArmedCondition = "armed",
      Selector = new LocalReactionSelector
      {
        CameraIds = [CameraId],
      },
      Actions =
      [
        new LocalReactionAction
        {
          Position = 0,
          Kind = "retain_recording",
          Parameters = System.Text.Json.JsonDocument.Parse(
            "{\"cameras\":[\"" + CameraId + "\"],\"timeout_seconds\":30}").RootElement.Clone(),
        },
      ],
      Scope = LocalReactionScopes.Local,
    };
    var content = new NodeConfigArtifactContent
    {
      SchemaVersion = 1,
      AuthorityId = "authority",
      MembershipId = "membership",
      ServerId = ServerId,
      Generation = 5,
      Node = new NodeConfigNode
      {
        ServerId = ServerId,
        FsId = "fs",
        OnvifId = "onvif",
        LoggerId = "logger",
      },
      Devices =
      [
        new NodeConfigDevice
        {
          Id = CameraId,
          Kind = "camera",
          Integration = "onvif",
          Name = "camera",
          Enabled = true,
          Generation = Guid.NewGuid(),
          ConfigRevision = 1,
        },
      ],
      Cameras =
      [
        new NodeConfigCamera
        {
          CameraId = CameraId,
          ServerId = ServerId,
          AssignmentRevision = 1,
          Name = "camera",
          Armed = true,
        },
      ],
      MapSlice = slice,
      LocalReactions = [reaction],
    };

    await using (var ctx = await db.Factory.CreateDbContextAsync())
    await using (var tx = await ctx.Database.BeginTransactionAsync())
    {
      await NodeConfigMaterializer.MaterializeAsync(
        ctx, content, ServerId, deadline.AddMinutes(-1), CancellationToken.None);
      await tx.CommitAsync();
    }

    await using (var ctx = await db.Factory.CreateDbContextAsync())
    {
      var input = await ctx.NodeArmingSubjects.SingleAsync(s => s.ObjectId == InputObjectId);
      Assert.True(input.AlarmEnabled);
      Assert.Equal(SensorContacts.Closed, input.TriggerOn);
      Assert.Equal(2, await ctx.NodeMapParts.CountAsync());
    }

    var context = new NodeRuleContextService(db.Factory);
    var json = await context.GetLocalReactionsJsonAsync(CancellationToken.None);
    var compiled = Assert.Single(LocalReactionsCodec.Deserialize(json));
    Assert.Equal(subscriptionId, compiled.SubscriptionId);
    Assert.Equal(2, compiled.Version);
    Assert.Equal("armed", compiled.ArmedCondition);
    var parts = await context.GetMapPartsAsync(CancellationToken.None);
    Assert.Contains(parts, p => p.ObjectId == InputObjectId && p.PartKind == "digital_input");
    Assert.Contains(parts, p => p.ObjectId == CameraObjectId && p.PartKind == "device");
  }
}
