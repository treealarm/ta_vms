using System.Text.Json.Nodes;

namespace web_srv.Types.Dto
{
  // What Administration -> Integrations shows. The aggregate has no app id; the instance list does,
  // because the device tree is built from it and an administrator chooses an instance by it.
  public record IntegrationDto
  {
    required public string Id { get; init; }
    public int ApiVersion { get; init; }
    public DateTime? LastSeenAt { get; init; }
    public bool Available { get; init; }
    public bool Builtin { get; init; }
    public int Instances { get; init; }
    public int AvailableInstances { get; init; }
    public string[] Versions { get; init; } = [];
    public IntegrationKindDto[] Kinds { get; init; } = [];
    // The device tree's group title; empty falls back to id.
    public string TitleKey { get; init; } = string.Empty;
    // The configuration schema of an instance of this integration.
    public IntegrationFieldDto[] InstanceFields { get; init; } = [];
  }

  // One instance: a definition or a fact. version/lastSeenAt are facts about the process (or the
  // node, for a builtin projection); displayName and appId are the tree's two lines.
  public record IntegrationInstanceDto
  {
    public string AppId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public DateTime? LastSeenAt { get; init; }
    // Fresh heartbeat, or for a builtin instance the node's online status (merged in this web).
    public bool Available { get; init; }
    public string PlacementNode { get; init; } = string.Empty;
    public string DesiredState { get; init; } = string.Empty;
    public string ManagedBy { get; init; } = string.Empty;
    public JsonObject? Config { get; init; }
  }

  public record IntegrationInstanceCreateRequest
  {
    public string AppId { get; init; } = string.Empty;
    public string? DisplayName { get; init; }
    public string? PlacementNode { get; init; }
    public JsonObject? Config { get; init; }
  }

  // A partial update: absent fields stay as they are, an empty placementNode removes the placement,
  // an empty config reverts to the manifest defaults.
  public record IntegrationInstanceUpdateRequest
  {
    public string? DisplayName { get; init; }
    public string? PlacementNode { get; init; }
    public JsonObject? Config { get; init; }
  }

  public record IntegrationInstanceDesiredStateRequest
  {
    public string DesiredState { get; init; } = string.Empty;
  }

  // The integration's aggregate health, one row per live instance. builtin comes from the
  // manifest; a regular integration with no live instance is unavailable, not builtin.
  public record IntegrationHealthDto
  {
    public string Status { get; init; } = string.Empty;
    public int Probed { get; init; }
    public int Failed { get; init; }
    public int ActiveDevices { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? CheckedAt { get; init; }
    public IntegrationInvalidConfigDto[] InvalidConfigs { get; init; } = [];
  }

  public record IntegrationInvalidConfigDto
  {
    public string DeviceId { get; init; } = string.Empty;
    public IntegrationConfigErrorDto[] Errors { get; init; } = [];
  }

  public record IntegrationConfigErrorDto
  {
    public string Field { get; init; } = string.Empty;
    public string Code { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
  }

  public record IntegrationKindDto
  {
    required public string Kind { get; init; }
    required public string Integration { get; init; }
    public string TitleKey { get; init; } = string.Empty;
    public string Icon { get; init; } = string.Empty;
    public string Container { get; init; } = string.Empty;
    public string ConnectionLossState { get; init; } = string.Empty;
    public IntegrationFieldDto[] Fields { get; init; } = [];
    public IntegrationCapabilityDto[] Capabilities { get; init; } = [];
    public IntegrationStateDto[] States { get; init; } = [];
    public IntegrationCommandDto[] Commands { get; init; } = [];
    public IntegrationExtensionDto[] Extensions { get; init; } = [];
    public string[] Features { get; init; } = [];
    public string ConfigStorage { get; init; } = string.Empty;
    public bool Placeable { get; init; }
    public bool ChildrenPlaceable { get; init; }
    public IntegrationIdentityDto? Identity { get; init; }
    public IntegrationObjectTypeDto[] ObjectTypes { get; init; } = [];
    public int ConfigSchemaVersion { get; init; }
  }

  public record IntegrationFieldDto
  {
    public string Name { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public bool Required { get; init; }
    public string DefaultValue { get; init; } = string.Empty;
    public string[] EnumValues { get; init; } = [];
    public bool EditableOnUpdate { get; init; }
    public string Pattern { get; init; } = string.Empty;
    public string Min { get; init; } = string.Empty;
    public string Max { get; init; } = string.Empty;
  }

  public record IntegrationCapabilityDto
  {
    public string Id { get; init; } = string.Empty;
    public int Version { get; init; }
  }

  public record IntegrationStateDto
  {
    public string Code { get; init; } = string.Empty;
    public string Class { get; init; } = string.Empty;
  }

  public record IntegrationCommandDto
  {
    public string Id { get; init; } = string.Empty;
    public string TitleKey { get; init; } = string.Empty;
    public bool Idempotent { get; init; }
    public IntegrationFieldDto[] Params { get; init; } = [];
    public int TimeoutSeconds { get; init; }
  }

  public record IntegrationExtensionDto
  {
    public string Id { get; init; } = string.Empty;
    public int Version { get; init; }
    public string Schema { get; init; } = string.Empty;
  }

  public record IntegrationIdentityDto
  {
    public string Rule { get; init; } = string.Empty;
    public string Namespace { get; init; } = string.Empty;
    public string[] Fields { get; init; } = [];
  }

  public record IntegrationObjectTypeDto
  {
    public string Kind { get; init; } = string.Empty;
    public string TitleKey { get; init; } = string.Empty;
    public string Parent { get; init; } = string.Empty;
  }
}
