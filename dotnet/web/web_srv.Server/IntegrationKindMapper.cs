using Vms.Cfg;
using web_srv.Types.Dto;

namespace web_srv;

// One mapping from a registered kind's descriptor to the DTO the browser reads. Administration ->
// Integrations and the device creation form both show the same descriptor; it is mapped once.
internal static class IntegrationKindMapper
{
  public static IntegrationKindDto ToDto(DeviceKindDescriptor kind) => new()
  {
    Kind = kind.Kind,
    Integration = kind.Integration,
    TitleKey = kind.TitleKey,
    Icon = kind.Icon,
    Container = kind.Container,
    ConnectionLossState = kind.ConnectionLossState,
    Fields = kind.Fields.Select(ToDto).ToArray(),
    Capabilities = kind.Capabilities
      .Select(c => new IntegrationCapabilityDto { Id = c.Id, Version = (int)c.Version })
      .ToArray(),
    States = kind.States
      .Select(s => new IntegrationStateDto { Code = s.Code, Class = s.Class })
      .ToArray(),
    Commands = kind.Commands.Select(ToDto).ToArray(),
    Extensions = kind.Extensions
      .Select(e => new IntegrationExtensionDto
      {
        Id = e.Id,
        Version = (int)e.Version,
        Schema = e.Schema,
      })
      .ToArray(),
    Features = kind.Features.ToArray(),
    ConfigStorage = kind.ConfigStorage,
    Placeable = kind.Placeable,
    ChildrenPlaceable = kind.ChildrenPlaceable,
    Identity = kind.Identity is null
      ? null
      : new IntegrationIdentityDto
      {
        Rule = kind.Identity.Rule,
        Namespace = kind.Identity.Namespace,
        Fields = kind.Identity.Fields.ToArray(),
      },
    ObjectTypes = kind.ObjectTypes
      .Select(o => new IntegrationObjectTypeDto
      {
        Kind = o.Kind,
        TitleKey = o.TitleKey,
        Parent = o.Parent,
      })
      .ToArray(),
    ConfigSchemaVersion = (int)kind.ConfigSchemaVersion,
  };

  public static IntegrationFieldDto ToDto(DeviceFieldDescriptor field) => new()
  {
    Name = field.Name,
    Type = field.Type,
    Required = field.Required,
    DefaultValue = field.DefaultValue,
    EnumValues = field.EnumValues.ToArray(),
    EditableOnUpdate = field.EditableOnUpdate,
    Pattern = field.Pattern,
    Min = field.Min,
    Max = field.Max,
  };

  public static IntegrationCommandDto ToDto(CommandDescriptor command) => new()
  {
    Id = command.Id,
    TitleKey = command.TitleKey,
    Idempotent = command.Idempotent,
    Params = command.Params.Select(ToDto).ToArray(),
    TimeoutSeconds = (int)command.TimeoutSeconds,
  };
}
