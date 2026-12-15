using System.Collections.Concurrent;
using Google.Protobuf.WellKnownTypes;
using VmsIntegration.Contracts;

namespace Company.Integration;

/// <summary>One sample device: the configuration the registry gave it and the reading in memory.</summary>
public sealed record SampleDevice(
  string Id,
  string Label,
  long Value,
  bool Enabled,
  string Generation,
  ulong ConfigRevision);

/// <summary>
/// One state transition, captured while the command runs. The poller publishes this snapshot, not
/// the device's later state, so a command that follows quickly cannot rewrite the transition.
/// </summary>
public sealed record DeviceTransition(
  string DeviceId,
  string State,
  string Generation,
  ulong ConfigRevision);

/// <summary>
/// The adapter's device model, standing in for a real protocol. Replace this class (and
/// <see cref="SamplePoller"/>) with the code that talks to the equipment; the contract, the
/// manifest and the SDK stay as they are.
/// </summary>
public sealed class SampleDeviceRegistry
{
  public const string SensorPart = "sensor";
  public const string TelemetryFeature = "telemetry";
  public const string OkState = "SAMPLE_OK";
  public const string AlarmState = "SAMPLE_ALARM";

  /// <summary>The sample model's own rule; a real adapter reads this from the device.</summary>
  public const long AlarmValue = 500;

  private readonly ConcurrentDictionary<string, SampleDevice> _devices = new(StringComparer.Ordinal);

  /// <summary>Replaces the set with the registry's answer, keeping each device's runtime value.</summary>
  public void Apply(IReadOnlyList<IntegrationDevice> devices)
  {
    ArgumentNullException.ThrowIfNull(devices);

    var seen = new HashSet<string>(StringComparer.Ordinal);

    foreach (var device in devices)
    {
      var summary = device.Summary;
      seen.Add(summary.Id);

      var label = Text(device.Fields, "label") ?? summary.Id;
      var initialValue = Number(device.Fields, "value") ?? 0;

      _devices.AddOrUpdate(
        summary.Id,
        _ => new SampleDevice(
          summary.Id, label, initialValue, summary.Enabled, summary.Generation, summary.ConfigRevision),
        (_, current) => current with
        {
          Label = label,
          Enabled = summary.Enabled,
          Generation = summary.Generation,
          ConfigRevision = summary.ConfigRevision,
        });
    }

    foreach (var id in _devices.Keys.Where(id => !seen.Contains(id)))
      _devices.TryRemove(id, out _);
  }

  public bool TryGet(string deviceId, out SampleDevice device) =>
    _devices.TryGetValue(deviceId, out device!);

  /// <summary>
  /// Sets the reading. <paramref name="changed"/> is false when the device already reports the
  /// value: the command was accepted, but there is no transition to publish. The returned record is
  /// the state as it was after the write, so the caller captures the transition atomically.
  /// </summary>
  public bool TrySetValue(
    string deviceId,
    long value,
    out bool changed,
    out SampleDevice updated)
  {
    changed = false;

    while (_devices.TryGetValue(deviceId, out var current))
    {
      if (current.Value == value)
      {
        updated = current;
        return true;
      }

      var next = current with { Value = value };
      if (_devices.TryUpdate(deviceId, next, current))
      {
        changed = true;
        updated = next;
        return true;
      }
    }

    updated = null!;
    return false;
  }

  public string StateCode(string deviceId) =>
    TryGet(deviceId, out var device) ? StateOf(device.Value) : OkState;

  public static string StateOf(long value) => value >= AlarmValue ? AlarmState : OkState;

  /// <summary>The transition a command left behind; immutable once captured.</summary>
  public static DeviceTransition Transition(SampleDevice device) =>
    new(device.Id, StateOf(device.Value), device.Generation, device.ConfigRevision);

  public int EnabledCount => _devices.Values.Count(device => device.Enabled);

  public IReadOnlyList<string> EnabledIds =>
    _devices.Values.Where(device => device.Enabled).Select(device => device.Id).ToList();

  /// <summary>One device's report: its single <c>sensor</c> part and its current state.</summary>
  public DeviceStatePart Part(string deviceId) =>
    new(
      SensorPart,
      SensorPart,
      Name: TryGet(deviceId, out var device) ? device.Label : deviceId,
      State: StateCode(deviceId));

  /// <summary>The snapshot the poller publishes; it never creates a device on the map.</summary>
  public DeviceSnapshotReport Snapshot(string deviceId)
  {
    TryGet(deviceId, out var device);
    return new DeviceSnapshotReport(
      Kind: IntegrationHost.Kind,
      DeviceId: deviceId,
      Reachable: true,
      Parts: [Part(deviceId)],
      Features: [TelemetryFeature],
      Generation: device?.Generation,
      ConfigRevision: device?.ConfigRevision ?? 0);
  }

  /// <summary>The manufacturer/model/firmware block <c>ProbeDevice</c> may return.</summary>
  public Struct DeviceInfo(string deviceId, string version)
  {
    TryGet(deviceId, out var device);
    return new Struct
    {
      Fields =
      {
        ["label"] = Value.ForString(device?.Label ?? deviceId),
        ["manufacturer"] = Value.ForString("ta_vms"),
        ["model"] = Value.ForString("sample"),
        ["firmware"] = Value.ForString(version),
        ["value"] = Value.ForNumber(device?.Value ?? 0),
        ["state"] = Value.ForString(StateCode(deviceId)),
      },
    };
  }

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
}
