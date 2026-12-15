using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace VmsIntegration.Manifest;

// Validates a manifest-driven device's configuration against the field descriptors its kind
// declares. The callers are VmsCfg's write path and, later, the adapter SDK: the rules live here so
// both agree on what a stored configuration means.
//
// The stored form is the normalised object, not the text that arrived: absent optional fields take
// their declared default, integers are written in invariant decimal form, and unknown fields are
// refused. Typing and ranges are checked here; the adapter still validates meaning ("this address
// does not answer"), which is not a schema question.
public static class DeviceConfigValidator
{
  private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(100);

  public static bool TryNormalize(
    ManifestKind kind,
    JsonObject? input,
    out JsonObject normalized,
    out IReadOnlyList<ManifestError> errors)
  {
    ArgumentNullException.ThrowIfNull(kind);
    return TryNormalize(kind.Config, $"kind '{kind.Kind}'", input, out normalized, out errors);
  }

  // The same rules serve a kind's configuration and an instance's: both are a declared field list
  // with the same types and limits. owner names the schema in an unknown-field error.
  public static bool TryNormalize(
    IReadOnlyList<ManifestField> fields,
    string owner,
    JsonObject? input,
    out JsonObject normalized,
    out IReadOnlyList<ManifestError> errors)
  {
    ArgumentNullException.ThrowIfNull(fields);

    normalized = new JsonObject();
    var found = new List<ManifestError>();

    var declared = fields
      .Where(f => f is not null && !string.IsNullOrWhiteSpace(f.Name))
      .ToDictionary(f => f.Name!, StringComparer.Ordinal);

    if (input is not null)
    {
      foreach (var (name, _) in input)
      {
        if (!declared.ContainsKey(name))
        {
          found.Add(new ManifestError(name, "unknown_field",
            $"field '{name}' is not declared by {owner}"));
        }
      }
    }

    foreach (var field in fields)
    {
      if (field is null || string.IsNullOrWhiteSpace(field.Name))
      {
        continue;
      }

      JsonNode? value = null;
      var hasValue = input is not null
        && input.TryGetPropertyValue(field.Name, out value);
      if (!hasValue)
      {
        // A declared default satisfies required: the field always has a value. Without one, the
        // caller must supply it.
        if (!string.IsNullOrEmpty(field.DefaultValue))
        {
          if (!TryParseValue(field, field.DefaultValue, out var defaultValue, out var error))
          {
            found.Add(error);
            continue;
          }

          normalized[field.Name] = defaultValue;
          continue;
        }

        if (field.Required)
        {
          found.Add(new ManifestError(field.Name, "required",
            $"field '{field.Name}' is required"));
        }

        continue;
      }

      if (!TryValidateJson(field, value, out var error2))
      {
        found.Add(error2);
        continue;
      }

      normalized[field.Name] = NormalizeValue(field, value);
    }

    errors = found;
    return found.Count == 0;
  }

