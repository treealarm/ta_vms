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
public class IntegrationsController(
  CfgService.CfgServiceClient cfg,
  IntegrationHealthProbe probe) : ControllerBase
{
  private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(6);

  private static CallOptions Options(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);

  [HttpGet]
  public async Task<IActionResult> List(CancellationToken ct)
  {
    var response = await cfg.ListIntegrationsAsync(new ListIntegrationsRequest(), Options(ct));
    return Ok(response.Integrations.Select(ToDto).ToArray());
  }

  // The create form's assignment choice. The only endpoint that exposes app_id, and only to an
  // administrator; VmsCfg re-validates the chosen value when the device is created.
  [HttpGet("{id}/instances")]
  public async Task<IActionResult> Instances(string id, CancellationToken ct)
  {
    var response = await cfg.ListIntegrationInstancesAsync(
      new ListIntegrationInstancesRequest { IntegrationId = id }, Options(ct));
    return Ok(response.Instances.Select(ToInstanceDto).ToArray());
  }

  // The aggregate health of one integration. The handler stops waiting after six seconds even if
  // an adapter is hung; the probe keeps running and the next request picks up its answer.
  [HttpGet("{id}/health")]
  public async Task<IActionResult> Health(string id, CancellationToken ct)
  {
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
    deadline.CancelAfter(HealthTimeout);
    try
    {
      return Ok(await probe.CheckAsync(id, deadline.Token));
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
      return Ok(new IntegrationHealthDto
      {
        Status = IntegrationHealthProbe.Unknown,
        LastError = "health check timed out",
        CheckedAt = DateTimeOffset.UtcNow,
      });
    }
  }

  private static IntegrationInstanceDto ToInstanceDto(IntegrationInstance instance) => new()
  {
    AppId = instance.AppId,
    Version = instance.Version,
    LastSeenAt = instance.LastSeenAt?.ToDateTime(),
    Available = instance.Available,
  };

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
