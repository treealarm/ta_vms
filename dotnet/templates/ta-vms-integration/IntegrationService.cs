using System.Collections.Concurrent;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Vms.Integration;
using VmsIntegration.Contracts;

namespace Company.Integration;

// The adapter's contract implementation. The sample model answers every call; replace the switch
// in Execute with the equipment's own commands, and keep ValidateConfig in step with the manifest.
public sealed class IntegrationService(
  SampleDeviceRegistry devices,
  TimeProvider time,
  VmsIntegrationOptions options) : DeviceIntegration.DeviceIntegrationBase
{
  private const string LabelField = "label";
  private const string ValueField = "value";
  private const long MaxValue = 1000;

  private static readonly TimeSpan DeduplicationWindow = TimeSpan.FromMinutes(5);

  // Keyed by request identity, not by command: a retry with the same request_id returns the first
  // execution's answer even when its parameters differ.
  private readonly ConcurrentDictionary<(string DeviceId, string RequestId), CommandRecord>
    _commands = new();

  // Check, execute, store and prune are one critical section, so two callers with the same
  // request_id cannot both execute.
  private readonly object _commandsGate = new();

  /// <summary>Raised after a command changed a device's reading.</summary>
  public event Action<string>? StateChanged;

  public override Task<ValidateConfigResponse> ValidateConfig(
    ValidateConfigRequest request,
    ServerCallContext context)
  {
    var fields = request.Config?.Fields;
    var errors = new List<ConfigError>();

    if (fields is not null)
    {
      foreach (var field in fields)
      {
        if (field.Key is not (LabelField or ValueField))
        {
          errors.Add(new ConfigError
          {
            Field = field.Key,
            Code = "unknown_field",
            Message = $"field '{field.Key}' is not declared by this kind",
          });
        }
      }
    }

    if (fields is null ||
        !fields.TryGetValue(LabelField, out var label) ||
        label.KindCase != Value.KindOneofCase.StringValue ||
        string.IsNullOrEmpty(label.StringValue))
    {
      errors.Add(new ConfigError
      {
        Field = LabelField,
        Code = "required",
        Message = "label is required",
      });
    }
    else if (label.StringValue.Length > 64)
    {
      errors.Add(new ConfigError
      {
        Field = LabelField,
        Code = "pattern",
        Message = "label must be at most 64 characters",
      });
    }

    if (fields is not null && fields.TryGetValue(ValueField, out var value))
    {
      if (value.KindCase != Value.KindOneofCase.NumberValue ||
          Math.Floor(value.NumberValue) != value.NumberValue)
      {
        errors.Add(new ConfigError
        {
          Field = ValueField,
          Code = "type",
          Message = "value must be an integer",
        });
      }
      else if (value.NumberValue < 0 || value.NumberValue > MaxValue)
      {
        errors.Add(new ConfigError
        {
          Field = ValueField,
          Code = "range",
          Message = $"value must be between 0 and {MaxValue}",
        });
      }
    }

    var response = new ValidateConfigResponse { Valid = errors.Count == 0 };
    response.Errors.AddRange(errors);
    return Task.FromResult(response);
  }

  public override Task<ProbeDeviceResponse> ProbeDevice(
    ProbeDeviceRequest request,
    ServerCallContext context)
  {
    var deviceId = request.Device?.DeviceId ?? string.Empty;
    if (!devices.TryGet(deviceId, out _))
      return Task.FromResult(new ProbeDeviceResponse { Reachable = false });

    return Task.FromResult(new ProbeDeviceResponse
    {
      Reachable = true,
      ObservedAt = Timestamp.FromDateTimeOffset(time.GetUtcNow()),
      Features = { SampleDeviceRegistry.TelemetryFeature },
      Device = devices.DeviceInfo(deviceId, options.Version),
    });
  }

  public override Task<GetObjectsResponse> GetObjects(
    GetObjectsRequest request,
    ServerCallContext context)
  {
    var deviceId = request.Device?.DeviceId ?? string.Empty;
    var response = new GetObjectsResponse
    {
      Features = { SampleDeviceRegistry.TelemetryFeature },
    };

    if (devices.TryGet(deviceId, out _))
      response.Parts.Add(new DevicePart
      {
        Kind = SampleDeviceRegistry.SensorPart,
        Token = SampleDeviceRegistry.SensorPart,
        Name = devices.Part(deviceId).Name,
        Present = true,
      });

    return Task.FromResult(response);
  }

  public override Task<ExecuteCommandResponse> ExecuteCommand(
    ExecuteCommandRequest request,
    ServerCallContext context)
  {
    var deviceId = request.Device?.DeviceId ?? string.Empty;
    var requestId = request.RequestId;

    if (string.IsNullOrEmpty(requestId))
    {
      // No identity, nothing to deduplicate.
      var (answer, didChange) = Execute(request, deviceId);
      if (didChange)
        StateChanged?.Invoke(deviceId);
      return Task.FromResult(answer);
    }

    bool changed;
    ExecuteCommandResponse response;
    lock (_commandsGate)
    {
      var now = time.GetUtcNow();
      PruneCommands(now);

      if (_commands.TryGetValue((deviceId, requestId), out var stored) &&
          now - stored.At <= DeduplicationWindow)
      {
        return Task.FromResult(stored.Response.Clone());
      }

      (response, changed) = Execute(request, deviceId);
      _commands[(deviceId, requestId)] = new CommandRecord(now, response.Clone());
    }

    if (changed)
      StateChanged?.Invoke(deviceId);

    return Task.FromResult(response);
  }

  public override Task<HealthResponse> Health(HealthRequest request, ServerCallContext context) =>
    Task.FromResult(new HealthResponse
    {
      Ok = true,
      Version = options.Version,
      ActiveDevices = (uint)devices.EnabledCount,
    });

  private (ExecuteCommandResponse Response, bool Changed) Execute(
    ExecuteCommandRequest request,
    string deviceId)
  {
    if (!devices.TryGet(deviceId, out var device))
    {
      return (Refused($"unknown device '{deviceId}'"), false);
    }

    if (!device.Enabled)
    {
      return (Refused($"device '{deviceId}' is disabled"), false);
    }

    switch (request.CommandId)
    {
      case "ping":
        return (new ExecuteCommandResponse
        {
          Accepted = true,
          Result = new Struct
          {
            Fields = { ["pong"] = Value.ForBool(true) },
          },
        }, false);

      case "set_value":
        if (!TryReadValue(request.Params, out var value, out var error))
          return (Refused(error), false);

        if (!devices.TrySetValue(deviceId, value, out var changed))
          return (Refused($"unknown device '{deviceId}'"), false);

        return (new ExecuteCommandResponse
        {
          Accepted = true,
          Result = new Struct
          {
            Fields =
            {
              [ValueField] = Value.ForNumber(value),
              ["state"] = Value.ForString(devices.StateCode(deviceId)),
            },
          },
        }, changed);

      default:
        return (Refused($"unknown command '{request.CommandId}'"), false);
    }
  }

  private static bool TryReadValue(Struct? parameters, out long value, out string error)
  {
    value = 0;
    error = string.Empty;

    if (parameters is null ||
        !parameters.Fields.TryGetValue(ValueField, out var field) ||
        field.KindCase != Value.KindOneofCase.NumberValue ||
        Math.Floor(field.NumberValue) != field.NumberValue)
    {
      error = $"params.{ValueField} must be an integer";
      return false;
    }

    if (field.NumberValue < 0 || field.NumberValue > MaxValue)
    {
      error = $"params.{ValueField} must be between 0 and {MaxValue}";
      return false;
    }

    value = (long)field.NumberValue;
    return true;
  }

  private void PruneCommands(DateTimeOffset now)
  {
    foreach (var entry in _commands)
    {
      if (now - entry.Value.At > DeduplicationWindow)
        _commands.TryRemove(entry.Key, out _);
    }
  }

  private static ExecuteCommandResponse Refused(string error) =>
    new() { Accepted = false, Error = error };

  private sealed record CommandRecord(DateTimeOffset At, ExecuteCommandResponse Response);
}
