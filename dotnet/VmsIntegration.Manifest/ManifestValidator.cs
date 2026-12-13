using System.Globalization;
using System.Text.RegularExpressions;

namespace VmsIntegration.Manifest;

// Schema rules that need no database and no other integration: a manifest is either internally
// consistent or it is refused. Cross-record checks (a state code already declared by another
// integration with a different class) belong to VmsCfg's registry, which is the only place that
// can see the other rows.
public static class ManifestValidator
{
  private static readonly Regex IdentifierPattern =
    new(@"\A[a-z][a-z0-9_]*\z", RegexOptions.CultureInvariant);

  private static readonly Regex TitleKeyPattern =
    new(@"\A[A-Za-z][A-Za-z0-9_.]*\z", RegexOptions.CultureInvariant);

  private static readonly Regex IconPattern =
    new(@"\A[a-z][a-z0-9_-]*\z", RegexOptions.CultureInvariant);

  private static readonly Regex ExtensionIdPattern =
    new(@"\A[a-z][a-z0-9_.]*\z", RegexOptions.CultureInvariant);

  private static readonly Regex StateCodePattern =
    new(@"\A[A-Z][A-Z0-9_]*\z", RegexOptions.CultureInvariant);

  private static readonly Regex IntegerTextPattern =
    new(@"\A-?[0-9]+\z", RegexOptions.CultureInvariant);

  private static readonly HashSet<string> FieldTypes =
    new(["string", "integer", "boolean", "enum"], StringComparer.Ordinal);

  private static readonly HashSet<string> StateClasses =
    new(["normal", "info", "warning", "alarm"], StringComparer.Ordinal);

  // States the Core owns: an adapter must not redefine their meaning.
  private static readonly HashSet<string> CoreStates =
    new(["UNKNOWN", "CONNECTED", "DISCONNECTED", "OFFLINE", "DISABLED"], StringComparer.Ordinal);

  private static readonly HashSet<string> ConnectionLossStates =
    new(["DISCONNECTED", "OFFLINE"], StringComparer.Ordinal);

  public static IReadOnlyList<ManifestError> Validate(ManifestDocument document)
  {
    var errors = new List<ManifestError>();
    ValidateIntegration(document.Integration, errors);

    var kinds = document.Kinds ?? [];
    if (kinds.Count is < 1 or > ManifestLimits.MaxKindsPerIntegration)
    {
      Add(errors, "kinds", "limit",
        $"an integration declares 1..{ManifestLimits.MaxKindsPerIntegration} kinds, got {kinds.Count}");
    }

    var seenKinds = new HashSet<string>(StringComparer.Ordinal);
    var stateClasses = new Dictionary<string, StateDeclaration>(StringComparer.Ordinal);

    for (var i = 0; i < kinds.Count; i++)
    {
      var path = $"kinds[{i}]";
      var kind = kinds[i];
      if (kind is null)
      {
        Add(errors, path, "required", "kind must be an object");
        continue;
      }

      ValidateKind(kind, path, seenKinds, stateClasses, errors);
    }

    return errors;
  }

  private static void ValidateIntegration(ManifestIntegration? integration, List<ManifestError> errors)
  {
    integration ??= new ManifestIntegration();

    if (string.IsNullOrEmpty(integration.Id))
    {
      Add(errors, "integration.id", "required", "integration.id is required");
    }
    else if (!IdentifierPattern.IsMatch(integration.Id))
    {
      Add(errors, "integration.id", "format",
        "integration.id must match [a-z][a-z0-9_]*");
    }

    if (integration.ApiVersion != ManifestLimits.SupportedApiVersion)
    {
      Add(errors, "integration.api_version", "unsupported",
        $"api_version {integration.ApiVersion} is not supported; this Core serves " +
        $"{ManifestLimits.SupportedApiVersion}");
    }

    if (!string.IsNullOrEmpty(integration.TitleKey)
        && !TitleKeyPattern.IsMatch(integration.TitleKey))
    {
      Add(errors, "integration.title_key", "format",
        "title_key must match [A-Za-z][A-Za-z0-9_.]*");
    }

    ValidateFields(
      integration.Instance?.Config,
      "integration.instance.config",
      ManifestLimits.MaxInstanceFieldsPerIntegration,
      errors);
  }