  private static bool TryValidateJson(
    ManifestField field,
    JsonNode? value,
    out ManifestError error)
  {
    error = new ManifestError(field.Name!, "type", $"field '{field.Name}' has the wrong type");

    if (value is null)
    {
      error = new ManifestError(field.Name!, "type", $"field '{field.Name}' must not be null");
      return false;
    }

    switch (field.Type)
    {
      case "string":
        if (value is not JsonValue stringValue || !stringValue.TryGetValue<string>(out var text))
        {
          error = new ManifestError(field.Name!, "type", $"field '{field.Name}' must be a string");
          return false;
        }

        if (field.Pattern is not null && !Matches(text, field.Pattern))
        {
          error = new ManifestError(field.Name!, "pattern",
            $"field '{field.Name}' does not match the declared pattern");
          return false;
        }

        return true;

      case "integer":
        if (!TryReadInteger(value, out var integer))
        {
          error = new ManifestError(field.Name!, "type", $"field '{field.Name}' must be an integer");
          return false;
        }

        if (field.Min is not null && integer < long.Parse(field.Min, CultureInfo.InvariantCulture))
        {
          error = new ManifestError(field.Name!, "range",
            $"field '{field.Name}' must be at least {field.Min}");
          return false;
        }

        if (field.Max is not null && integer > long.Parse(field.Max, CultureInfo.InvariantCulture))
        {
          error = new ManifestError(field.Name!, "range",
            $"field '{field.Name}' must be at most {field.Max}");
          return false;
        }

        return true;

      case "boolean":
        if (value is not JsonValue boolValue || !boolValue.TryGetValue<bool>(out _))
        {
          error = new ManifestError(field.Name!, "type", $"field '{field.Name}' must be a boolean");
          return false;
        }

        return true;

      case "enum":
        if (value is not JsonValue enumValue || !enumValue.TryGetValue<string>(out var member)
            || !field.EnumValues.Contains(member, StringComparer.Ordinal))
        {
          error = new ManifestError(field.Name!, "enum",
            $"field '{field.Name}' must be one of: {string.Join(", ", field.EnumValues)}");
          return false;
        }

        return true;

      default:
        error = new ManifestError(field.Name!, "type",
          $"field '{field.Name}' has an unsupported type '{field.Type}'");
        return false;
    }
  }

  private static bool TryParseValue(
    ManifestField field,
    string text,
    out JsonNode? value,
    out ManifestError error)
  {
    value = null;
    error = new ManifestError(field.Name!, "default", $"the default of '{field.Name}' is invalid");

    switch (field.Type)
    {
      case "string":
        if (field.Pattern is not null && !Matches(text, field.Pattern))
        {
          return false;
        }

        value = JsonValue.Create(text);
        return true;

      case "integer":
        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
        {
          return false;
        }

        if (field.Min is not null && integer < long.Parse(field.Min, CultureInfo.InvariantCulture))
        {
          return false;
        }

        if (field.Max is not null && integer > long.Parse(field.Max, CultureInfo.InvariantCulture))
        {
          return false;
        }

        value = JsonValue.Create(integer);
        return true;

      case "boolean":
        if (!bool.TryParse(text, out var boolean))
        {
          return false;
        }

        value = JsonValue.Create(boolean);
        return true;

      case "enum":
        if (!field.EnumValues.Contains(text, StringComparer.Ordinal))
        {
          return false;
        }

        value = JsonValue.Create(text);
        return true;

      default:
        return false;
    }
  }

  private static JsonNode? NormalizeValue(ManifestField field, JsonNode? value)
  {
    if (field.Type == "integer" && TryReadInteger(value, out var integer))
    {
      // One spelling of a number in storage, so comparing two configurations is a text compare.
      return JsonValue.Create(integer);
    }

    return value?.DeepClone();
  }

  private static bool TryReadInteger(JsonNode? value, out long integer)
  {
    integer = 0;
    if (value is not JsonValue jsonValue)
    {
      return false;
    }

    if (jsonValue.TryGetValue<long>(out integer))
    {
      return true;
    }

    if (jsonValue.TryGetValue<int>(out var intValue))
    {
      integer = intValue;
      return true;
    }

    if (jsonValue.TryGetValue<decimal>(out var decimalValue)
        && Math.Floor(decimalValue) == decimalValue
        && decimalValue >= long.MinValue
        && decimalValue <= long.MaxValue)
    {
      integer = (long)decimalValue;
      return true;
    }

    if (jsonValue.TryGetValue<double>(out var number)
        && Math.Floor(number) == number
        && number >= long.MinValue
        && number <= long.MaxValue)
    {
      integer = (long)number;
      return true;
    }

    return false;
  }

  private static bool Matches(string value, string pattern) =>
    Regex.IsMatch(value, $"\\A(?:{pattern})\\z",
      RegexOptions.CultureInvariant, PatternTimeout);
}
