using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VmsIntegration.Manifest;

// JSON is the wire format. YAML is an authoring convenience owned by the SDK, so this project
// never needs a YAML dependency: by the time a manifest reaches VmsCfg it is either JSON or a
// rejected request.
//
// Serialisation is strict in both directions: an unknown key inside the declared api_version is a
// typo, not a new capability, so it is refused instead of ignored. Identifiers a manifest carries
// as data (capability and extension ids) are deliberately exempt — an adapter newer than this
// Core may declare them, and the Core keeps the declaration without acting on it.
public static class ManifestParser
{
  private static readonly JsonSerializerOptions ReadOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowTrailingCommas = false,
    ReadCommentHandling = JsonCommentHandling.Disallow,
  };

  private static readonly JsonSerializerOptions CanonicalOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  public static ManifestDocument Parse(string json)
  {
    if (!TryParse(json, out var document, out var errors))
    {
      throw new ManifestValidationException(errors);
    }

    return document!;
  }

  public static bool TryParse(
    string json,
    out ManifestDocument? document,
    out IReadOnlyList<ManifestError> errors)
  {
    document = null;
    errors = [];

    if (Encoding.UTF8.GetByteCount(json) > ManifestLimits.MaxManifestBytes)
    {
      errors = [new ManifestError(
        string.Empty,
        "limit",
        $"manifest exceeds {ManifestLimits.MaxManifestBytes} bytes")];
      return false;
    }

    // System.Text.Json silently keeps the last of two equal property names. For a schema whose
    // whole point is that a typo is refused, a repeated key is a mistake the author has to see.
    if (TryFindDuplicateKey(json, out var duplicate))
    {
      errors = [new ManifestError(
        string.Empty,
        "duplicate_key",
        $"property '{duplicate}' is declared twice")];
      return false;
    }

    ManifestDocument? parsed;
    try
    {
      parsed = JsonSerializer.Deserialize<ManifestDocument>(json, ReadOptions);
    }
    catch (JsonException ex)
    {
      errors = [new ManifestError(ex.Path ?? string.Empty, "invalid_json", ex.Message)];
      return false;
    }

    if (parsed is null)
    {
      errors = [new ManifestError(string.Empty, "invalid_json", "manifest must be a JSON object")];
      return false;
    }

    var invalid = NormalizeAndValidate(parsed);
    if (invalid.Count > 0)
    {
      errors = invalid;
      return false;
    }

    document = parsed;
    return true;
  }

  // YAML is deserialised straight into the model, so the same defaults and rules apply before it
  // becomes canonical JSON. Returns the validation errors; an empty list means the document is
  // usable and ToCanonicalJson may be called on it.
  public static IReadOnlyList<ManifestError> NormalizeAndValidate(ManifestDocument document)
  {
    Normalize(document);
    return ManifestValidator.Validate(document);
  }

  // The canonical form is the serialisation of the validated model, not the text that arrived:
  // a repeated registration then compares equal regardless of key order or spacing, and jsonb
  // would not preserve either anyway.
  public static string ToCanonicalJson(ManifestDocument document) =>
    JsonSerializer.Serialize(document, CanonicalOptions);

  // One pass over the tokens: every open object owns a set of names it has seen. Malformed JSON
  // is left to the deserializer, which turns it into the usual invalid_json error.
  private static bool TryFindDuplicateKey(string json, out string? duplicate)
  {
    duplicate = null;
    var reader = new Utf8JsonReader(
      Encoding.UTF8.GetBytes(json),
      new JsonReaderOptions
      {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
      });

    var openObjects = new Stack<HashSet<string>>();
    try
    {
      while (reader.Read())
      {
        switch (reader.TokenType)
        {
          case JsonTokenType.StartObject:
            openObjects.Push(new HashSet<string>(StringComparer.Ordinal));
            break;

          case JsonTokenType.EndObject:
            if (openObjects.Count > 0)
            {
              openObjects.Pop();
            }

            break;

          case JsonTokenType.PropertyName:
            if (openObjects.Count > 0)
            {
              var name = reader.GetString()!;
              if (!openObjects.Peek().Add(name))
              {
                duplicate = name;
                return true;
              }
            }

            break;
        }
      }
    }
    catch (JsonException)
    {
      // Reported by the deserializer instead.
    }

    return false;
  }

  // Nulls are the one thing the serializer cannot default for us: an explicit `null` replaces an
  // initialiser. Filling them here keeps validation free of null checks on containers, while the
  // validator still reports a null object inside a list as a required member.
  private static void Normalize(ManifestDocument document)
  {
    document.Integration ??= new ManifestIntegration();
    document.Integration.Instance ??= new ManifestInstance();
    document.Integration.Instance.Config ??= [];
    document.Kinds ??= [];

    foreach (var field in document.Integration.Instance.Config)
    {
      if (field is not null)
      {
        field.EnumValues ??= [];
      }
    }

    foreach (var kind in document.Kinds)
    {
      if (kind is null)
      {
        continue;
      }

      kind.Identity ??= new ManifestIdentity();
      kind.Identity.Fields ??= [];
      kind.Config ??= [];
      kind.Features ??= [];
      kind.Capabilities ??= [];
      kind.Extensions ??= [];
      kind.States ??= [];
      kind.ObjectTypes ??= [];
      kind.Commands ??= [];
      kind.Map ??= new ManifestMap();

      foreach (var field in kind.Config)
      {
        if (field is not null)
        {
          field.EnumValues ??= [];
        }
      }

      foreach (var command in kind.Commands)
      {
        if (command is null)
        {
          continue;
        }

        command.Params ??= [];
        foreach (var param in command.Params)
        {
          if (param is not null)
          {
            param.EnumValues ??= [];
          }
        }
      }
    }
  }
}
