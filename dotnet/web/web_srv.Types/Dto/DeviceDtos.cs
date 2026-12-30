using System.Text.Json.Nodes;

namespace web_srv.Types.Dto
{
  // A device as the registry summarises it. instanceAppId names the integration instance that owns
  // it: the device tree groups by it, so it is part of the device's answer. (D4 kept it internal;
  // integration instances made it the tree's second level, so that decision is revised.)
  public record DeviceDto
  {
    public string Id { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string Integration { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public bool Enabled { get; init; }
    public string Generation { get; init; } = string.Empty;
    public ulong ConfigRevision { get; init; }
    public DateTime? CreatedAt { get; init; }
    public string ContainerId { get; init; } = string.Empty;
    // Empty when the device is not assigned to any instance.
    public string InstanceAppId { get; init; } = string.Empty;
  }

  // The summary plus the manifest-driven configuration. A camera keeps its typed setup on the
  // camera endpoints, so its detail carries no config here.
  public record DeviceDetailDto : DeviceDto
  {
    public JsonObject? Config { get; init; }
  }

  public record DeviceListDto
  {
    public DeviceDto[] Devices { get; init; } = [];
    public string NextPageToken { get; init; } = string.Empty;
  }

  // A device in the trash: its configuration and history are kept, but it is out of every catalog
  // and map. "deleting" means permanent removal is in progress and restore is no longer offered.
  public record DevicePurgeOwnerDto
  {
    public string ServerId { get; init; } = string.Empty;
    public string ExecutorId { get; init; } = string.Empty;
    public bool Confirmed { get; init; }
    public string Error { get; init; } = string.Empty;
    public bool Retired { get; init; }
    public string Disposition { get; init; } = string.Empty;
    public string ConfirmedBy { get; init; } = string.Empty;
  }

  public record TrashedDeviceDto
  {
    public string Id { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string Integration { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public DateTime? TrashedAt { get; init; }
    public string Status { get; init; } = string.Empty;
    public bool PurgeReady { get; init; }
    public DevicePurgeOwnerDto[] PurgeOwners { get; init; } = [];
  }

  public record DevicePurgeCarrierRequest
  {
    public string ServerId { get; init; } = string.Empty;
    public string Disposition { get; init; } = string.Empty;
  }

  public record TrashListDto
  {
    public TrashedDeviceDto[] Devices { get; init; } = [];
    public string NextPageToken { get; init; } = string.Empty;
  }

  public record DeviceCreateRequest
  {
    public string Kind { get; init; } = string.Empty;
    public string Integration { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public JsonObject? Config { get; init; }
    // The instance to assign when the integration has more than one; empty lets VmsCfg choose.
    // The browser gets the list from /api/integrations/{id}/instances, and VmsCfg re-validates it.
    public string? InstanceAppId { get; init; }
  }

  // A partial update: the fields present are merged into the stored configuration, the rest stay
  // as they are. expectedRevision is the config_revision the caller read; a mismatch is a 409 and
  // nothing is written.
  public record DeviceUpdateRequest
  {
    public string? Name { get; init; }
    public bool? Enabled { get; init; }
    public JsonObject? Fields { get; init; }
    public ulong? ExpectedRevision { get; init; }
  }

  public record DeviceEnabledRequest
  {
    public bool Enabled { get; init; }
  }

  // A command a manifest-driven kind declares. requestId identifies the attempt: a retry with the
  // same id is deduplicated by the adapter instead of performing the action again.
  public record DeviceCommandRequest
  {
    public JsonObject? Params { get; init; }
    public string? RequestId { get; init; }
  }

  public record DeviceCommandResultDto
  {
    public bool Accepted { get; init; }
    public JsonObject? Result { get; init; }
    public string Error { get; init; } = string.Empty;
    public string RequestId { get; init; } = string.Empty;
  }
}
