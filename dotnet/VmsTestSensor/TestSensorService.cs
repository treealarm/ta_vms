using System.Collections.Concurrent;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Vms.Integration;
using VmsIntegration.Contracts;

namespace VmsTestSensor;

// The reference adapter: enough behaviour to exercise every method of the contract, no device
// behind it. State is per device and lives in memory; nothing is published to the map in D0.
public sealed class TestSensorService(VmsIntegrationOptions options)
  : DeviceIntegration.DeviceIntegrationBase
{
  private const string TelemetryFeature = "telemetry";
  private const long DefaultThreshold = 10;
  private const long MaxThreshold = 1000;
  private const double DeduplicationMinutes = 5;

  private static readonly TimeSpan DeduplicationWindow =
    TimeSpan.FromMinutes(DeduplicationMinutes);

  private readonly ConcurrentDictionary<string, DeviceState> _devices = new();
  // Keyed by request identity, not by command: a retry with the same request_id returns the
  // first execution's answer even if its parameters differ.
  private readonly ConcurrentDictionary<(string DeviceId, string RequestId), CommandRecord>
    _commands = new();
  // Check, execute, store and prune are one critical section, so two callers with the same
  // request_id cannot both execute; the reference adapter must not teach a race. The work is
  // in memory, so one gate for every device is enough.
  private readonly object _commandsGate = new();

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
        if (field.Key is not ("label" or "threshold" or "alarm_threshold"))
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
        !fields.TryGetValue("label", out var label) ||
        label.KindCase != Value.KindOneofCase.StringValue ||
        string.IsNullOrEmpty(label.StringValue))
    {
      errors.Add(new ConfigError
      {
        Field = "label",
        Code = "required",
        Message = "label is required",
      });
    }
    else if (label.StringValue.Length > 64)
    {
      errors.Add(new ConfigError
      {
        Field = "label",
        Code = "pattern",
        Message = "label must be at most 64 characters",
      });
    }

    if (fields is not null)
    {
      foreach (var name in new[] { "threshold", "alarm_threshold" })
      {
        if (fields.TryGetValue(name, out var value))
          CheckThreshold(name, value, errors);
      }
    }

    var response = new ValidateConfigResponse { Valid = errors.Count == 0 };
    response.Errors.AddRange(errors);
    return Task.FromResult(response);
  }

  private static void CheckThreshold(string name, Value value, List<ConfigError> errors)
  {
    if (value.KindCase != Value.KindOneofCase.NumberValue ||
        Math.Floor(value.NumberValue) != value.NumberValue)
    {
      errors.Add(new ConfigError
      {
        Field = name,
        Code = "type",
        Message = $"{name} must be an integer",
      });
    }
    else if (value.NumberValue < 0 || value.NumberValue > MaxThreshold)
    {
      errors.Add(new ConfigError
      {
        Field = name,
        Code = "range",
        Message = $"{name} must be between 0 and {MaxThreshold}",
      });
    }
  }

  public override Task<ProbeDeviceResponse> ProbeDevice(
    ProbeDeviceRequest request,
    ServerCallContext context)
  {
    var state = StateFor(request.Device?.DeviceId);

    return Task.FromResult(new ProbeDeviceResponse
    {
      Reachable = true,
      ObservedAt = Timestamp.FromDateTime(DateTime.UtcNow),
      Features = { TelemetryFeature },
      Device = DeviceInfo(state),
    });
  }

  public override Task<GetObjectsResponse> GetObjects(
    GetObjectsRequest request,
    ServerCallContext context)
  {
    var deviceId = DeviceIdOf(request.Device?.DeviceId);
    var state = StateFor(deviceId);

    return Task.FromResult(new GetObjectsResponse
    {
      Parts =
      {
        new DevicePart
        {
          Kind = "probe",
          Token = deviceId,
          Name = state.Label,
          Present = true,
        },
      },
      Features = { TelemetryFeature },
    });
  }

  public override Task<ExecuteCommandResponse> ExecuteCommand(
    ExecuteCommandRequest request,
    ServerCallContext context)
  {
    var now = DateTime.UtcNow;
    var deviceId = DeviceIdOf(request.Device?.DeviceId);
    var requestId = request.RequestId;

    if (string.IsNullOrEmpty(requestId))
    {
      // No identity, nothing to deduplicate.
      return Task.FromResult(Execute(request, deviceId));
    }

    lock (_commandsGate)
    {
      PruneCommands(now);

      if (_commands.TryGetValue((deviceId, requestId), out var stored) &&
          now - stored.At <= DeduplicationWindow)
      {
        return Task.FromResult(stored.Response.Clone());
      }

      var response = Execute(request, deviceId);
      _commands[(deviceId, requestId)] = new CommandRecord(now, response.Clone());
      return Task.FromResult(response);
    }
  }

  public override Task<DiscoverResponse> Discover(
    DiscoverRequest request,
    ServerCallContext context)
  {
    var response = new DiscoverResponse();
    response.Devices.Add(Candidate("sensor-a", DefaultThreshold));
    response.Devices.Add(Candidate("sensor-b", DefaultThreshold * 2));
    return Task.FromResult(response);
  }

  public override Task<HealthResponse> Health(
    HealthRequest request,
    ServerCallContext context) =>
    Task.FromResult(new HealthResponse
    {
      Ok = true,
      Version = options.Version,
      ActiveDevices = (uint)_devices.Count,
    });

  private ExecuteCommandResponse Execute(ExecuteCommandRequest request, string deviceId)
  {
    switch (request.CommandId)
    {
      case "ping":
        return new ExecuteCommandResponse
        {
          Accepted = true,
          Result = new Struct
          {
            Fields = { ["pong"] = Value.ForBool(true) },
          },
        };

      case "set_threshold":
        if (!TryReadThreshold(request.Params, out var threshold, out var error))
        {
          return new ExecuteCommandResponse { Accepted = false, Error = error };
        }

        _devices.AddOrUpdate(
          deviceId,
          _ => new DeviceState(deviceId, threshold),
          (_, current) => current with { Threshold = threshold });

        return new ExecuteCommandResponse
        {
          Accepted = true,
          Result = new Struct
          {
            Fields = { ["threshold"] = Value.ForNumber(threshold) },
          },
        };

      default:
        return new ExecuteCommandResponse
        {
          Accepted = false,
          Error = $"unknown command '{request.CommandId}'",
        };
    }
  }

  private static bool TryReadThreshold(Struct? parameters, out long threshold, out string error)
  {
    threshold = 0;
    error = string.Empty;

    if (parameters is null ||
        !parameters.Fields.TryGetValue("threshold", out var value) ||
        value.KindCase != Value.KindOneofCase.NumberValue ||
        Math.Floor(value.NumberValue) != value.NumberValue)
    {
      error = "params.threshold must be an integer";
      return false;
    }

    if (value.NumberValue < 0 || value.NumberValue > MaxThreshold)
    {
      error = $"params.threshold must be between 0 and {MaxThreshold}";
      return false;
    }

    threshold = (long)value.NumberValue;
    return true;
  }

  private void PruneCommands(DateTime now)
  {
    foreach (var entry in _commands)
    {
      if (now - entry.Value.At > DeduplicationWindow)
      {
        _commands.TryRemove(entry.Key, out _);
      }
    }
  }

  private DeviceState StateFor(string? deviceId) =>
    _devices.GetOrAdd(DeviceIdOf(deviceId), id => new DeviceState(id, DefaultThreshold));

  private static string DeviceIdOf(string? deviceId) =>
    string.IsNullOrEmpty(deviceId) ? "device" : deviceId;

  private Struct DeviceInfo(DeviceState state) => new()
  {
    Fields =
    {
      ["label"] = Value.ForString(state.Label),
      ["manufacturer"] = Value.ForString("ta_vms"),
      ["model"] = Value.ForString("test_sensor"),
      ["firmware"] = Value.ForString(options.Version),
      ["threshold"] = Value.ForNumber(state.Threshold),
    },
  };

  private static DiscoveredDevice Candidate(string label, long threshold) => new()
  {
    Fields = new Struct
    {
      Fields =
      {
        ["label"] = Value.ForString(label),
        ["threshold"] = Value.ForNumber(threshold),
      },
    },
  };

  private sealed record DeviceState(string Label, long Threshold);

  private sealed record CommandRecord(DateTime At, ExecuteCommandResponse Response);
}
