using System.Text.Json.Nodes;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;

namespace web_srv;

// The manifest-driven configuration is a protobuf Struct on the wire and a plain JSON object in
// the browser. One conversion, so create, update and get cannot disagree about its shape.
public static class StructJson
{
  public static JsonObject ToJson(Struct? value) =>
    value is null
      ? new JsonObject()
      : JsonNode.Parse(JsonFormatter.Default.Format(value)) as JsonObject ?? new JsonObject();

  public static Struct ToStruct(JsonObject value) =>
    JsonParser.Default.Parse<Struct>(value.ToJsonString());
}
