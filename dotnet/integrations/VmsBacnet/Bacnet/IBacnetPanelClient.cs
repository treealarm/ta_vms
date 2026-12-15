namespace VmsBacnet.Bacnet;

/// <summary>One zone as a complete panel read reported it.</summary>
public sealed record ZoneReading(string Token, string Name, string? State, bool Present);

/// <summary>A complete panel reading. A partial read is not one: the client returns null or throws.</summary>
public sealed record PanelReading(string Name, IReadOnlyList<ZoneReading> Zones);

public interface IBacnetPanelClient
{
  Task<PanelReading?> ReadAsync(PanelConfig panel, CancellationToken ct);
}
