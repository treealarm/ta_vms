using System.Collections.Concurrent;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Vms.Integration;
using VmsIntegration.Contracts;

namespace VmsTestSensor;

// The reference adapter: enough behaviour to exercise every method of the contract, no device
// behind it. State is per device and lives in memory; the configuration, and therefore the set of
// devices, comes from VmsCfg through the SDK's device source.
public sealed class TestSensorService(VmsIntegrationOptions options)
  : DeviceIntegration.DeviceIntegrationBase
{
  public const string TelemetryFeature = "telemetry";
  public const string ProbePart = "probe";
  public const string OkState = "TEST_SENSOR_OK";
  public const string OpenState = "TEST_SENSOR_OPEN";
  public const string AlarmState = "TEST_SENSOR_ALARM";

  private const string LabelField = "label";
  private const string ThresholdField = "threshold";
  private const string AlarmThresholdField = "alarm_threshold";
  private const string ValueField = "value";

  private const long DefaultThreshold = 10;
  private const long DefaultAlarmThreshold = 500;
  private const long MaxValue = 1000;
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

  /// <summary>Raised after a command changed a device's reading or threshold.</summary>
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
        if (field.Key is not (LabelField or ThresholdField or AlarmThresholdField))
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

    if (fields is not null)
    {
      foreach (var name in new[] { ThresholdField, AlarmThresholdField })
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
    else if (value.NumberValue < 0 || value.NumberValue > MaxValue)
    {
      errors.Add(new ConfigError
      {
        Field = name,
        Code = "range",
        Message = $"{name} must be between 0 and {MaxValue}",
      });
    }
  }

  /// <summary>
  /// Replaces the set of devices with the registry's answer, keeping the readings of the ones
  /// that are still configured. A device that lost its configuration is forgotten with its state.
  /// </summary>
  public void ApplyConfiguration(IReadOnlyList<IntegrationDevice> devices)
  {
    var seen = new HashSet<string>(StringComparer.Ordinal);

    foreach (var device in devices)
    {
      var id = device.Summary.Id;
      seen.Add(id);

      var label = Text(device.Fields, LabelField) ?? id;
      var threshold = Number(device.Fields, ThresholdField) ?? DefaultThreshold;
      var alarmThreshold = Number(device.Fields, AlarmThresholdField) ?? DefaultAlarmThreshold;

      _devices.AddOrUpdate(
        id,
        _ => new DeviceState(label, threshold, alarmThreshold, Value: 0),
        (_, current) => current with
        {
          Label = label,
          Threshold = threshold,
          AlarmThreshold = alarmThreshold,
        });
    }

    foreach (var id in _devices.Keys.Where(id => !seen.Contains(id)))
      _devices.TryRemove(id, out _);
  }

  /// <summary>The state code the reading implies, for the snapshot and the event.</summary>
  public string StateCode(string deviceId)
  {
    var state = StateFor(deviceId);
    if (state.Value >= state.AlarmThreshold)
      return AlarmState;
    return state.Value >= state.Threshold ? OpenState : OkState;
  }

  /// <summary>One device's whole report: its single <c>probe</c> part and its current state.</summary>
  public DeviceStatePart ProbeState(string deviceId)
  {
    var state = StateFor(deviceId);
    return new DeviceStatePart(ProbePart, deviceId, state.Label, StateCode(deviceId));
  }

  public override Task<ProbeDeviceResponse> ProbeDevice(
    ProbeDeviceRequest request,
    ServerCallContext context)
  {
    var deviceId = DeviceIdOf(request.Device?.DeviceId);
    var state = StateFor(deviceId);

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
          Kind = ProbePart,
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
      var response = Execute(request, deviceId);
      RaiseIfChanged(response, deviceId);
      return Task.FromResult(response);
    }

    bool changed;
    ExecuteCommandResponse answer;
    lock (_commandsGate)
    {
      PruneCommands(now);

      if (_commands.TryGetValue((deviceId, requestId), out var stored) &&
          now - stored.At <= DeduplicationWindow)
      {
        return Task.FromResult(stored.Response.Clone());
      }

      answer = Execute(request, deviceId);
      changed = answer.Accepted
                && request.CommandId is "set_value" or "set_threshold";
      _commands[(deviceId, requestId)] = new CommandRecord(now, answer.Clone());
    }

    if (changed)
      StateChanged?.Invoke(deviceId);

    return Task.FromResult(answer);
  }

  private void RaiseIfChanged(ExecuteCommandResponse response, string deviceId)
  {
    // The parameterless path is used by nothing but a diagnostic probe; raising for every accepted
    // command there keeps it honest without tracking what changed.
    if (response.Accepted)
      StateChanged?.Invoke(deviceId);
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
        if (!TryRead(request.Params, ThresholdField, out var threshold, out var thresholdError))
          return new ExecuteCommandResponse { Accepted = false, Error = thresholdError };

        _devices.AddOrUpdate(
          deviceId,
          _ => new DeviceState(deviceId, threshold, DefaultAlarmThreshold, Value: 0),
          (_, current) => current with { Threshold = threshold });

        return new ExecuteCommandResponse
        {
          Accepted = true,
          Result = new Struct
          {
            Fields = { [ThresholdField] = Value.ForNumber(threshold) },
          },
        };

      case "set_value":
        if (!TryRead(request.Params, ValueField, out var value, out var valueError))
          return new ExecuteCommandResponse { Accepted = false, Error = valueError };

        _devices.AddOrUpdate(
          deviceId,
          _ => new DeviceState(deviceId, DefaultThreshold, DefaultAlarmThreshold, value),
          (_, current) => current with { Value = value });

        return new ExecuteCommandResponse
        {
          Accepted = true,
          Result = new Struct
          {
            Fields = { [ValueField] = Value.ForNumber(value), ["state"] = Value.ForString(StateCode(deviceId)) },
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

  private static bool TryRead(
    Struct? parameters, string name, out long value, out string error)
  {
    value = 0;
    error = string.Empty;

    if (parameters is null ||
        !parameters.Fields.TryGetValue(name, out var field) ||
        field.KindCase != Value.KindOneofCase.NumberValue ||
        Math.Floor(field.NumberValue) != field.NumberValue)
    {
      error = $"params.{name} must be an integer";
      return false;
    }

    if (field.NumberValue < 0 || field.NumberValue > MaxValue)
    {
      error = $"params.{name} must be between 0 and {MaxValue}";
      return false;
    }

    value = (long)field.NumberValue;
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
    _devices.GetOrAdd(DeviceIdOf(deviceId), id =>
      new DeviceState(id, DefaultThreshold, DefaultAlarmThreshold, Value: 0));

  private static string DeviceIdOf(string? deviceId) =>
    string.IsNullOrEmpty(deviceId) ? "device" : deviceId;

  private static string? Text(Struct? fields, string name) =>
    fields is not null && fields.Fields.TryGetValue(name, out var value) &&
    value.KindCase == Value.KindOneofCase.StringValue
      ? value.StringValue
      : null;

  private static long? Number(Struct? fields, string name) =>
    fields is not null && fields.Fields.TryGetValue(name, out var value) &&
    value.KindCase == Value.KindOneofCase.NumberValue &&
    Math.Floor(value.NumberValue) == value.NumberValue
      ? (long)value.NumberValue
      : null;

  private Struct DeviceInfo(DeviceState state) => new()
  {
    Fields =
    {
      [LabelField] = Value.ForString(state.Label),
      ["manufacturer"] = Value.ForString("ta_vms"),
      ["model"] = Value.ForString("test_sensor"),
      ["firmware"] = Value.ForString(options.Version),
      [ThresholdField] = Value.ForNumber(state.Threshold),
      [AlarmThresholdField] = Value.ForNumber(state.AlarmThreshold),
      [ValueField] = Value.ForNumber(state.Value),
    },
  };

  private static DiscoveredDevice Candidate(string label, long threshold) => new()
  {
    Fields = new Struct
    {
      Fields =
      {
        [LabelField] = Value.ForString(label),
        [ThresholdField] = Value.ForNumber(threshold),
      },
    },
  };

  private sealed record DeviceState(
    string Label, long Threshold, long AlarmThreshold, long Value);

  private sealed record CommandRecord(DateTime At, ExecuteCommandResponse Response);
}