  private static void ValidateKind(
    ManifestKind kind,
    string path,
    HashSet<string> seenKinds,
    Dictionary<string, StateDeclaration> stateClasses,
    List<ManifestError> errors)
  {
    if (string.IsNullOrEmpty(kind.Kind))
    {
      Add(errors, $"{path}.kind", "required", "kind is required");
    }
    else if (!IdentifierPattern.IsMatch(kind.Kind))
    {
      Add(errors, $"{path}.kind", "format", "kind must match [a-z][a-z0-9_]*");
    }
    else if (!seenKinds.Add(kind.Kind))
    {
      Add(errors, $"{path}.kind", "duplicate", $"kind '{kind.Kind}' is declared twice");
    }

    if (string.IsNullOrEmpty(kind.TitleKey))
    {
      Add(errors, $"{path}.title_key", "required", "title_key is required");
    }
    else if (!TitleKeyPattern.IsMatch(kind.TitleKey))
    {
      Add(errors, $"{path}.title_key", "format",
        "title_key must match [A-Za-z][A-Za-z0-9_.]*");
    }

    if (!string.IsNullOrEmpty(kind.Icon) && !IconPattern.IsMatch(kind.Icon))
    {
      Add(errors, $"{path}.icon", "format", "icon must match [a-z][a-z0-9_-]*");
    }

    if (kind.Container is not ("root" or "server"))
    {
      Add(errors, $"{path}.container", "unknown_value", "container must be root or server");
    }

    if (kind.ConfigStorage is not ("generic" or "typed"))
    {
      Add(errors, $"{path}.config_storage", "unknown_value",
        "config_storage must be generic or typed");
    }

    if (kind.ConfigSchemaVersion <= 0)
    {
      Add(errors, $"{path}.config_schema_version", "range",
        "config_schema_version must be positive");
    }

    if (string.IsNullOrEmpty(kind.ConnectionLossState))
    {
      Add(errors, $"{path}.connection_loss_state", "required",
        "connection_loss_state is required");
    }
    else if (!ConnectionLossStates.Contains(kind.ConnectionLossState))
    {
      Add(errors, $"{path}.connection_loss_state", "unknown_value",
        "connection_loss_state must be DISCONNECTED or OFFLINE");
    }

    ValidateIdentity(kind.Identity, $"{path}.identity", errors);
    ValidateFields(kind.Config, $"{path}.config", ManifestLimits.MaxFieldsPerKind, errors);
    ValidateFeatures(kind.Features, $"{path}.features", errors);
    ValidateCapabilities(kind.Capabilities, $"{path}.capabilities", errors);
    ValidateExtensions(kind.Extensions, $"{path}.extensions", errors);
    ValidateStates(kind.States, path, stateClasses, errors);
    ValidateObjectTypes(kind.ObjectTypes, $"{path}.object_types", errors);
    ValidateCommands(kind.Commands, $"{path}.commands", errors);

    // A typed kind keeps its fields outside the generic JSON document, so a schema list would be
    // dead weight; and only a kind the Core owns may take that path, because nobody else has the
    // typed storage to write into.
    if (kind.ConfigStorage == "typed")
    {
      if (kind.Kind != "camera")
      {
        Add(errors, $"{path}.config_storage", "typed_not_owned",
          "config_storage 'typed' is allowed only for the core-owned camera kind");
      }

      if (kind.Config is { Count: > 0 })
      {
        Add(errors, $"{path}.config", "typed_config_not_empty",
          "a typed kind declares no config fields");
      }
    }
  }

