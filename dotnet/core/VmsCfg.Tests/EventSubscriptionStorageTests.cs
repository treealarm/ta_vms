using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsCfg.Tests;

// Saving a subscription is where a bad selector becomes a message rather than a rule that silently
// never fires, and where the version a run snapshots is assigned. Both need a migrated database:
// the table and the camera lookup are the database's. Runs when VMS_CFG_TEST_DSN points at a
// scratch database, like the device-settings and alarm-definition tests.
public class EventSubscriptionStoragePostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");

  [Fact]
  public async Task AnUpsertChecksTheCameraAndGrowsTheVersion()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return;

    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(
        migrationSource, "VmsCfgTest", AppContext.BaseDirectory, "hashtext('ta_vms_schema_migrations')")
        .MigrateAsync();
    }

    await using var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    var options = new DbContextOptionsBuilder<VmsCfgDbContext>()
      .UseNpgsql(source)
      .Options;
    var storage = new EventSubscriptionStorage(new PooledDbContextFactory<VmsCfgDbContext>(options));

    var cameraId = Guid.NewGuid().ToString();
    var subscriptionId = Guid.NewGuid().ToString();

    await CameraFixtures.InsertCameraAsync(source, cameraId, "test-server");

    try
    {
      var subscription = Subscription(subscriptionId, cameraId);

      var (first, firstError) = await storage.UpsertAsync(subscription, default);
      Assert.Null(firstError);
      Assert.Equal(1, first!.Version);

      var (second, secondError) = await storage.UpsertAsync(first, default);
      Assert.Null(secondError);
      Assert.Equal(2, second!.Version);
      Assert.Equal(2, (await storage.GetAsync(subscriptionId, default))!.Version);

      var listed = await storage.ListAsync(default);
      var stored = Assert.Single(listed, x => x.Id == subscriptionId);
      Assert.Equal(subscription.Name, stored.Name);
      // jsonb does not keep key order or spacing, so the comparison is by value.
      Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(
        System.Text.Json.Nodes.JsonNode.Parse(subscription.SourceFilter),
        System.Text.Json.Nodes.JsonNode.Parse(stored.SourceFilter)));
      var action = Assert.Single(stored.Actions);
      Assert.Equal("retain_recording", action.Kind);
      Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(
        System.Text.Json.Nodes.JsonNode.Parse(subscription.Actions[0].Params),
        System.Text.Json.Nodes.JsonNode.Parse(action.Params)));

      // A camera that does not exist is refused before anything is written.
      var missing = Subscription(Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
      var (refused, error) = await storage.UpsertAsync(missing, default);
      Assert.Null(refused);
      Assert.Contains("no such camera", error);

      // The same for a bad selector, whatever the camera.
      var broken = Subscription(Guid.NewGuid().ToString(), cameraId);
      broken.SourceFilter = """{"nonsense":[]}""";
      var (_, selectorError) = await storage.UpsertAsync(broken, default);
      Assert.Contains("unknown source_filter key", selectorError);

      Assert.True((await storage.RemoveAsync(subscriptionId, default)).Removed);
      Assert.Null(await storage.GetAsync(subscriptionId, default));
    }
    finally
    {
      await CameraFixtures.DeleteCameraAsync(source, cameraId);
    }
  }

  [Fact]
  public async Task SavedSubscriptionsCarryAnExplicitScopeAndUnsupportedOnesStaySiteOnly()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return;

    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(
        migrationSource, "VmsCfgTest", AppContext.BaseDirectory, "hashtext('ta_vms_schema_migrations')")
        .MigrateAsync();
    }

    await using var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    var options = new DbContextOptionsBuilder<VmsCfgDbContext>()
      .UseNpgsql(source)
      .Options;
    var factory = new PooledDbContextFactory<VmsCfgDbContext>(options);
    var storage = new EventSubscriptionStorage(factory, DeploymentProfile.FromRole("site", null));
    var legacyStorage = new EventSubscriptionStorage(factory, DeploymentProfile.FromRole(null, null));

    var cameraA = Guid.NewGuid().ToString();
    var cameraB = Guid.NewGuid().ToString();
    const string nodeA = "node-a";
    const string nodeB = "node-b";
    var savedIds = new List<string>();
    await CameraFixtures.InsertCameraAsync(source, cameraA, nodeA, "camera-a");
    await CameraFixtures.InsertCameraAsync(source, cameraB, nodeB, "camera-b");

    try
    {
      async Task<EventSubscription> SaveAsync(EventSubscription subscription)
      {
        var (saved, error) = await storage.UpsertAsync(subscription, default);
        Assert.Null(error);
        savedIds.Add(saved!.Id);
        return (await storage.GetAsync(saved.Id, default))!;
      }

      static SubscriptionAction Retain(IReadOnlyList<string> cameras) => new()
      {
        Position = 0,
        Kind = "retain_recording",
        Params = "{\"cameras\":[" + string.Join(",", cameras.Select(c => $"\"{c}\""))
          + "],\"timeout_seconds\":30}",
      };

      var localSensor = await SaveAsync(new EventSubscription
      {
        Id = Guid.NewGuid().ToString(),
        Name = "local-sensor",
        Enabled = true,
        EventName = "sensor",
        SourceFilter = "{\"camera_ids\":[\"" + cameraA + "\"]}",
        ArmedCondition = "armed",
        CooldownMs = 0,
        Actions = { Retain([cameraA]) },
      });
      Assert.Equal(EventSubscriptionAvailability.Local, localSensor.ExecutionScope);
      Assert.Equal($"node:{nodeA}", localSensor.ExecutionDetail);

      var localPanel = await SaveAsync(new EventSubscription
      {
        Id = Guid.NewGuid().ToString(),
        Name = "local-panel",
        Enabled = true,
        EventName = "device_state",
        SourceFilter = "{\"object_ids\":[\"" + Guid.NewGuid() + "\"]}",
        ArmedCondition = "any",
        CooldownMs = 0,
        Actions = { Retain([cameraA]) },
      });
      Assert.Equal(EventSubscriptionAvailability.Local, localPanel.ExecutionScope);
      Assert.Equal($"node:{nodeA}", localPanel.ExecutionDetail);

      var relay = await SaveAsync(new EventSubscription
      {
        Id = Guid.NewGuid().ToString(),
        Name = "relay-action",
        Enabled = true,
        EventName = "sensor",
        SourceFilter = "{\"camera_ids\":[\"" + cameraA + "\"]}",
        ArmedCondition = "any",
        CooldownMs = 0,
        Actions =
        {
          new SubscriptionAction
          {
            Position = 0,
            Kind = "set_relay",
            Params = "{\"camera_id\":\"" + cameraA + "\",\"token\":\"lamp\",\"active\":true}",
          },
        },
      });
      Assert.Equal(EventSubscriptionAvailability.SiteOnly, relay.ExecutionScope);
      Assert.Equal("non_local_action", relay.ExecutionDetail);

      var analytics = await SaveAsync(new EventSubscription
      {
        Id = Guid.NewGuid().ToString(),
        Name = "analytics-floor",
        Enabled = true,
        EventName = "sensor",
        SourceFilter = "{\"camera_ids\":[\"" + cameraA + "\"],\"props\":{\"min_confidence\":0.8}}",
        ArmedCondition = "any",
        CooldownMs = 0,
        Actions = { Retain([cameraA]) },
      });
      Assert.Equal(EventSubscriptionAvailability.SiteOnly, analytics.ExecutionScope);
      Assert.Equal("requires_analytics", analytics.ExecutionDetail);

      var crossNode = await SaveAsync(new EventSubscription
      {
        Id = Guid.NewGuid().ToString(),
        Name = "cross-node-target",
        Enabled = true,
        EventName = "sensor",
        SourceFilter = "{\"camera_ids\":[\"" + cameraA + "\"]}",
        ArmedCondition = "any",
        CooldownMs = 0,
        Actions = { Retain([cameraB]) },
      });
      Assert.Equal(EventSubscriptionAvailability.SiteOnly, crossNode.ExecutionScope);
      Assert.Equal("cross_node", crossNode.ExecutionDetail);

      var unsupportedKind = await SaveAsync(new EventSubscription
      {
        Id = Guid.NewGuid().ToString(),
        Name = "relay-kind",
        Enabled = true,
        EventName = "sensor",
        SourceFilter = "{\"camera_ids\":[\"" + cameraA + "\"],\"kinds\":[\"relay\"]}",
        ArmedCondition = "any",
        CooldownMs = 0,
        Actions = { Retain([cameraA]) },
      });
      Assert.Equal(EventSubscriptionAvailability.SiteOnly, unsupportedKind.ExecutionScope);
      Assert.Equal("not_locally_matchable", unsupportedKind.ExecutionDetail);

      // The legacy layout runs everything on the Site; the same subscription says so plainly.
      var legacy = await legacyStorage.GetAsync(localSensor.Id, default);
      Assert.Equal(EventSubscriptionAvailability.SiteOnly, legacy!.ExecutionScope);
      Assert.Equal("legacy_deployment", legacy.ExecutionDetail);

      // Moving the camera re-evaluates the mark on the very next read.
      await using (var move = source.CreateCommand(
        "UPDATE camera_setup SET server_id = $2 WHERE camera_id = $1::uuid;"))
      {
        move.Parameters.AddWithValue(cameraA);
        move.Parameters.AddWithValue(nodeB);
        await move.ExecuteNonQueryAsync();
      }
      var moved = await storage.GetAsync(localSensor.Id, default);
      Assert.Equal(EventSubscriptionAvailability.Local, moved!.ExecutionScope);
      Assert.Equal($"node:{nodeB}", moved.ExecutionDetail);
    }
    finally
    {
      foreach (var id in savedIds)
        await storage.RemoveAsync(id, default);
      await CameraFixtures.DeleteCameraAsync(source, cameraA);
      await CameraFixtures.DeleteCameraAsync(source, cameraB);
    }
  }

  private static EventSubscription Subscription(string id, string cameraId) => new()
  {
    Id = id,
    Name = "demo-sensor-recording",
    Enabled = true,
    EventName = "sensor",
    SourceFilter = "{\"camera_ids\":[\"" + cameraId + "\"],\"props\":{\"contact\":\"closed\"}}",
    ArmedCondition = "any",
    CooldownMs = 500,
    Actions =
    {
      new SubscriptionAction
      {
        Position = 0,
        Kind = "retain_recording",
        Params = "{\"cameras\":[\"" + cameraId + "\"],\"timeout_seconds\":30}",
      },
    },
  };
}
