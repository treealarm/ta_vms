using System.Text.Json;
using System.Text.Json.Nodes;

namespace VmsIntegration.Manifest;

// A deterministic text form of a configuration object: object keys are sorted recursively,
// arrays keep their order. Two configurations that mean the same thing compare equal, which is
// what `config_revision` and the no-op check need; jsonb and the wire format guarantee neither
// key order nor a single spelling of a number.
public static class JsonCanonicalizer
{
  private static readonly JsonSerializerOptions Options = new()
  {
    WriteIndented = false,
  };

  public static string Canonicalize(JsonNode? node) =>
    JsonSerializer.Serialize(Sort(node), Options);

  private static JsonNode? Sort(JsonNode? node) => node switch
  {
    null => null,
    JsonObject obj => SortObject(obj),
    JsonArray array => SortArray(array),
    _ => node.DeepClone(),
  };

  private static JsonObject SortObject(JsonObject source)
  {
    var sorted = new JsonObject();
    foreach (var (name, value) in source.OrderBy(p => p.Key, StringComparer.Ordinal))
    {
      sorted[name] = Sort(value);
    }

    return sorted;
  }

  private static JsonArray SortArray(JsonArray source)
  {
    var sorted = new JsonArray();
    foreach (var item in source)
    {
      sorted.Add(Sort(item));
    }

    return sorted;
  }
}