  private static void ValidateIdentity(
    ManifestIdentity? identity,
    string path,
    List<ManifestError> errors)
  {
    identity ??= new ManifestIdentity();

    if (string.IsNullOrEmpty(identity.Rule))
    {
      Add(errors, $"{path}.rule", "required", "identity.rule is required");
      return;
    }

    switch (identity.Rule)
    {
      case "uuid5":
        if (string.IsNullOrEmpty(identity.Namespace))
        {
          Add(errors, $"{path}.namespace", "required", "uuid5 identity needs a namespace");
        }
        else if (!IdentifierPattern.IsMatch(identity.Namespace))
        {
          Add(errors, $"{path}.namespace", "format",
            "identity.namespace must match [a-z][a-z0-9_]*");
        }

        if (identity.Fields is not { Count: > 0 })
        {
          Add(errors, $"{path}.fields", "required", "uuid5 identity needs at least one field");
        }
        else
        {
          var seenFields = new HashSet<string>(StringComparer.Ordinal);
          foreach (var field in identity.Fields)
          {
            if (string.IsNullOrEmpty(field))
            {
              Add(errors, $"{path}.fields", "required",
                "identity field names must not be empty");
            }
            else if (!IdentifierPattern.IsMatch(field))
            {
              Add(errors, $"{path}.fields", "format",
                $"identity field '{field}' must match [a-z][a-z0-9_]*");
            }
            else if (!seenFields.Add(field))
            {
              Add(errors, $"{path}.fields", "duplicate",
                $"identity field '{field}' is declared twice");
            }
          }
        }

        break;

      case "caller":
      case "server":
        if (!string.IsNullOrEmpty(identity.Namespace))
        {
          Add(errors, $"{path}.namespace", "unknown_value",
            "namespace is only meaningful for uuid5 identity");
        }

        if (identity.Fields is { Count: > 0 })
        {
          Add(errors, $"{path}.fields", "unknown_value",
            "fields are only meaningful for uuid5 identity");
        }

        break;

      default:
        Add(errors, $"{path}.rule", "unknown_value",
          "identity.rule must be caller, server or uuid5");
        break;
    }
  }

  private static void ValidateFields(
    List<ManifestField>? fields,
    string path,
    int maxFields,
    List<ManifestError> errors)
  {
    fields ??= [];

    if (fields.Count > maxFields)
    {
      Add(errors, path, "limit", $"at most {maxFields} fields are allowed, got {fields.Count}");
    }

    var names = new HashSet<string>(StringComparer.Ordinal);
    for (var i = 0; i < fields.Count; i++)
    {
      ValidateField(fields[i], $"{path}[{i}]", names, errors);
    }
  }

