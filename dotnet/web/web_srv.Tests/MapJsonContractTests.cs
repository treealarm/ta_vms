using System.Text.Json;
using Google.Protobuf;
using MapProto = Vms.Map;

namespace web_srv.Tests;

// The map controllers serve the proto JSON. A part's presence must reach the browser as an
// optional field — present only where a device part is — and the fault's source and reset reason
// must keep their wire names.
public class MapJsonContractTests
{
  [Fact]
  public void AMarkerCarriesThePartsPresence()
  {
    using var doc = JsonDocument.Parse(
      JsonFormatter.Default.Format(new MapProto.Marker { Id = "part", Present = false }));

    Assert.True(doc.RootElement.TryGetProperty("present", out var present));
    Assert.False(present.GetBoolean());
  }

  [Fact]
  public void ANodeWithoutAPartLeavesPresenceOut()
  {
    using var doc = JsonDocument.Parse(
      JsonFormatter.Default.Format(new MapProto.Marker { Id = "space" }));

    Assert.False(doc.RootElement.TryGetProperty("present", out _));
  }

  [Fact]
  public void AFigureCarriesThePartsPresence()
  {
    using var doc = JsonDocument.Parse(
      JsonFormatter.Default.Format(new MapProto.Figure { Id = "part", Present = false }));

    Assert.True(doc.RootElement.TryGetProperty("present", out var present));
    Assert.False(present.GetBoolean());
  }

  [Fact]
  public void AFigureWithoutAPartLeavesPresenceOut()
  {
    using var doc = JsonDocument.Parse(
      JsonFormatter.Default.Format(new MapProto.Figure { Id = "box" }));

    Assert.False(doc.RootElement.TryGetProperty("present", out _));
  }

  [Fact]
  public void ADiagramLeavesItsContentFieldsOutWhenTheyAreNotSet()
  {
    using var doc = JsonDocument.Parse(
      JsonFormatter.Default.Format(new MapProto.Diagram { Id = "diagram" }));

    Assert.False(doc.RootElement.TryGetProperty("dgrType", out _));
    Assert.False(doc.RootElement.TryGetProperty("fileId", out _));
  }

  [Fact]
  public void ADiagramKeepsAnEmptyContentFieldOnTheWire()
  {
    using var doc = JsonDocument.Parse(
      JsonFormatter.Default.Format(new MapProto.Diagram { Id = "diagram", DgrType = "", FileId = "" }));

    Assert.True(doc.RootElement.TryGetProperty("dgrType", out var type));
    Assert.Equal(string.Empty, type.GetString());
    Assert.True(doc.RootElement.TryGetProperty("fileId", out var file));
    Assert.Equal(string.Empty, file.GetString());
  }

  [Fact]
  public void AParsedDiagramTellsAnAbsentContentFieldFromAnEmptyOne()
  {
    var absent = JsonParser.Default.Parse<MapProto.Diagram>("{\"id\":\"diagram\"}");
    Assert.False(absent.HasDgrType);
    Assert.False(absent.HasFileId);

    // A copy's place leaves the diagram's type alone; an empty value is a request to clear it.
    var empty = JsonParser.Default.Parse<MapProto.Diagram>(
      "{\"id\":\"diagram\",\"dgrType\":\"\",\"fileId\":\"\"}");
    Assert.True(empty.HasDgrType);
    Assert.True(empty.HasFileId);
  }

  [Fact]
  public void AnEventListReportsHasMoreOnTheWire()
  {
    using var doc = JsonDocument.Parse(
      JsonFormatter.Default.Format(new MapProto.EventList { HasMore = true }));

    Assert.True(doc.RootElement.TryGetProperty("hasMore", out var hasMore));
    Assert.True(hasMore.GetBoolean());
  }

  [Fact]
  public void AnEventListWithoutMoreLeavesHasMoreOut()
  {
    using var doc = JsonDocument.Parse(
      JsonFormatter.Default.Format(new MapProto.EventList()));

    // The client reads an absent hasMore as false; the journal end is the default value.
    Assert.False(doc.RootElement.TryGetProperty("hasMore", out _));
  }

  [Fact]
  public void AContextStatePageCarriesItsCursorOnTheWire()
  {
    using var doc = JsonDocument.Parse(
      JsonFormatter.Default.Format(new MapProto.ContextStateList
      {
        HasMore = true,
        Next = new MapProto.StateCursor { AfterName = "door", AfterId = "id" },
      }));

    Assert.True(doc.RootElement.GetProperty("hasMore").GetBoolean());
    Assert.Equal("door", doc.RootElement.GetProperty("next").GetProperty("afterName").GetString());
    Assert.Equal("id", doc.RootElement.GetProperty("next").GetProperty("afterId").GetString());
  }

  [Fact]
  public void AContextStateRowCarriesTheNodeKindAndItsStates()
  {
    using var doc = JsonDocument.Parse(
      JsonFormatter.Default.Format(new MapProto.ContextStateRow
      {
        Id = "part",
        Name = "door",
        NodeKind = "part",
        States = { "SENSOR_OPEN" },
        Present = true,
      }));

    Assert.Equal("part", doc.RootElement.GetProperty("nodeKind").GetString());
    Assert.Equal("SENSOR_OPEN",
      doc.RootElement.GetProperty("states")[0].GetString());
    Assert.True(doc.RootElement.GetProperty("present").GetBoolean());
  }

  [Fact]
  public void CapabilitiesKeepTheirWireNames()
  {
    using var doc = JsonDocument.Parse(
      JsonFormatter.Default.Format(new MapProto.NodeCapabilities
      {
        CanLocate = true,
        Armable = false,
        CanViewLive = true,
        CanControl = true,
      }));

    Assert.True(doc.RootElement.GetProperty("canLocate").GetBoolean());
    Assert.True(doc.RootElement.GetProperty("canViewLive").GetBoolean());
    Assert.True(doc.RootElement.GetProperty("canControl").GetBoolean());
  }

  [Fact]
  public void TheOperatorAlarmRequestParsesTheContextFields()
  {
    var request = JsonParser.Default.Parse<MapProto.GetAlarmsRequest>(
      "{\"objectId\":\"node\",\"includeDescendants\":true,\"includeDevices\":true}");

    Assert.Equal("node", request.ObjectId);
    Assert.True(request.IncludeDescendants);
    Assert.True(request.IncludeDevices);
  }

  [Fact]
  public void AFaultKeepsItsSourceAndResetReasonOnTheWire()
  {
    using var doc = JsonDocument.Parse(
      JsonFormatter.Default.Format(new MapProto.Alarm
      {
        Source = "fault",
        CloseReason = "reset",
      }));

    Assert.Equal("fault", doc.RootElement.GetProperty("source").GetString());
    Assert.Equal("reset", doc.RootElement.GetProperty("closeReason").GetString());
  }
}
