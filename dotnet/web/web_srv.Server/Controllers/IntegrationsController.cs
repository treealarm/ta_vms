using System.Text.Json.Nodes;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Vms.Cfg;
using web_srv.Authentication;
using web_srv.Types.Dto;

namespace web_srv.Controllers;

// Administration -> Integrations: what has registered, how fresh it is, what kinds it declares,
// and the instances an administrator may define. An instance is a definition, not a process: the
// browser never starts anything here — deployment applies the definitions on the placed machine.
[ApiController]
[Route("api/integrations")]
[Authorize(Policy = AuthPolicies.AdminOnly)]
public class IntegrationsController(
  CfgService.CfgServiceClient cfg,
  IntegrationHealthProbe probe) : ControllerBase
{
  private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(6);

  private const string Builtin = "builtin";

  private static CallOptions Options(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);

  [HttpGet]
  public async Task<IActionResult> List(CancellationToken ct)
  {
    var response = await cfg.ListIntegrationsAsync(new ListIntegrationsRequest(), Options(ct));
    return Ok(response.Integrations.Select(ToDto).ToArray());
  }

  // The device tree's second level. builtin instances are projections of deployment nodes, so their
  // availability is the node's online status — a universal registry does not read video statuses.
  [HttpGet("{id}/instances")]
  public async Task<IActionResult> Instances(string id, CancellationToken ct)
  {
    var response = await cfg.ListIntegrationInstancesAsync(
      new ListIntegrationInstancesRequest { IntegrationId = id }, Options(ct));
    return Ok(await ToInstanceDtosAsync(response.Instances, ct));
  }

  [HttpPost("{id}/instances")]
  public async Task<IActionResult> CreateInstance(
    string id, [FromBody] IntegrationInstanceCreateRequest request, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(request.AppId))
      return BadRequest(new { error = "appId is required" });

    var instance = await cfg.CreateIntegrationInstanceAsync(
      new CreateIntegrationInstanceRequest
      {
        IntegrationId = id,
        AppId = request.AppId.Trim(),
        DisplayName = request.DisplayName ?? string.Empty,
        PlacementNode = request.PlacementNode ?? string.Empty,
        ConfigJson = request.Config?.ToJsonString() ?? string.Empty,
      }, Options(ct));

    return Ok(ToInstanceDto(instance, instance.Available));
  }

  [HttpPut("{id}/instances/{appId}")]
  public async Task<IActionResult> UpdateInstance(
    string id,
    string appId,
    [FromBody] IntegrationInstanceUpdateRequest request,
    CancellationToken ct)
  {
    var update = new UpdateIntegrationInstanceRequest { IntegrationId = id, AppId = appId };
    if (request.DisplayName is not null)
      update.DisplayName = request.DisplayName;
    if (request.PlacementNode is not null)
      update.PlacementNode = request.PlacementNode;
    if (request.Config is not null)
      update.ConfigJson = request.Config.ToJsonString();

    var instance = await cfg.UpdateIntegrationInstanceAsync(update, Options(ct));
    return Ok(ToInstanceDto(instance, instance.Available));
  }

  [HttpPut("{id}/instances/{appId}/desired-state")]
  public async Task<IActionResult> SetDesiredState(
    string id,
    string appId,
    [FromBody] IntegrationInstanceDesiredStateRequest request,
    CancellationToken ct)
  {
    var instance = await cfg.SetIntegrationInstanceDesiredStateAsync(
      new SetIntegrationInstanceDesiredStateRequest
      {
        IntegrationId = id,
        AppId = appId,
        DesiredState = request.DesiredState,
      }, Options(ct));

    return Ok(ToInstanceDto(instance, instance.Available));
  }

  [HttpDelete("{id}/instances/{appId}")]
  public async Task<IActionResult> DeleteInstance(
    string id, string appId, CancellationToken ct)
  {
    await cfg.DeleteIntegrationInstanceAsync(
      new DeleteIntegrationInstanceRequest { IntegrationId = id, AppId = appId }, Options(ct));
    return NoContent();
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

  private async Task<IntegrationInstanceDto[]> ToInstanceDtosAsync(
    IEnumerable<IntegrationInstance> instances, CancellationToken ct)
  {
    var rows = instances.ToList();
    Dictionary<string, bool>? nodeOnline = null;

    if (rows.Any(i => string.Equals(i.ManagedBy, Builtin, StringComparison.Ordinal)))
    {
      nodeOnline = (await cfg.ListMediaServersAsync(new ListMediaServersRequest(), Options(ct)))
        .Servers
        .ToDictionary(
          s => s.ServerId,
          s => string.Equals(s.Status, "online", StringComparison.Ordinal),
          StringComparer.Ordinal);
    }

    return rows.Select(instance =>
    {
      var available = string.Equals(instance.ManagedBy, Builtin, StringComparison.Ordinal)
        ? nodeOnline!.GetValueOrDefault(instance.PlacementNode)
        : instance.Available;
      return ToInstanceDto(instance, available);
    }).ToArray();
  }

  private static IntegrationInstanceDto ToInstanceDto(
    IntegrationInstance instance, bool available) => new()
  {
    AppId = instance.AppId,
    DisplayName = instance.DisplayName,
    Version = instance.Version,
    LastSeenAt = instance.LastSeenAt?.ToDateTime(),
    Available = available,
    PlacementNode = instance.PlacementNode,
    DesiredState = instance.DesiredState,
    ManagedBy = instance.ManagedBy,
    Config = ParseConfig(instance.ConfigJson),
  };

  private static JsonObject? ParseConfig(string json) =>
    string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json) as JsonObject;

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
    TitleKey = summary.TitleKey,
    InstanceFields = summary.InstanceFields.Select(IntegrationKindMapper.ToDto).ToArray(),
  };
}
