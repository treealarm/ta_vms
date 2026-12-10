using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Vms.Cfg;
using web_srv.Authentication;
using web_srv.Types.Dto;

namespace web_srv.Controllers;

// Administration -> Integrations, read-only in D0: what has registered, how fresh it is, and what
// kinds it declares. app_id stays inside the deployment; this endpoint never returns it.
[ApiController]
[Route("api/integrations")]
[Authorize(Policy = AuthPolicies.AdminOnly)]
public class IntegrationsController(CfgService.CfgServiceClient cfg) : ControllerBase
{
  private static CallOptions Options(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);

  [HttpGet]
  public async Task<IActionResult> List(CancellationToken ct)
  {
    var response = await cfg.ListIntegrationsAsync(new ListIntegrationsRequest(), Options(ct));
    return Ok(response.Integrations.Select(ToDto).ToArray());
  }

  private static IntegrationDto ToDto(IntegrationSummary summary) => new()
  {
    Id = summary.IntegrationId,
    ApiVersion = (int)summary.ApiVersion,
    LastSeenAt = summary.LastSeenAt?.ToDateTime(),
    Available = summary.Available,
    Builtin = summary.Builtin,
    Instances = (int)summary.Instances,
    AvailableInstances = (int)summary.AvailableInstances,
    Versions = summary.Versions.ToArray(),
    Kinds = summary.Kinds.Select(ToDto).ToArray(),
  };

  private static IntegrationKindDto ToDto(DeviceKindDescriptor kind) => new()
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

  private static IntegrationFieldDto ToDto(DeviceFieldDescriptor field) => new()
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

  private static IntegrationCommandDto ToDto(CommandDescriptor command) => new()
  {
    Id = command.Id,
    TitleKey = command.TitleKey,
    Idempotent = command.Idempotent,
    Params = command.Params.Select(ToDto).ToArray(),
    TimeoutSeconds = (int)command.TimeoutSeconds,
  };
}
