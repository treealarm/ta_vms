using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.Domain.Arming;

namespace VmsMap.Tests;

// The operator and the sweep write the same arming row. The sweep restores the mode a timed
// exclusion was hiding; an operator who extends or changes the exclusion in the same moment must
// not have that decision overwritten by the expiry's stale read. The interleaving is forced: the
// expiry reads the row and stops, the operator writes and commits, then the expiry continues.
[Collection("postgis")]
public class ArmingBypassRacePostgresTests
{
  private const string NodeName = "room";
  private const string AdminActor = "admin";
  private const string OperatorActor = "operator";
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

  private sealed class MutableClock(DateTime utcNow) : TimeProvider
  {
    public DateTime UtcNow { get; set; } = utcNow;

    public override DateTimeOffset GetUtcNow() => new(UtcNow, TimeSpan.Zero);
  }

  private static async Task<string> SpaceAsync(VmsMapDbContext db, MapDb map)
  {
    var node = new BaseMarkerDTO { id = Guid.NewGuid().ToString(), name = NodeName };
    await map.UpdateHierarchyAsync([node]);
    db.Spaces.Add(new DBSpace { object_id = Guid.Parse(node.id!), kind = SpaceKinds.Map });
    await db.SaveChangesAsync();
    return node.id!;
  }

  [Fact]
  public async Task AnOperatorExtensionIsNotOverwrittenByTheExpiryThatReadTheOldRow()
  {
    await using var race = await MapRace.OpenAsync(fresh: true);
    if (race is null)
      return;

    var start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    var clock = new MutableClock(start);
    var first = TestWiring.NodeArming(race.First, new MapDb(race.First), clock: clock);
    var second = TestWiring.NodeArming(race.Second, new MapDb(race.Second), clock: clock);

    var nodeId = await SpaceAsync(race.First, new MapDb(race.First));

    // An armed room is disarmed until a deadline; the mode to restore afterwards is `armed`.
    await first.SetAsync(nodeId, ArmMode.Armed, AdminActor, CancellationToken.None);
    var firstDeadline = start.AddHours(1);
    await first.SetAsync(nodeId, ArmMode.Disarmed, AdminActor, CancellationToken.None, firstDeadline);

    // The deadline passes; the sweep and the operator act in the same moment.
    clock.UtcNow = start.AddHours(2);
    var extendedDeadline = start.AddHours(3);

    race.StopAfter("expiry-read", sql =>
      sql.Contains("FROM object_arming", StringComparison.OrdinalIgnoreCase));

    var expiry = Task.Run(() => first.ExpireBypassAsync(nodeId, CancellationToken.None));
    await race.ReachedAsync("expiry-read");

    // The operator extends the exclusion while the expiry holds its stale row.
    await second.SetAsync(
      nodeId, ArmMode.Disarmed, OperatorActor, CancellationToken.None, extendedDeadline);

    race.Release("expiry-read");
    await expiry.WaitAsync(Timeout);

    // The operator's decision is the last one made: the room is still disarmed until the extended
    // deadline, and the mode to restore is still `armed`.
    var row = await race.First.ObjectArming.AsNoTracking()
      .SingleAsync(a => a.object_id == Guid.Parse(nodeId));
    Assert.False(row.armed);
    Assert.Equal(extendedDeadline, row.bypass_until);
    Assert.Equal(ArmMode.Armed, row.restore_mode);
  }
}
