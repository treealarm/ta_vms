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

/// <summary>
/// Marker of changes dropped by the source because the outbound storage budget was exhausted.
/// It carries the local change range and reason, never the lost content.
/// </summary>
public sealed record JournalGapSnapshot(
  string MembershipId,
  string Producer,
  string Receiver,
  string Partition,
  long FirstLocalChange,
  long LastLocalChange,
  long Count,
  string Reason,
  DateTime FirstAtUtc,
  DateTime LastAtUtc);

/// <summary>History observation sent up from a Node's local reactions handler (47e §2). Site
/// records it as history only; it never triggers a physical action back.</summary>
public sealed record ReactionFactSnapshot(
  string Kind,
  string DeliveryKey,
  string SourceKind,
  string SourceId,
  string PartKind,
  string PartToken,
  string? Contact,
  bool? Active,
  string Transition,
  DateTime OccurredAt,
  string ParametersJson,
  string Scope = "local",
  string? SubscriptionId = null,
  int RuleVersion = 0,
  string? AlarmKey = null,
  string? AlarmKind = null,
  string? State = null,
  string? ObjectId = null,
  string? CameraId = null);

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

  public static byte[] SerializeGap(JournalGapSnapshot snapshot) =>
    Serialize(snapshot);

  public static byte[] SerializeReaction(ReactionFactSnapshot snapshot) =>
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

  public static JournalGapSnapshot DeserializeGap(byte[] payload) =>
    JsonSerializer.Deserialize<JournalGapSnapshot>(payload, CanonicalJson)
    ?? throw new InvalidDataException("empty gap snapshot");

  public static ReactionFactSnapshot DeserializeReaction(byte[] payload) =>
    JsonSerializer.Deserialize<ReactionFactSnapshot>(payload, CanonicalJson)
    ?? throw new InvalidDataException("empty reaction fact snapshot");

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

  /// <summary>
  /// Validates that a complete snapshot decodes for its declared fact kind and agrees with the
  /// envelope (UUID, revision, target kind). A schema error stops the receiving stream.
  /// </summary>
  public static void ValidateFact(string factKind, Guid factUuid, long factRevision, byte[] payload)
  {
    switch (factKind)
    {
      case JournalFactKinds.RetentionEpisode:
      {
        var snapshot = DeserializeRetention(payload);
        RequireUuid(snapshot.EventUuid, factUuid, "retention event_uuid");
        if (snapshot.Revision != factRevision)
          throw new InvalidDataException("retention snapshot revision does not match the envelope");
        if (string.IsNullOrWhiteSpace(snapshot.EventId) || string.IsNullOrWhiteSpace(snapshot.CameraId))
          throw new InvalidDataException("retention snapshot is missing event_id or camera_id");
        if (snapshot.ExpectedEndTs != NormalizeUtc(snapshot.AlarmEndTs).AddSeconds(snapshot.PostRecordSeconds))
          throw new InvalidDataException("retention snapshot expected_end_ts does not match alarm_end_ts + post_record_seconds");
        break;
      }
      case JournalFactKinds.SourceOutage:
      {
        var snapshot = DeserializeOutage(payload);
        RequireUuid(snapshot.OutageUid, factUuid, "outage_uuid");
        if (snapshot.Revision != factRevision)
          throw new InvalidDataException("outage snapshot revision does not match the envelope");
        if (string.IsNullOrWhiteSpace(snapshot.CameraId) || string.IsNullOrWhiteSpace(snapshot.Cause))
          throw new InvalidDataException("outage snapshot is missing camera_id or cause");
        break;
      }
      case JournalFactKinds.RetentionTombstone:
      case JournalFactKinds.SourceOutageTombstone:
      {
        var snapshot = DeserializeTombstone(payload);
        RequireUuid(snapshot.TargetUuid, factUuid, "tombstone target_uuid");
        var expected = factKind == JournalFactKinds.RetentionTombstone
          ? JournalFactKinds.RetentionEpisode
          : JournalFactKinds.SourceOutage;
        if (!string.Equals(snapshot.TargetKind, expected, StringComparison.Ordinal))
          throw new InvalidDataException("tombstone target_kind does not match its fact kind");
        if (string.IsNullOrWhiteSpace(snapshot.Result))
          throw new InvalidDataException("tombstone result is missing");
        break;
      }
      case JournalFactKinds.JournalGap:
      {
        var snapshot = DeserializeGap(payload);
        if (snapshot.Count <= 0 || string.IsNullOrWhiteSpace(snapshot.Reason))
          throw new InvalidDataException("gap snapshot is missing its count or reason");
        if (snapshot.FirstLocalChange <= 0 || snapshot.LastLocalChange < snapshot.FirstLocalChange)
          throw new InvalidDataException("gap snapshot local change range is invalid");
        if (snapshot.LastAtUtc < snapshot.FirstAtUtc)
          throw new InvalidDataException("gap snapshot time range is invalid");
        if (string.IsNullOrWhiteSpace(snapshot.MembershipId) ||
            string.IsNullOrWhiteSpace(snapshot.Producer) ||
            string.IsNullOrWhiteSpace(snapshot.Partition))
          throw new InvalidDataException("gap snapshot stream identity is incomplete");
        break;
      }
      case JournalFactKinds.ReactionFact:
      {
        var snapshot = DeserializeReaction(payload);
        if (string.IsNullOrWhiteSpace(snapshot.Kind) ||
            string.IsNullOrWhiteSpace(snapshot.DeliveryKey) ||
            string.IsNullOrWhiteSpace(snapshot.SourceId))
          throw new InvalidDataException("reaction fact snapshot is missing its identity");
        break;
      }
      default:
        throw new InvalidDataException($"unknown journal fact kind '{factKind}'");
    }
  }

  private static void RequireUuid(string? value, Guid expected, string field)
  {
    if (!Guid.TryParse(value, out var parsed) || parsed != expected)
      throw new InvalidDataException($"{field} does not match the envelope UUID");
  }
}