  private static void ValidateField(
    ManifestField? field,
    string path,
    HashSet<string> names,
    List<ManifestError> errors)
  {
    if (field is null)
    {
      Add(errors, path, "required", "field must be an object");
      return;
    }

    if (string.IsNullOrEmpty(field.Name))
    {
      Add(errors, $"{path}.name", "required", "field name is required");
    }
    else if (!IdentifierPattern.IsMatch(field.Name))
    {
      Add(errors, $"{path}.name", "format", "field name must match [a-z][a-z0-9_]*");
    }
    else if (!names.Add(field.Name))
    {
      Add(errors, $"{path}.name", "duplicate", $"field '{field.Name}' is declared twice");
    }

    var type = field.Type;
    var typeKnown = false;

    if (string.IsNullOrEmpty(type))
    {
      Add(errors, $"{path}.type", "required", "field type is required");
    }
    else if (type == "secret")
    {
      Add(errors, $"{path}.type", "secret_not_supported",
        "secret fields are not accepted: their semantics are not defined yet");
    }
    else if (!FieldTypes.Contains(type))
    {
      Add(errors, $"{path}.type", "unknown_value",
        "field type must be string, integer, boolean or enum");
    }
    else
    {
      typeKnown = true;
    }

    var enumValues = field.EnumValues ?? [];
    if (type == "enum" && enumValues.Count == 0)
    {
      Add(errors, $"{path}.enum_values", "required", "an enum field needs enum_values");
    }
    else if (type != "enum" && enumValues.Count > 0)
    {
      Add(errors, $"{path}.enum_values", "unknown_value",
        "enum_values are only allowed for enum fields");
    }

    Regex? compiledPattern = null;
    if (!string.IsNullOrEmpty(field.Pattern))
    {
      if (type != "string")
      {
        Add(errors, $"{path}.pattern", "unknown_value",
          "pattern is only allowed for string fields");
      }
      else if (field.Pattern.Length > ManifestLimits.MaxPatternLength)
      {
        Add(errors, $"{path}.pattern", "limit",
          $"pattern must be at most {ManifestLimits.MaxPatternLength} characters");
      }
      else
      {
        compiledPattern = TryCompilePattern(field.Pattern, $"{path}.pattern", errors);
      }
    }

    long? min = null;
    long? max = null;

    if (!string.IsNullOrEmpty(field.Min))
    {
      if (type != "integer")
      {
        Add(errors, $"{path}.min", "unknown_value", "min is only allowed for integer fields");
      }
      else if (TryParseInteger(field.Min, out var parsedMin))
      {
        min = parsedMin;
      }
      else
      {
        Add(errors, $"{path}.min", "format", "min must be a decimal integer");
      }
    }

    if (!string.IsNullOrEmpty(field.Max))
    {
      if (type != "integer")
      {
        Add(errors, $"{path}.max", "unknown_value", "max is only allowed for integer fields");
      }
      else if (TryParseInteger(field.Max, out var parsedMax))
      {
        max = parsedMax;
      }
      else
      {
        Add(errors, $"{path}.max", "format", "max must be a decimal integer");
      }
    }

    if (min is not null && max is not null && min > max)
    {
      Add(errors, $"{path}.min", "range", "min must not exceed max");
    }

    if (field.DefaultValue is null || !typeKnown)
    {
      return;
    }

    ValidateDefault(field, type!, compiledPattern, min, max, enumValues, path, errors);
  }

  private static void ValidateDefault(
    ManifestField field,
    string type,
    Regex? compiledPattern,
    long? min,
    long? max,
    List<string> enumValues,
    string path,
    List<ManifestError> errors)
  {
    var value = field.DefaultValue!;

    switch (type)
    {
      case "string":
        if (compiledPattern is null)
        {
          return;
        }

        try
        {
          if (!compiledPattern.IsMatch(value))
          {
            Add(errors, $"{path}.default_value", "pattern",
              "default_value does not match the field pattern");
          }
        }
        catch (RegexMatchTimeoutException)
        {
          Add(errors, $"{path}.pattern", "pattern",
            "pattern timed out while checking default_value");
        }

        return;

      case "integer":
        if (!TryParseInteger(value, out var number))
        {
          Add(errors, $"{path}.default_value", "type", "default_value must be a decimal integer");
          return;
        }

        if ((min is not null && number < min) || (max is not null && number > max))
        {
          Add(errors, $"{path}.default_value", "range",
            "default_value is outside the declared min/max");
        }

        return;

      case "boolean":
        if (value is not ("true" or "false"))
        {
          Add(errors, $"{path}.default_value", "type", "default_value must be true or false");
        }

        return;

      case "enum":
        if (!enumValues.Contains(value, StringComparer.Ordinal))
        {
          Add(errors, $"{path}.default_value", "enum",
            "default_value is not one of enum_values");
        }

        return;
    }
  }

