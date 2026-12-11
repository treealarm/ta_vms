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
    Kinds = summary.Kinds.Select(IntegrationKindMapper.ToDto).ToArray(),
  };
}
