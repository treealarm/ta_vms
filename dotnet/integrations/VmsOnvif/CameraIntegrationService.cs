using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using OnvifLib;
using Vms.Integration;
using VmsIntegration.Contracts;

namespace VmsOnvif;

/// <summary>
/// The adapter's side of the device-integration contract. It is read-only diagnostics over the
/// camera pipeline: probing asks the same reachability check the map uses, object lists come from
/// the I/O presence cache, and no command is declared. The camera model itself stays owned by the
/// platform and its typed configuration is validated by VmsCfg.
/// </summary>
public sealed class CameraIntegrationService(
  CameraReachabilityProbe reachability,
  IDeviceIoPresence presence,
  DeviceIdentityCache identities,
  VmsIntegrationOptions options,
  TimeProvider clock,
  ILogger<CameraIntegrationService> logger)
  : DeviceIntegration.DeviceIntegrationBase
{
  public override Task<ValidateConfigResponse> ValidateConfig(
    ValidateConfigRequest request, ServerCallContext context)
  {
    // The camera schema is typed and lives in VmsCfg; the generic contract only has to reject
    // fields this adapter does not own.
    if (request.Config is null || request.Config.Fields.Count == 0)
      return Task.FromResult(new ValidateConfigResponse { Valid = true });

    var response = new ValidateConfigResponse { Valid = false };
    response.Errors.AddRange(request.Config.Fields.Keys.Select(field => new ConfigError
    {
      Field = field,
      Code = "unknown_field",
      Message = $"camera configuration is typed and validated by VmsCfg; unknown field '{field}'",
    }));
    return Task.FromResult(response);
  }

  public override async Task<ProbeDeviceResponse> ProbeDevice(
    ProbeDeviceRequest request, ServerCallContext context)
  {
    var deviceId = request.Device?.DeviceId;
    if (string.IsNullOrWhiteSpace(deviceId))
      return Unreachable(ReachabilityResult.Unknown, string.Empty);

    try
    {
      var result = await reachability.ProbeAsync(deviceId, context.CancellationToken);
      if (result != ReachabilityResult.Reachable)
        return Unreachable(result, deviceId);

      // Features deliberately stay empty: the manifest's kind features describe what the adapter
      // can handle, not what this camera was confirmed to support. The contract's repeated string
      // cannot say "unknown" apart from "unsupported", so empty means unconfirmed.
      return new ProbeDeviceResponse
      {
        Reachable = true,
        ObservedAt = Timestamp.FromDateTime(clock.GetUtcNow().UtcDateTime),
      };
    }
    catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Probing camera {DeviceId} failed", deviceId);
      return new ProbeDeviceResponse { Reachable = false };
    }
  }

  public override Task<GetObjectsResponse> GetObjects(
    GetObjectsRequest request, ServerCallContext context)
  {
    var response = new GetObjectsResponse();
    // Features stay empty for the same reason as in ProbeDevice: no confirmed per-device source
    // exists yet, and the kind's feature list is not a fact about this camera.
    var deviceId = request.Device?.DeviceId;
    if (string.IsNullOrWhiteSpace(deviceId))
      return Task.FromResult(response);

    AddParts(response, deviceId, DeviceIoKind.DigitalInput, "digital_input");
    AddParts(response, deviceId, DeviceIoKind.Relay, "relay");
    return Task.FromResult(response);
  }

  public override Task<ExecuteCommandResponse> ExecuteCommand(
    ExecuteCommandRequest request, ServerCallContext context) =>
    Task.FromResult(new ExecuteCommandResponse
    {
      Accepted = false,
      Error = $"unknown command '{request.CommandId}'",
    });

  public override Task<HealthResponse> Health(
    HealthRequest request, ServerCallContext context) =>
    // ActiveDevices is the number of cameras known to the last successful discovery sweep, not
    // the number reachable right now; one camera being offline does not make the adapter unhealthy.
    Task.FromResult(new HealthResponse
    {
      Ok = true,
      Version = options.Version,
      ActiveDevices = (uint)identities.Count,
      LastError = string.Empty,
    });

  private ProbeDeviceResponse Unreachable(ReachabilityResult result, string deviceId)
  {
    switch (result)
    {
      case ReachabilityResult.Unreachable:
        logger.LogDebug("Camera {DeviceId} did not answer", deviceId);
        break;
      case ReachabilityResult.NoOnvif:
        logger.LogDebug("Camera {DeviceId} has no ONVIF connection configured", deviceId);
        break;
      default:
        logger.LogDebug("Camera {DeviceId} reachability is unknown", deviceId);
        break;
    }

    return new ProbeDeviceResponse { Reachable = false };
  }

  private void AddParts(
    GetObjectsResponse response, string deviceId, DeviceIoKind kind, string kindName)
  {
    // Passive read: the cache is replaced by each successful report, so a part that disappeared
    // from a later camera answer is no longer returned. An unread or empty list both mean no parts.
    var devices = presence.TryGetDevices(deviceId, kind);
    if (devices is null)
      return;

    foreach (var device in devices)
    {
      response.Parts.Add(new DevicePart
      {
        Kind = kindName,
        Token = device.Token,
        Name = device.Token,
        Present = true,
      });
    }
  }
}