  private static Regex? TryCompilePattern(
    string pattern,
    string path,
    List<ManifestError> errors)
  {
    try
    {
      // Anchored as a whole match: in .NET `$` also matches before a trailing newline, which
      // would let a value carry one past the pattern.
      return new Regex(
        $@"\A(?:{pattern})\z",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));
    }
    catch (ArgumentException ex)
    {
      Add(errors, path, "format", $"pattern is not a valid regular expression: {ex.Message}");
      return null;
    }
  }

  private static bool TryParseInteger(string text, out long value)
  {
    value = 0;
    return IntegerTextPattern.IsMatch(text) &&
      long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
  }

  private static void ValidateFeatures(
    List<string>? features,
    string path,
    List<ManifestError> errors)
  {
    features ??= [];

    if (features.Count > ManifestLimits.MaxFeaturesPerKind)
    {
      Add(errors, path, "limit",
        $"at most {ManifestLimits.MaxFeaturesPerKind} features are allowed, got {features.Count}");
    }

    var seen = new HashSet<string>(StringComparer.Ordinal);
    for (var i = 0; i < features.Count; i++)
    {
      var feature = features[i];
      if (string.IsNullOrEmpty(feature))
      {
        Add(errors, $"{path}[{i}]", "required", "feature name is required");
      }
      else if (!IdentifierPattern.IsMatch(feature))
      {
        Add(errors, $"{path}[{i}]", "format", "feature must match [a-z][a-z0-9_]*");
      }
      else if (!seen.Add(feature))
      {
        Add(errors, $"{path}[{i}]", "duplicate", $"feature '{feature}' is declared twice");
      }
    }
  }

  private static void ValidateCapabilities(
    List<ManifestCapability>? capabilities,
    string path,
    List<ManifestError> errors)
  {
    capabilities ??= [];

    if (capabilities.Count > ManifestLimits.MaxCapabilitiesPerKind)
    {
      Add(errors, path, "limit",
        $"at most {ManifestLimits.MaxCapabilitiesPerKind} capabilities are allowed, " +
        $"got {capabilities.Count}");
    }

    var seen = new HashSet<string>(StringComparer.Ordinal);
    for (var i = 0; i < capabilities.Count; i++)
    {
      var capability = capabilities[i];
      var capabilityPath = $"{path}[{i}]";
      if (capability is null)
      {
        Add(errors, capabilityPath, "required", "capability must be an object");
        continue;
      }

      if (string.IsNullOrEmpty(capability.Id))
      {
        Add(errors, $"{capabilityPath}.id", "required", "capability id is required");
      }
      else if (!seen.Add(capability.Id))
      {
        Add(errors, $"{capabilityPath}.id", "duplicate",
          $"capability '{capability.Id}' is declared twice");
      }

      if (capability.Version <= 0)
      {
        Add(errors, $"{capabilityPath}.version", "range",
          "capability version must be positive");
      }
    }
  }

  private static void ValidateExtensions(
    List<ManifestExtension>? extensions,
    string path,
    List<ManifestError> errors)
  {
    extensions ??= [];

    if (extensions.Count > ManifestLimits.MaxExtensionsPerKind)
    {
      Add(errors, path, "limit",
        $"at most {ManifestLimits.MaxExtensionsPerKind} extensions are allowed, got {extensions.Count}");
    }

    var seen = new HashSet<string>(StringComparer.Ordinal);
    for (var i = 0; i < extensions.Count; i++)
    {
      var extension = extensions[i];
      var extensionPath = $"{path}[{i}]";
      if (extension is null)
      {
        Add(errors, extensionPath, "required", "extension must be an object");
        continue;
      }

      if (string.IsNullOrEmpty(extension.Id))
      {
        Add(errors, $"{extensionPath}.id", "required", "extension id is required");
      }
      else if (!ExtensionIdPattern.IsMatch(extension.Id))
      {
        Add(errors, $"{extensionPath}.id", "format",
          "extension id must match [a-z][a-z0-9_.]*");
      }
      else if (!seen.Add(extension.Id))
      {
        Add(errors, $"{extensionPath}.id", "duplicate",
          $"extension '{extension.Id}' is declared twice");
      }

      if (extension.Version <= 0)
      {
        Add(errors, $"{extensionPath}.version", "range", "extension version must be positive");
      }

      if (string.IsNullOrEmpty(extension.Schema))
      {
        Add(errors, $"{extensionPath}.schema", "required", "extension schema is required");
      }
    }
  }

  private static void ValidateStates(
    List<ManifestState>? states,
    string kindPath,
    Dictionary<string, StateDeclaration> stateClasses,
    List<ManifestError> errors)
  {
    var path = $"{kindPath}.states";
    states ??= [];

    if (states.Count > ManifestLimits.MaxStatesPerKind)
    {
      Add(errors, path, "limit",
        $"at most {ManifestLimits.MaxStatesPerKind} states are allowed, got {states.Count}");
    }

    var seen = new HashSet<string>(StringComparer.Ordinal);
    for (var i = 0; i < states.Count; i++)
    {
      var state = states[i];
      var statePath = $"{path}[{i}]";
      if (state is null)
      {
        Add(errors, statePath, "required", "state must be an object");
        continue;
      }

      if (string.IsNullOrEmpty(state.Code))
      {
        Add(errors, $"{statePath}.code", "required", "state code is required");
      }
      else if (!StateCodePattern.IsMatch(state.Code))
      {
        Add(errors, $"{statePath}.code", "format", "state code must match [A-Z][A-Z0-9_]*");
      }
      else if (CoreStates.Contains(state.Code))
      {
        Add(errors, $"{statePath}.code", "reserved_state",
          $"state code '{state.Code}' belongs to the Core");
      }
      else if (!seen.Add(state.Code))
      {
        Add(errors, $"{statePath}.code", "duplicate",
          $"state '{state.Code}' is declared twice");
      }

      if (string.IsNullOrEmpty(state.Class))
      {
        Add(errors, $"{statePath}.class", "required", "state class is required");
      }
      else if (!StateClasses.Contains(state.Class))
      {
        Add(errors, $"{statePath}.class", "unknown_value",
          "state class must be normal, info, warning or alarm");
      }
      else if (state.Code is { Length: > 0 } &&
               stateClasses.TryGetValue(state.Code, out var existing) &&
               existing.Class != state.Class)
      {
        // The same code with two classes would make the alarm severity depend on which kind
        // observed it, so one class per code is a manifest-wide rule.
        Add(errors, $"{statePath}.class", "state_conflict",
          $"state '{state.Code}' is class '{state.Class}' here and '{existing.Class}' at " +
          existing.Path);
      }
      else if (state.Code is { Length: > 0 } && !stateClasses.ContainsKey(state.Code))
      {
        stateClasses[state.Code] = new StateDeclaration(state.Class!, statePath);
      }
    }
  }

  private static void ValidateObjectTypes(
    List<ManifestObjectType>? objectTypes,
    string path,
    List<ManifestError> errors)
  {
    objectTypes ??= [];

    if (objectTypes.Count > ManifestLimits.MaxObjectTypesPerKind)
    {
      Add(errors, path, "limit",
        $"at most {ManifestLimits.MaxObjectTypesPerKind} object types are allowed, " +
        $"got {objectTypes.Count}");
    }

    var byKind = new Dictionary<string, ManifestObjectType>(StringComparer.Ordinal);
    var duplicates = new HashSet<string>(StringComparer.Ordinal);
    for (var i = 0; i < objectTypes.Count; i++)
    {
      var objectType = objectTypes[i];
      var objectTypePath = $"{path}[{i}]";
      if (objectType is null)
      {
        Add(errors, objectTypePath, "required", "object type must be an object");
        continue;
      }

      if (string.IsNullOrEmpty(objectType.Kind))
      {
        Add(errors, $"{objectTypePath}.kind", "required", "object type kind is required");
      }
      else if (!IdentifierPattern.IsMatch(objectType.Kind))
      {
        Add(errors, $"{objectTypePath}.kind", "format",
          "object type kind must match [a-z][a-z0-9_]*");
      }
      else if (!byKind.TryAdd(objectType.Kind, objectType))
      {
        duplicates.Add(objectType.Kind);
        Add(errors, $"{objectTypePath}.kind", "duplicate",
          $"object type '{objectType.Kind}' is declared twice");
      }

      if (string.IsNullOrEmpty(objectType.TitleKey))
      {
        Add(errors, $"{objectTypePath}.title_key", "required",
          "object type title_key is required");
      }
      else if (!TitleKeyPattern.IsMatch(objectType.TitleKey))
      {
        Add(errors, $"{objectTypePath}.title_key", "format",
          "title_key must match [A-Za-z][A-Za-z0-9_.]*");
      }
    }

    for (var i = 0; i < objectTypes.Count; i++)
    {
      var objectType = objectTypes[i];
      if (objectType is null || string.IsNullOrEmpty(objectType.Kind) ||
          duplicates.Contains(objectType.Kind))
      {
        continue;
      }

      var objectTypePath = $"{path}[{i}]";
      var visited = new HashSet<string>(StringComparer.Ordinal) { objectType.Kind };
      var depth = 1;
      var current = objectType;

      while (!string.IsNullOrEmpty(current.Parent))
      {
        if (!byKind.TryGetValue(current.Parent, out var parent) ||
            string.IsNullOrEmpty(parent.Kind))
        {
          Add(errors, $"{objectTypePath}.parent", "unknown_value",
            $"object type parent '{current.Parent}' is not declared in this kind");
          break;
        }

        if (!visited.Add(parent.Kind))
        {
          Add(errors, $"{objectTypePath}.parent", "cycle",
            $"object type '{objectType.Kind}' has a cyclic parent chain");
          break;
        }

        depth++;
        if (depth > ManifestLimits.MaxObjectTypeDepth)
        {
          Add(errors, $"{objectTypePath}.parent", "depth",
            $"object type nesting exceeds {ManifestLimits.MaxObjectTypeDepth} levels");
          break;
        }

        current = parent;
      }
    }
  }

  private static void ValidateCommands(
    List<ManifestCommand>? commands,
    string path,
    List<ManifestError> errors)
  {
    commands ??= [];

    if (commands.Count > ManifestLimits.MaxCommandsPerKind)
    {
      Add(errors, path, "limit",
        $"at most {ManifestLimits.MaxCommandsPerKind} commands are allowed, got {commands.Count}");
    }

    var seen = new HashSet<string>(StringComparer.Ordinal);
    for (var i = 0; i < commands.Count; i++)
    {
      var command = commands[i];
      var commandPath = $"{path}[{i}]";
      if (command is null)
      {
        Add(errors, commandPath, "required", "command must be an object");
        continue;
      }

      if (string.IsNullOrEmpty(command.Id))
      {
        Add(errors, $"{commandPath}.id", "required", "command id is required");
      }
      else if (!IdentifierPattern.IsMatch(command.Id))
      {
        Add(errors, $"{commandPath}.id", "format",
          "command id must match [a-z][a-z0-9_]*");
      }
      else if (!seen.Add(command.Id))
      {
        Add(errors, $"{commandPath}.id", "duplicate", $"command '{command.Id}' is declared twice");
      }

      if (string.IsNullOrEmpty(command.TitleKey))
      {
        Add(errors, $"{commandPath}.title_key", "required", "command title_key is required");
      }
      else if (!TitleKeyPattern.IsMatch(command.TitleKey))
      {
        Add(errors, $"{commandPath}.title_key", "format",
          "title_key must match [A-Za-z][A-Za-z0-9_.]*");
      }

      if (command.TimeoutSeconds is < 0 or > ManifestLimits.MaxCommandTimeoutSeconds)
      {
        Add(errors, $"{commandPath}.timeout_seconds", "range",
          $"timeout_seconds must be 0..{ManifestLimits.MaxCommandTimeoutSeconds}");
      }

      ValidateFields(
        command.Params,
        $"{commandPath}.params",
        ManifestLimits.MaxParamsPerCommand,
        errors);
    }
  }

  private static void Add(List<ManifestError> errors, string path, string code, string message) =>
    errors.Add(new ManifestError(path, code, message));

  private sealed record StateDeclaration(string Class, string Path);
}
