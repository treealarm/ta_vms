using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Tests;

// The journal's text search is PostgreSQL's ILIKE over the trigram indexes; the InMemory provider
// cannot translate it, so the semantics live here. Enabled by VMS_MAP_TEST_DSN, like the other
// Postgres tests: without it every test returns.
[Collection("postgis")]
public class EventSearchPostgresTests
{
  private const string CameraNodeName = "camera";
  private const string AlarmEventName = "alarm";
  private const string SensorEventName = "sensor";
  private const string FrontDoor = "Front Door";
  private const string Motion = "Motion";
  private const string Closed = "closed";

  private static async Task<(MapPostgres.Connection Connection, EventsService Events)?> OpenAsync(
    params (string Name, string? Param0, string? Param1)[] rows)
  {
    var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
    {
      return null;
    }

    var node = Guid.NewGuid();
    connection.Db.Markers.Add(new DBMarker { id = node, name = CameraNodeName });
    await connection.Db.SaveChangesAsync();

    var events = new EventsService(connection.Db, new MapDb(connection.Db));
    await events.InsertManyAsync(rows.Select((row, index) => new EventDTO
    {
      id = Guid.NewGuid().ToString(),
      object_id = node.ToString(),
      event_name = row.Name,
      timestamp = DateTime.UtcNow.AddSeconds(-index),
      param0 = row.Param0,
      param1 = row.Param1,
    }).ToList());

    return (connection, events);
  }

  // The service has no unscoped overload: these tests are about the SQL text search, so they
  // name NodeScope.All deliberately.
  private static Task<EventPage> AllEvents(EventsService events, SearchEventFilterDTO filter) =>
    events.GetEventsPageAsync(filter, NodeScope.All, default);

  private static async Task<List<string?>> EventNames(EventsService events, string search) =>
    (await AllEvents(events, new SearchEventFilterDTO { search = search }))
      .Events.Select(e => e.event_name)
      .ToList();

  private static async Task<List<string?>> Param0Values(EventsService events, string search) =>
    (await AllEvents(events, new SearchEventFilterDTO { search = search }))
      .Events.Select(e => e.param0)
      .ToList();

  [Fact]
  public async Task EventSearchIsACaseInsensitiveSubstringOfTheNameOrEitherParam()
  {
    var open = await OpenAsync(
      (AlarmEventName, FrontDoor, Motion),
      (SensorEventName, Closed, FrontDoor));
    if (open is null)
    {
      return;
    }

    var (connection, events) = open.Value;
    await using var _ = connection;

    Assert.Equal(new[] { AlarmEventName }, await EventNames(events, "aLArM"));
    Assert.Equal(new[] { AlarmEventName }, await EventNames(events, "motion"));
    Assert.Equal(2, (await AllEvents(events, new SearchEventFilterDTO
    {
      search = "front",
    })).Events.Count);
    Assert.Equal(2, (await AllEvents(events, new SearchEventFilterDTO
    {
      search = "oor",
    })).Events.Count);
  }

  [Fact]
  public async Task EventSearchTreatsLikeMetacharactersLiterally()
  {
    var open = await OpenAsync(
      (SensorEventName, "100%", null),
      (SensorEventName, "100x", null),
      (SensorEventName, "a_b", null),
      (SensorEventName, "axb", null),
      (SensorEventName, @"a\b", null));
    if (open is null)
    {
      return;
    }

    var (connection, events) = open.Value;
    await using var _ = connection;

    // Each search is three code points: the journal rejects shorter non-empty text.
    Assert.Equal(new[] { "100%" }, await Param0Values(events, "00%"));
    Assert.Equal(new[] { "a_b" }, await Param0Values(events, "a_b"));
    Assert.Equal(new[] { @"a\b" }, await Param0Values(events, @"a\b"));
  }

  [Fact]
  public async Task EventSearchKeepsRowsWhoseOtherParamIsNull()
  {
    var open = await OpenAsync(
      (SensorEventName, null, Motion),
      (SensorEventName, null, null));
    if (open is null)
    {
      return;
    }

    var (connection, events) = open.Value;
    await using var _ = connection;

    var only = Assert.Single(
      (await AllEvents(events, new SearchEventFilterDTO { search = Motion })).Events);
    Assert.Equal(Motion, only.param1);
  }

  [Fact]
  public async Task EventSearchCombinesWithEventNames()
  {
    var open = await OpenAsync(
      (AlarmEventName, Motion, null),
      (SensorEventName, Motion, null));
    if (open is null)
    {
      return;
    }

    var (connection, events) = open.Value;
    await using var _ = connection;

    var only = Assert.Single((await AllEvents(events, new SearchEventFilterDTO
    {
      event_names = [AlarmEventName],
      search = Motion,
    })).Events);
    Assert.Equal(AlarmEventName, only.event_name);
  }
}
