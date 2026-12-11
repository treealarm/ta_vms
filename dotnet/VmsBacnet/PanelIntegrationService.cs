using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Vms.Integration;
using VmsBacnet.Bacnet;
using VmsIntegration.Contracts;

namespace VmsBacnet;

/// <summary>
/// The adapter's side of the device-integration contract. It is read-only: the panel's configured
/// zones are what it reports, the adapter polls them itself, and no command is declared. The
/// configuration verdict here is the same parser the poller uses, so the diagnostic answer and
/// what is actually polled cannot drift apart.
/// </summary>
public sealed class PanelIntegrationService(
  PanelCatalog catalog,
  PanelPoller poller,
  IBacnetPanelClient client,
  VmsIntegrationOptions options,
  ILogger<PanelIntegrationService> logger)
  : DeviceIntegration.DeviceIntegrationBase
{
  public override Task<ValidateConfigResponse> ValidateConfig(
    ValidateConfigRequest request, ServerCallContext context)
  {
    PanelConfig.TryRead(request.Config, out _, out var errors);
    var response = new ValidateConfigResponse { Valid = errors.Count == 0 };
    response.Errors.AddRange(errors);
    return Task.FromResult(response);
  }

  public override async Task<ProbeDeviceResponse> ProbeDevice(
    ProbeDeviceRequest request, ServerCallContext context)
  {
    var panel = Find(request.Device?.DeviceId);
    if (panel is null)
      return new ProbeDeviceResponse { Reachable = false };

    try
    {
      var reading = await client.ReadAsync(panel, context.CancellationToken);
      if (reading is null)
        return new ProbeDeviceResponse { Reachable = false };

      return new ProbeDeviceResponse
      {
        Reachable = true,
        ObservedAt = Timestamp.FromDateTime(DateTime.UtcNow),
        Features = { PanelProtocol.TelemetryFeature },
        Device = DeviceInfo(panel),
      };
    }
    catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Probing BACnet panel {DeviceId} failed", panel.DeviceId);
      return new ProbeDeviceResponse { Reachable = false };
    }
  }

  public override async Task<GetObjectsResponse> GetObjects(
    GetObjectsRequest request, ServerCallContext context)
  {
    var response = new GetObjectsResponse();
    response.Features.Add(PanelProtocol.TelemetryFeature);

    var panel = Find(request.Device?.DeviceId);
    if (panel is null)
      return response;

    try
    {
      var reading = await client.ReadAsync(panel, context.CancellationToken);
      if (reading is not null)
      {
        response.Parts.AddRange(reading.Zones.Select(zone => new DevicePart
        {
          Kind = PanelProtocol.ZonePart,
          Token = zone.Token,
          Name = zone.Name,
          Present = zone.Present,
        }));
      }
    }
    catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      // The answer is diagnostics; an unreadable panel is empty parts, not a broken RPC.
      logger.LogWarning(ex, "Reading the objects of BACnet panel {DeviceId} failed", panel.DeviceId);
    }

    return response;
  }

  public override Task<ExecuteCommandResponse> ExecuteCommand(
    ExecuteCommandRequest request, ServerCallContext context) =>
    Task.FromResult(new ExecuteCommandResponse
    {
      Accepted = false,
      Error = $"unknown command '{request.CommandId}'",
    });

  public override Task<HealthResponse> Health(
    HealthRequest request, ServerCallContext context)
  {
    var response = new HealthResponse
    {
      Ok = true,
      Version = options.Version,
      ActiveDevices = (uint)catalog.Current.Count,
      LastError = poller.LastError ?? string.Empty,
    };

    response.InvalidConfigs.AddRange(catalog.Invalid.Select(entry =>
    {
      var invalid = new InvalidDeviceConfig { DeviceId = entry.DeviceId };
      invalid.Errors.AddRange(entry.Errors);
      return invalid;
    }));

    return Task.FromResult(response);
  }

  private PanelConfig? Find(string? deviceId) =>
    string.IsNullOrEmpty(deviceId)
      ? null
      : catalog.Current.FirstOrDefault(panel =>
        string.Equals(panel.DeviceId, deviceId, StringComparison.Ordinal));

  private Struct DeviceInfo(PanelConfig panel) => new()
  {
    Fields =
    {
      ["manufacturer"] = Value.ForString("ta_vms"),
      ["model"] = Value.ForString(PanelProtocol.Kind),
      ["firmware"] = Value.ForString(options.Version),
      ["name"] = Value.ForString(panel.Name),
      ["network_key"] = Value.ForString(panel.NetworkKey),
      ["device_instance"] = Value.ForNumber(panel.DeviceInstance),
      ["network"] = Value.ForNumber(panel.Network),
      ["address"] = Value.ForString(panel.Address),
      ["host"] = Value.ForString(panel.Host),
      ["port"] = Value.ForNumber(panel.Port),
    },
  };
}
