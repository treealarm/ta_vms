using System.Text.Json;
using System.Text.Json.Serialization;

namespace VmsJournal;

/// <summary>
/// One immutable revision of a retention episode. The projected end is carried with every
/// revision: expiration has no record of its own and the receiver computes it from this value and
/// its clock.
/// </summary>
public sealed record RetentionEpisodeSnapshot(
  string EventUuid,
  string EventId,
  string CameraId,
  string? StreamName,
  DateTime AlarmStartTs,
  DateTime AlarmEndTs,
  DateTime ExpectedEndTs,
  string? ObjectId,
  string? Trigger,
  bool RaiseAlarm,
  int PreRecordSeconds,
  int PostRecordSeconds,
  long Revision);

/// <summary>One immutable revision of a source outage interval.</summary>
public sealed record SourceOutageSnapshot(
  string OutageUid,
  string CameraId,
  string StreamName,
  DateTime StartedTs,
  DateTime? EndedTs,
  string Cause,
  string State,
  long FilledMs,
  int Attempts,
  string Message,
  long Revision);

/// <summary>
/// Final deletion marker. A late fact naming the tombstoned object is rejected with this explicit
/// result instead of resurrecting it.
/// </summary>
public sealed record JournalTombstoneSnapshot(
  string TargetKind,
  string TargetUuid,
  string Result);

public static class JournalSnapshots
{
  public static readonly JsonSerializerOptions CanonicalJson = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    PropertyNameCaseInsensitive = true,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
  };

  public static byte[] SerializeRetention(RetentionEpisodeSnapshot snapshot) =>
    Serialize(snapshot);

  public static byte[] SerializeOutage(SourceOutageSnapshot snapshot) =>
    Serialize(snapshot);

  public static byte[] SerializeTombstone(JournalTombstoneSnapshot snapshot) =>
    Serialize(snapshot);

  private static byte[] Serialize<T>(T snapshot)
  {
    var copy = snapshot;
    return JsonSerializer.SerializeToUtf8Bytes(copy, CanonicalJson);
  }

  public static RetentionEpisodeSnapshot DeserializeRetention(byte[] payload) =>
    JsonSerializer.Deserialize<RetentionEpisodeSnapshot>(payload, CanonicalJson)
    ?? throw new InvalidDataException("empty retention snapshot");

  public static SourceOutageSnapshot DeserializeOutage(byte[] payload) =>
    JsonSerializer.Deserialize<SourceOutageSnapshot>(payload, CanonicalJson)
    ?? throw new InvalidDataException("empty outage snapshot");

  public static JournalTombstoneSnapshot DeserializeTombstone(byte[] payload) =>
    JsonSerializer.Deserialize<JournalTombstoneSnapshot>(payload, CanonicalJson)
    ?? throw new InvalidDataException("empty tombstone snapshot");

  public static string NormalizeGuid(string value)
  {
    if (!Guid.TryParse(value, out var parsed))
      throw new InvalidDataException($"'{value}' is not a UUID");
    return parsed.ToString("D");
  }

  public static DateTime NormalizeUtc(DateTime value) =>
    value.Kind switch
    {
      DateTimeKind.Utc => value,
      DateTimeKind.Local => value.ToUniversalTime(),
      _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
