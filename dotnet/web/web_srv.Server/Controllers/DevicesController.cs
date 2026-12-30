using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Vms.Cfg;
using VmsCfg;
using web_srv.Authentication;
using web_srv.Types.Dto;
using MapProto = Vms.Map;

namespace web_srv.Controllers;

// Administration -> Devices: the registry's own API. A manifest-driven device is created, read,
// edited, disabled and removed here; a camera keeps its typed setup on the camera endpoints. The
// browser never sees the instance assignment — that is an internal deployment fact.
[ApiController]
[Route("api/devices")]
[Authorize(Policy = AuthPolicies.AdminOnly)]
public class DevicesController(
  CfgService.CfgServiceClient cfg,
  MapProto.MapService.MapServiceClient map) : ControllerBase
{
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

  private const string KindQuery = "kind";
  private const string IntegrationQuery = "integration";
  private const string NameQuery = "name";
  private const string ContainerQuery = "containerId";
  private const string UnassignedQuery = "unassigned";
  private const string InstanceQuery = "instanceAppId";
  private const string UnassignedInstanceQuery = "unassignedInstance";

  private static CallOptions Options(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.Add(Timeout), cancellationToken: ct);

  [HttpGet]
  public async Task<IActionResult> List(
    [FromQuery(Name = KindQuery)] string? kind,
    [FromQuery(Name = IntegrationQuery)] string? integration,
    [FromQuery(Name = NameQuery)] string? name,
    [FromQuery(Name = ContainerQuery)] string? containerId,
    [FromQuery(Name = UnassignedQuery)] bool unassigned,
    [FromQuery(Name = InstanceQuery)] string? instanceAppId,
    [FromQuery(Name = UnassignedInstanceQuery)] bool unassignedInstance,
    [FromQuery] int pageSize,
    [FromQuery] string? pageToken,
    CancellationToken ct)
  {
    var response = await cfg.ListDevicesAsync(new ListDevicesRequest
    {
      Kind = kind ?? string.Empty,
      Integration = integration ?? string.Empty,
      Name = name ?? string.Empty,
      ContainerId = containerId ?? string.Empty,
      Unassigned = unassigned,
      InstanceAppId = instanceAppId ?? string.Empty,
      UnassignedInstance = unassignedInstance,
      PageSize = pageSize,
      PageToken = pageToken ?? string.Empty,
      OrderBy = "name",
    }, Options(ct));

    return Ok(new DeviceListDto
    {
      Devices = response.Devices.Select(ToDto).ToArray(),
      NextPageToken = response.NextPageToken,
    });
  }

  [HttpGet("kinds")]
  public async Task<IActionResult> Kinds(
    [FromQuery(Name = IntegrationQuery)] string? integration,
    CancellationToken ct)
  {
    var response = await cfg.ListDeviceKindsAsync(new ListDeviceKindsRequest
    {
      Integration = integration ?? string.Empty,
    }, Options(ct));

    return Ok(response.Kinds.Select(IntegrationKindMapper.ToDto).ToArray());
  }

  [HttpGet("{id}")]
  public async Task<IActionResult> Get(string id, CancellationToken ct)
  {
    var response = await cfg.GetDeviceAsync(
      new GetDeviceRequest { Id = id }, Options(ct));
    if (!response.Found || response.Device?.Summary is null)
      return NotFound(new { error = $"device '{id}' is not known" });

    return Ok(ToDetail(response.Device));
  }

  [HttpPost]
  public async Task<IActionResult> Create(
    [FromBody] DeviceCreateRequest request, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(request.Kind) || string.IsNullOrWhiteSpace(request.Integration))
      return BadRequest(new { error = "kind and integration are required" });
    if (string.Equals(request.Kind, DeviceKinds.Camera, StringComparison.Ordinal))
      return BadRequest(new { error = "a camera is created through the camera endpoints" });
    if (request.Config is null)
      return BadRequest(new { error = "config is required" });

    var create = new CreateDeviceRequest
    {
      Kind = request.Kind,
      Integration = request.Integration,
      Name = request.Name,
      Generic = new GenericConfig { Fields = StructJson.ToStruct(request.Config) },
    };
    if (!string.IsNullOrWhiteSpace(request.InstanceAppId))
      create.InstanceAppId = request.InstanceAppId;
    var created = await cfg.CreateDeviceAsync(create, Options(ct));

    var id = created.Device.Summary.Id;
    return CreatedAtAction(nameof(Get), new { id }, ToDetail(created.Device));
  }

  // A partial update: the fields sent are merged into the configuration the registry holds, and
  // the whole configuration goes back. The caller's revision is what makes a merge safe — a
  // change in between is ABORTED, never silently overwritten.
  [HttpPut("{id}")]
  public async Task<IActionResult> Update(
    string id, [FromBody] DeviceUpdateRequest request, CancellationToken ct)
  {
    if (request.ExpectedRevision is null)
      return BadRequest(new { error = "expectedRevision is required" });

    var current = await cfg.GetDeviceAsync(
      new GetDeviceRequest { Id = id }, Options(ct));
    if (!current.Found || current.Device?.Summary is null)
      return NotFound(new { error = $"device '{id}' is not known" });
    if (current.Device.Generic is null)
      return BadRequest(new { error = "a camera is updated through the camera endpoints" });

    var fields = StructJson.ToJson(current.Device.Generic.Fields);
    if (request.Fields is not null)
    {
      foreach (var (name, value) in request.Fields)
        fields[name] = value?.DeepClone();
    }

    var update = new UpdateDeviceRequest
    {
      Id = id,
      Generic = new GenericConfig { Fields = StructJson.ToStruct(fields) },
      ExpectedConfigRevision = request.ExpectedRevision.Value,
    };
    if (request.Name is not null)
      update.Name = request.Name;
    if (request.Enabled is { } enabled)
      update.Enabled = enabled;

    var updated = await cfg.UpdateDeviceAsync(update, Options(ct));
    return Ok(ToDetail(updated.Device));
  }

  [HttpPut("{id}/enabled")]
  public async Task<IActionResult> SetEnabled(
    string id, [FromBody] DeviceEnabledRequest request, CancellationToken ct)
  {
    await cfg.SetDeviceEnabledAsync(new SetDeviceEnabledRequest
    {
      Id = id,
      Enabled = request.Enabled,
    }, Options(ct));

    return NoContent();
  }

  [HttpDelete("{id}")]
  public async Task<IActionResult> Trash(string id, CancellationToken ct)
  {
    await cfg.TrashDeviceAsync(new TrashDeviceRequest { Id = id }, Options(ct));
    return NoContent();
  }

  [HttpPost("{id}/restore")]
  public async Task<IActionResult> Restore(string id, CancellationToken ct)
  {
    await cfg.RestoreDeviceAsync(new RestoreDeviceRequest { Id = id }, Options(ct));
    return NoContent();
  }

  // Permanently deletes a trashed device: its status becomes deleting, history owners purge in the
  // background, and the row disappears from the trash once nothing is left.
  [HttpPost("{id}/purge")]
  public async Task<IActionResult> Purge(string id, CancellationToken ct)
  {
    await cfg.BeginDevicePurgeAsync(new BeginDevicePurgeRequest { Id = id }, Options(ct));
    return NoContent();
  }

  // A permanently retired node (no active registry row) cannot confirm that history writing
  // stopped. An administrator records the fate of its storage so the purge barrier may release;
  // VmsCfg refuses this for an active node, whose own confirmation is required.
  [HttpPost("{id}/purge-carrier")]
  public async Task<IActionResult> ConfirmPurgeCarrier(
    string id, [FromBody] DevicePurgeCarrierRequest request, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(request.ServerId) || string.IsNullOrWhiteSpace(request.Disposition))
      return BadRequest(new { error = "serverId and disposition are required" });
    var status = await cfg.ConfirmDevicePurgeCarrierAsync(new ConfirmDevicePurgeCarrierRequest
    {
      DeviceId = id,
      ServerId = request.ServerId,
      Disposition = request.Disposition,
      ConfirmedBy = User.Identity?.Name is { Length: > 0 } name ? name : "administrator",
    }, Options(ct));
    if (!status.Success)
      return BadRequest(new { error = status.Message });
    return NoContent();
  }

  [HttpGet("{id}/history")]
  public async Task<IActionResult> History(
    string id,
    [FromQuery] int eventLimit,
    [FromQuery] int alarmLimit,
    CancellationToken ct)
  {
    var response = await map.GetDeviceHistoryAsync(new MapProto.GetDeviceHistoryRequest
    {
      SourceId = id,
      EventLimit = eventLimit,
      AlarmLimit = alarmLimit,
    }, MapApi.Options(ct));

    return MapApi.Json(response);
  }

  [HttpGet("trash")]
  public async Task<IActionResult> TrashList(
    [FromQuery] int pageSize,
    [FromQuery] string? pageToken,
    CancellationToken ct)
  {
    var response = await cfg.ListTrashedDevicesAsync(new ListTrashedDevicesRequest
    {
      PageSize = pageSize,
      PageToken = pageToken ?? string.Empty,
    }, Options(ct));

    return Ok(new TrashListDto
    {
      Devices = response.Devices.Select(device => new TrashedDeviceDto
      {
        Id = device.Id,
        Kind = device.Kind,
        Integration = device.Integration,
        Name = device.Name,
        TrashedAt = device.TrashedAt?.ToDateTime(),
        Status = device.Status,
        PurgeReady = device.PurgeReady,
        PurgeOwners = device.PurgeOwners.Select(owner => new DevicePurgeOwnerDto
        {
          ServerId = owner.ServerId,
          ExecutorId = owner.ExecutorId,
          Confirmed = owner.Confirmed,
          Error = owner.Error,
          Retired = owner.Retired,
          Disposition = owner.Disposition,
          ConfirmedBy = owner.ConfirmedBy,
        }).ToArray(),
      }).ToArray(),
      NextPageToken = response.NextPageToken,
    });
  }

  private static DeviceDto ToDto(DeviceSummary summary) => new()
  {
    Id = summary.Id,
    Kind = summary.Kind,
    Integration = summary.Integration,
    Name = summary.Name,
    Enabled = summary.Enabled,
    Generation = summary.Generation,
    ConfigRevision = summary.ConfigRevision,
    CreatedAt = summary.CreatedAt?.ToDateTime(),
    ContainerId = summary.ContainerId,
    InstanceAppId = summary.InstanceAppId,
  };

  private static DeviceDetailDto ToDetail(Device device) => new()
  {
    Id = device.Summary.Id,
    Kind = device.Summary.Kind,
    Integration = device.Summary.Integration,
    Name = device.Summary.Name,
    Enabled = device.Summary.Enabled,
    Generation = device.Summary.Generation,
    ConfigRevision = device.Summary.ConfigRevision,
    CreatedAt = device.Summary.CreatedAt?.ToDateTime(),
    ContainerId = device.Summary.ContainerId,
    InstanceAppId = device.Summary.InstanceAppId,
    Config = device.Generic is null ? null : StructJson.ToJson(device.Generic.Fields),
  };
}
