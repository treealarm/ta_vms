using System.Text.Json;

namespace VmsBacnet;

public static class PanelProtocol
{
  public const string SourceKind = "bacnet";
  public const string ZonePart = "zone";
}

/// <summary>One zone of a panel, as the map's part manifest states it.</summary>
public sealed record DeviceSnapshotPart(
  string Kind,
  string Token,
  string? IdleState,
  object? Contact,
  object? Active,
  bool Present,
  string? Name,
  string? State);

/// <summary>
/// A panel's whole manifest and current zone states in one message. There is no device-event for
/// BACnet: the poller's complete snapshot is the only thing the map receives.
/// </summary>
public sealed record DeviceSnapshotPayload(
  string SourceKind,
  string SourceId,
  bool Reachable,
  DateTimeOffset ObservedAt,
  object? Device,
  IReadOnlyList<DeviceSnapshotPart> Parts,
  string? Name);

internal sealed record DeviceSnapshotWire(
  string SourceKind,
  string SourceId,
  bool Reachable,
  DateTimeOffset ObservedAt,
  string Epoch,
  object? Device,
  IReadOnlyList<DeviceSnapshotPart> Parts,
  string? Name);

internal static class DeviceJson
{
  public static readonly JsonSerializerOptions Options =
    new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

  public static JsonElement Element(object value) =>
    JsonSerializer.SerializeToElement(value, Options);
}
