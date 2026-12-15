using System.Text.Json.Nodes;

namespace VmsIntegration.Contracts;

/// <summary>The configuration of the instance this process is, as VmsCfg holds it.</summary>
/// <remarks>
/// The values arrive with the manifest's defaults already applied, so an optional field with a
/// default is always present. <see cref="Found"/> is false for a process started outside the
/// deployment's definitions: it then reads its own environment, which is a deliberate choice and
/// not a fallback — the adapter must not silently invent a value.
/// </remarks>
public sealed class IntegrationInstanceConfig
{
  internal IntegrationInstanceConfig(bool found, JsonObject values)
  {
    Found = found;
    Values = values;
  }

  public static IntegrationInstanceConfig Missing { get; } = new(false, new JsonObject());

  public bool Found { get; }

  public JsonObject Values { get; }

  /// <summary>The string value, or null when the manifest declares the field as optional and unset.</summary>
  public string? GetString(string name) =>
    Values[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

  /// <summary>The integer value; a declared required field is guaranteed by VmsCfg's validation.</summary>
  public long GetInteger(string name) =>
    Values[name] is JsonValue value && value.TryGetValue<long>(out var number)
      ? number
      : throw new InvalidOperationException(
        $"instance configuration has no integer '{name}'");
}
