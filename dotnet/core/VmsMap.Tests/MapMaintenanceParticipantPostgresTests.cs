using System;
using System.Linq;
using System.Threading.Tasks;
using Npgsql;
using VmsDb;
using VmsMap.Clients;
using Xunit;

namespace VmsMap.Tests;

/// <summary>
/// The participant table in the map's own database. Enabled by VMS_MAP_TEST_DSN, like the other
/// Postgres tests; skipped otherwise.
/// </summary>
public sealed class MapMaintenanceParticipantPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_MAP_TEST_DSN");
  private static readonly DateTime Now = DateTime.UtcNow;

  [Fact]
  public async Task Participants_register_heartbeat_drain_and_expire_by_their_lease()
  {
    if (string.IsNullOrWhiteSpace(Dsn)) return;
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsMapTest", AppContext.BaseDirectory, "7743512881")
        .MigrateAsync();
    }
    await using var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    var store = new PostgresMapBarrierParticipantStore(source);
    var alive = Guid.NewGuid();
    var dead = Guid.NewGuid();
    try
    {
      await store.RegisterAsync(alive, "host:1", Now.AddSeconds(10), 0, 0, default);
      await store.RegisterAsync(dead, "host:2", Now.AddSeconds(2), 0, 0, default);
      Assert.True(await store.HeartbeatAsync(alive, Now.AddSeconds(20), default));

      await store.MarkDrainedAsync(alive, 5, default);
      var live = await store.GetLiveAsync(Now.AddSeconds(1), default);
      Assert.Contains(live, p => p.InstanceId == alive && p.DrainedVersion == 5);
      Assert.Contains(live, p => p.InstanceId == dead);

      // The dead replica's lease runs out and it no longer holds the barrier.
      live = await store.GetLiveAsync(Now.AddSeconds(3), default);
      Assert.DoesNotContain(live, p => p.InstanceId == dead);
      Assert.Contains(live, p => p.InstanceId == alive);
      Assert.False(await store.HeartbeatAsync(dead, Now.AddSeconds(30), default));
    }
    finally
    {
      await store.RemoveAsync(alive, default);
      await store.RemoveAsync(dead, default);
    }
    var after = await store.GetLiveAsync(Now.AddSeconds(1), default);
    Assert.DoesNotContain(after, p => p.InstanceId == alive || p.InstanceId == dead);
  }

  [Fact]
  public async Task A_violation_is_recorded_for_the_barrier_version_that_overlapped_startup()
  {
    if (string.IsNullOrWhiteSpace(Dsn)) return;
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsMapTest", AppContext.BaseDirectory, "7743512881")
        .MigrateAsync();
    }
    await using var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    var store = new PostgresMapBarrierParticipantStore(source);
    var replica = Guid.NewGuid();
    try
    {
      await store.RegisterAsync(replica, "host:3", Now.AddSeconds(30), 0, 9, default);
      var live = await store.GetLiveAsync(Now, default);
      var row = Assert.Single(live, p => p.InstanceId == replica);
      Assert.Equal(9, row.ViolationVersion);
    }
    finally
    {
      await store.RemoveAsync(replica, default);
    }
  }
}
