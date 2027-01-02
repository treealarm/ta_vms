using System.Text.Json;
using System.Text.Json.Serialization;

namespace VmsJournal;

/// <summary>The journal event names a Node can evaluate from its own device facts.</summary>
public static class LocalReactionEvents
{
  public const string Sensor = "sensor";
  public const string DeviceState = "device_state";
}

public static class LocalReactionScopes
{
  /// <summary>The whole subscription runs in the Node's local rule handler.</summary>
  public const string Local = "local";

  /// <summary>The subscription runs on the Site only: it names a relay, a map action or a foreign camera.</summary>
  public const string SiteOnly = "site_only";
}

/// <summary>
/// One subscription compiled by VmsCfg into a Node's config artifact (plan 47e §3.2): only
/// subscriptions whose conditions and actions the Node evaluates on its own facts, with targets
/// on its own cameras. The selector matches the same event facts the Site router sees; the action
/// parameters are the stored retain_recording parameters.
/// </summary>
public sealed record LocalReaction
{
  [JsonPropertyName("subscription_id")] public string SubscriptionId { get; init; } = string.Empty;
  [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
  [JsonPropertyName("version")] public int Version { get; init; }
  [JsonPropertyName("event_name")] public string EventName { get; init; } = string.Empty;
  [JsonPropertyName("armed_condition")] public string ArmedCondition { get; init; } = "any";
  [JsonPropertyName("cooldown_ms")] public int CooldownMs { get; init; }
  [JsonPropertyName("selector")] public LocalReactionSelector Selector { get; init; } = new();
  [JsonPropertyName("actions")] public IReadOnlyList<LocalReactionAction> Actions { get; init; } = [];
  [JsonPropertyName("scope")] public string Scope { get; init; } = LocalReactionScopes.Local;
}

public sealed record LocalReactionSelector
{
  [JsonPropertyName("object_ids")] public IReadOnlyList<string> ObjectIds { get; init; } = [];
  [JsonPropertyName("camera_ids")] public IReadOnlyList<string> CameraIds { get; init; } = [];
  [JsonPropertyName("kinds")] public IReadOnlyList<string> Kinds { get; init; } = [];
  [JsonPropertyName("tokens")] public IReadOnlyList<string> Tokens { get; init; } = [];
  [JsonPropertyName("props")] public IReadOnlyDictionary<string, string> Props { get; init; } =
    new Dictionary<string, string>(StringComparer.Ordinal);
  [JsonPropertyName("min_confidence")] public double? MinConfidence { get; init; }
}

public sealed record LocalReactionAction
{
  [JsonPropertyName("position")] public int Position { get; init; }
  [JsonPropertyName("kind")] public string Kind { get; init; } = string.Empty;
  [JsonPropertyName("parameters")] public JsonElement Parameters { get; init; }
}

/// <summary>The stored subscription JSON shape, parsed in one place for the Site router and the Node compiler.</summary>
public static class SubscriptionJson
{
  public static LocalReactionSelector ParseSelector(string? json)
  {
    using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
    var root = document.RootElement;

    var props = new Dictionary<string, string>(StringComparer.Ordinal);
    double? minConfidence = null;

    if (root.TryGetProperty("props", out var propObject))
    {
      foreach (var property in propObject.EnumerateObject())
      {
        if (property.Name == "min_confidence" && property.Value.TryGetDouble(out var minimum))
        {
          minConfidence = minimum;
          continue;
        }

        props[property.Name] = property.Value.ValueKind == JsonValueKind.String
          ? property.Value.GetString()!
          : property.Value.GetRawText();
      }
    }

    return new LocalReactionSelector
    {
      ObjectIds = Strings(root, "object_ids"),
      CameraIds = Strings(root, "camera_ids"),
      Kinds = Strings(root, "kinds"),
      Tokens = Strings(root, "tokens"),
      Props = props,
      MinConfidence = minConfidence,
    };
  }

  /// <summary>Parses a stored JSON object; the returned element owns its bytes.</summary>
  public static JsonElement ParseObject(string? json, string fallback = "{}")
  {
    using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? fallback : json);
    return document.RootElement.Clone();
  }

  private static List<string> Strings(JsonElement root, string name) =>
    root.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
      ? array.EnumerateArray()
          .Where(x => x.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(x.GetString()))
          .Select(x => x.GetString()!)
          .ToList()
      : [];
}

/// <summary>The action template placeholders, expanded identically on Site and on a Node.</summary>
public static class SubscriptionTemplates
{
  public const string DefaultRetentionEventId = "subscription:{subscription_id}:{source_object_id}";

  private static readonly System.Text.RegularExpressions.Regex Placeholder =
    new(@"\{([a-z_]+)\}", System.Text.RegularExpressions.RegexOptions.Compiled);

  public static string Expand(
    string? template, string subscriptionId, string sourceObjectId, string? cameraId) =>
    template is null
      ? string.Empty
      : Placeholder.Replace(template, match => match.Groups[1].Value switch
      {
        "subscription_id" => subscriptionId,
        "source_object_id" => sourceObjectId,
        "camera_id" => cameraId ?? string.Empty,
        _ => match.Value,
      });
}

public static class LocalReactionsCodec
{
  public static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    PropertyNameCaseInsensitive = true,
    WriteIndented = false,
  };

  public static string Serialize(IReadOnlyList<LocalReaction> reactions) =>
    JsonSerializer.Serialize(reactions, Json);

  public static IReadOnlyList<LocalReaction> Deserialize(string? json)
  {
    if (string.IsNullOrWhiteSpace(json))
      return [];
    return JsonSerializer.Deserialize<List<LocalReaction>>(json, Json) ?? [];
  }

  public static IReadOnlyList<LocalReaction> Deserialize(byte[] payload) =>
    JsonSerializer.Deserialize<List<LocalReaction>>(payload, Json) ?? [];
}
