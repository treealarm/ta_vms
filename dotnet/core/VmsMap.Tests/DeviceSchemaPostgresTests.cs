using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Adapter;
using VmsMap.Db;
using Xunit;

namespace VmsMap.Tests;

// The map's half of the device platform: the generation the catalog stamps, the features a device
// reports, and the states every device understands. The migration is the contract; the model is
// only a view of it. Every test starts from the shared scratch database, so it joins the collection
// that keeps those truncations off each other.
[Collection("postgis")]
public class DeviceSchemaPostgresTests
{
  private const string ObjectName = "generic device";
  private const string TelemetryFeature = "telemetry";
  private const string SecondFeature = "ptz";

  [Fact]
  public async Task TheMigrationAddsGenerationFeaturesAndTheSharedStates()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;

    var columns = await db.Database.SqlQueryRaw<string>(
      """
      SELECT column_name AS "Value"
      FROM information_schema.columns
      WHERE table_name = 'device_node'
      """).ToListAsync();
    Assert.Contains("generation", columns);

    var tables = await db.Database.SqlQueryRaw<string>(
      """
      SELECT table_name AS "Value"
      FROM information_schema.tables
      WHERE table_schema = 'public'
      """).ToListAsync();
    Assert.Contains("device_feature", tables);

    var states = await db.ObjectStateDescriptions.AsNoTracking()
      .Where(d => d.state == DeviceStateDictionary.Unknown
                  || d.state == DeviceStateDictionary.Offline
                  || d.state == DeviceStateDictionary.Disabled)
      .Select(d => d.state)
      .ToListAsync();
    Assert.Equal(
      new[] { DeviceStateDictionary.Disabled, DeviceStateDictionary.Offline, DeviceStateDictionary.Unknown }
        .OrderBy(s => s),
      states.OrderBy(s => s));
  }

  [Fact]
  public async Task AFeatureRowGoesWithItsNode()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var nodeId = Guid.NewGuid();

    await db.Database.ExecuteSqlInterpolatedAsync($"""
      INSERT INTO objects (id, name) VALUES ({nodeId}, {ObjectName});
      """);

    var features = new DeviceFeatureStore(db);
    await features.ReplaceAsync(nodeId.ToString(), [TelemetryFeature, SecondFeature], default);

    Assert.Equal(
      new[] { SecondFeature, TelemetryFeature },
      await features.ListAsync(nodeId.ToString(), default));

    await features.ReplaceAsync(nodeId.ToString(), [TelemetryFeature], default);
    Assert.Equal(
      [TelemetryFeature],
      await features.ListAsync(nodeId.ToString(), default));

    await db.Database.ExecuteSqlInterpolatedAsync(
      $"DELETE FROM objects WHERE id = {nodeId};");
    Assert.Empty(await features.ListAsync(nodeId.ToString(), default));
  }
}
