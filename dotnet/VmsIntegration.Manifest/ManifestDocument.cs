namespace VmsIntegration.Manifest;

// The wire form is a canonical JSON document, but authors write YAML (the SDK converts it before
// registration). Property initialisers are the schema defaults: System.Text.Json leaves them in
// place when a key is absent, which is what makes an omitted default and an explicit one
// canonicalise to the same document.
public sealed class ManifestDocument
{
  public ManifestIntegration Integration { get; set; } = new();
  public List<ManifestKind> Kinds { get; set; } = [];
}

public sealed class ManifestIntegration
{
  public string? Id { get; set; }
  public int ApiVersion { get; set; }
  // Core-owned: the integration runs inside ta_vms and has no adapter process to probe. Only the
  // embedded camera manifest sets it; an adapter registering its own manifest leaves it false.
  public bool Builtin { get; set; }
}

public sealed class ManifestKind
{
  public string? Kind { get; set; }
  public string? TitleKey { get; set; }
  public string? Icon { get; set; }
  public string Container { get; set; } = "root";
  public string ConfigStorage { get; set; } = "generic";
  public int ConfigSchemaVersion { get; set; } = 1;
  public string? ConnectionLossState { get; set; }
  public ManifestIdentity Identity { get; set; } = new();
  public List<ManifestField> Config { get; set; } = [];
  public List<string> Features { get; set; } = [];
  public List<ManifestCapability> Capabilities { get; set; } = [];
  public List<ManifestExtension> Extensions { get; set; } = [];
  public List<ManifestState> States { get; set; } = [];
  public List<ManifestObjectType> ObjectTypes { get; set; } = [];
  public ManifestMap Map { get; set; } = new();
  public List<ManifestCommand> Commands { get; set; } = [];
}

public sealed class ManifestIdentity
{
  public string? Rule { get; set; }
  public string? Namespace { get; set; }
  public List<string> Fields { get; set; } = [];
}

public sealed class ManifestField
{
  public string? Name { get; set; }
  public string? Type { get; set; }
  public bool Required { get; set; }
  public string? DefaultValue { get; set; }
  public List<string> EnumValues { get; set; } = [];
  public bool EditableOnUpdate { get; set; }
  public string? Pattern { get; set; }
  public string? Min { get; set; }
  public string? Max { get; set; }
}

public sealed class ManifestCapability
{
  public string? Id { get; set; }
  public int Version { get; set; }
}

public sealed class ManifestExtension
{
  public string? Id { get; set; }
  public int Version { get; set; }
  public string? Schema { get; set; }
}

public sealed class ManifestState
{
  public string? Code { get; set; }
  public string? Class { get; set; }
}

public sealed class ManifestObjectType
{
  public string? Kind { get; set; }
  public string? TitleKey { get; set; }
  public string? Parent { get; set; }
}

public sealed class ManifestMap
{
  public bool Placeable { get; set; } = true;
  public bool ChildrenPlaceable { get; set; }
}

public sealed class ManifestCommand
{
  public string? Id { get; set; }
  public string? TitleKey { get; set; }
  public bool Idempotent { get; set; }
  public List<ManifestField> Params { get; set; } = [];
  public int TimeoutSeconds { get; set; }
}
