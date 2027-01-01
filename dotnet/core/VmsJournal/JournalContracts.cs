using Google.Protobuf.WellKnownTypes;
using ProtoJournal = Vms.Journal;

namespace VmsJournal;

/// <summary>One immutable outbound journal entry (or one verified part of a larger fact).</summary>
public sealed record JournalEntry(
  ulong Seq,
  Guid ChangeUid,
  string FactKind,
  Guid FactUuid,
  long FactRevision,
  byte[] Payload,
  string PartSha256,
  string PayloadSha256,
  ulong TotalLength,
  uint PartIndex,
  uint PartCount,
  DateTime OccurredAtUtc,
  ulong SourceSessionNumber,
  ulong AssignmentRevision,
  ulong ConfigGeneration,
  string TargetParent,
  string Epoch,
  string Origin);

public sealed record JournalBatch(
  JournalStreamKey Stream,
  IReadOnlyList<JournalEntry> Entries,
  ulong DeliverySessionNumber,
  ulong FromSeq = 0,
  ulong NextSeq = 0,
  bool HasMore = false);

public sealed record JournalAck(
  JournalStreamKey Stream,
  ulong AckSeq,
  ulong ExpectedSeq,
  bool Gap = false,
  bool Quarantined = false,
  string Detail = "",
  bool SchemaError = false,
  bool RecoveryRequired = false,
  string RecoveryDetail = "");

public enum JournalBarrierDecision
{
  Applied,
  Unchanged,
  RejectedStale,
  RejectedReopen,
}

public static class JournalBarrierRules
{
  /// <summary>
  /// A barrier is monotonic per membership: a lower session number can never replace a higher
  /// one, and <c>allowed=false</c> is irreversible for its number. A newer number may be allowed
  /// or disallowed right away.
  /// </summary>
  public static JournalBarrierDecision Evaluate(
    ulong currentSession, bool currentAllowed, bool hasBarrier, ulong incomingSession, bool incomingAllowed)
  {
    if (hasBarrier && incomingSession < currentSession)
      return JournalBarrierDecision.RejectedStale;
    if (hasBarrier && incomingSession == currentSession)
    {
      if (!incomingAllowed)
        return !currentAllowed ? JournalBarrierDecision.Unchanged : JournalBarrierDecision.Applied;
      return currentAllowed ? JournalBarrierDecision.Unchanged : JournalBarrierDecision.RejectedReopen;
    }
    // No barrier yet, or a higher session number: install it.
    return hasBarrier && currentSession == incomingSession && currentAllowed == incomingAllowed
      ? JournalBarrierDecision.Unchanged
      : JournalBarrierDecision.Applied;
  }

  public static bool IsAllowed(ulong barrierSession, bool barrierAllowed, ulong deliverySession) =>
    barrierSession != 0 && barrierAllowed && barrierSession == deliverySession;
}

/// <summary>Result of the receiver's validation of one network batch.</summary>
public sealed record JournalBatchCheck(bool Valid, string Error = "");

public static class JournalRules
{
  public static bool IsValidUuid(string? value) => Guid.TryParse(value, out _);

  public static string NormalizeUuid(string value) =>
    Guid.TryParse(value, out var parsed)
      ? parsed.ToString("D")
      : throw new InvalidDataException($"'{value}' is not a UUID");

  public static void ValidateEntry(JournalEntry entry)
  {
    if (entry.Seq == 0)
      throw new InvalidDataException("journal entry seq must be positive");
    if (entry.ChangeUid == Guid.Empty)
      throw new InvalidDataException("journal entry change_uid is empty");
    if (!JournalReceivers.IsKnownFactKind(entry.FactKind))
      throw new InvalidDataException($"unknown journal fact kind '{entry.FactKind}'");
    if (entry.FactUuid == Guid.Empty)
      throw new InvalidDataException("journal entry fact_uuid is empty");
    if (entry.PartCount == 0 || entry.PartIndex >= entry.PartCount)
      throw new InvalidDataException(
        $"journal entry part index {entry.PartIndex} is outside 0..{entry.PartCount - 1}");
    if (entry.Payload is null)
      throw new InvalidDataException("journal entry payload is missing");
    if (entry.Payload.Length == 0)
      throw new InvalidDataException("journal entry payload is empty");
    if (!JournalSha256.IsHexDigest(entry.PartSha256))
      throw new InvalidDataException("journal entry part_sha256 is not a SHA-256 digest");
    if (!JournalSha256.IsHexDigest(entry.PayloadSha256))
      throw new InvalidDataException("journal entry payload_sha256 is not a SHA-256 digest");
    if (!string.Equals(JournalSha256.Hex(entry.Payload), entry.PartSha256, StringComparison.Ordinal))
      throw new InvalidDataException("journal entry part hash does not match its payload");
    if (entry.PartCount == 1)
    {
      if (entry.PartIndex != 0)
        throw new InvalidDataException("single-part journal entry must have part_index 0");
      if ((ulong)entry.Payload.Length != entry.TotalLength ||
          !string.Equals(entry.PayloadSha256, entry.PartSha256, StringComparison.Ordinal))
        throw new InvalidDataException("single-part journal entry hashes do not match its payload");
    }
    else if (entry.TotalLength <= (ulong)entry.Payload.Length)
    {
      throw new InvalidDataException("multi-part journal entry total_length is too small");
    }
    if (string.IsNullOrWhiteSpace(entry.Origin))
      throw new InvalidDataException("journal entry origin is missing");
    if (string.IsNullOrWhiteSpace(entry.Epoch))
      throw new InvalidDataException("journal entry epoch is missing");
  }

  /// <summary>Validates the envelope shape and limits before any state is touched.</summary>
  public static void ValidateBatch(JournalBatch batch)
  {
    if (string.IsNullOrWhiteSpace(batch.Stream.MembershipId) ||
        string.IsNullOrWhiteSpace(batch.Stream.Producer) ||
        string.IsNullOrWhiteSpace(batch.Stream.Receiver) ||
        string.IsNullOrWhiteSpace(batch.Stream.Partition))
      throw new InvalidDataException("journal stream identity is incomplete");
    if (batch.Entries.Count == 0)
      throw new InvalidDataException("journal batch has no entries");
    if (batch.Entries.Count > JournalLimits.MaxBatchFacts)
      throw new InvalidDataException(
        $"journal batch has {batch.Entries.Count} entries, above the limit of {JournalLimits.MaxBatchFacts}");
    long bytes = 0;
    ulong previous = 0;
    foreach (var entry in batch.Entries)
    {
      ValidateEntry(entry);
      if (previous != 0 && entry.Seq <= previous)
        throw new InvalidDataException($"journal batch seq {entry.Seq} does not follow {previous}");
      previous = entry.Seq;
      bytes += entry.Payload.Length + JournalLimits.MaxEntryOverheadBytes;
    }
    if (bytes > JournalLimits.MaxBatchBytes)
      throw new InvalidDataException(
        $"journal batch is {bytes} bytes, above the limit of {JournalLimits.MaxBatchBytes}");
  }

  /// <summary>True when seqs form the dense sequence 1..n with no holes or duplicates.</summary>
  public static bool IsDenseFromOne(IEnumerable<ulong> seqs)
  {
    ulong expected = 1;
    foreach (var seq in seqs)
    {
      if (seq != expected)
        return false;
      expected++;
    }
    return true;
  }
}

/// <summary>
/// A fact larger than one batch part is split into verified parts that all share the fact UUID
/// and revision. Each part is an ordinary journal entry with its own dense seq and change UUID.
/// </summary>
public sealed record JournalFactMetadata(
  string FactKind,
  Guid FactUuid,
  long FactRevision,
  DateTime OccurredAtUtc,
  ulong SourceSessionNumber,
  ulong AssignmentRevision,
  ulong ConfigGeneration,
  string TargetParent,
  string Epoch,
  string Origin);

public sealed record JournalOutboundPart(
  Guid ChangeUid,
  JournalFactMetadata Metadata,
  byte[] Payload,
  string PartSha256,
  string PayloadSha256,
  ulong TotalLength,
  uint PartIndex,
  uint PartCount);

public static class JournalFactParts
{
  public static IReadOnlyList<JournalOutboundPart> Split(
    JournalFactMetadata metadata, byte[] fullPayload, Func<Guid>? newChangeUid = null)
  {
    if (fullPayload.Length == 0)
      throw new ArgumentException("fact payload is empty", nameof(fullPayload));
    newChangeUid ??= Guid.NewGuid;
    var totalHash = JournalSha256.Hex(fullPayload);
    var parts = new List<JournalOutboundPart>();
    var count = (fullPayload.Length + JournalLimits.MaxPartBytes - 1) / JournalLimits.MaxPartBytes;
    if (count == 1)
    {
      parts.Add(new JournalOutboundPart(
        newChangeUid(), metadata, fullPayload, totalHash, totalHash,
        (ulong)fullPayload.Length, 0, 1));
      return parts;
    }
    for (var i = 0; i < count; i++)
    {
      var offset = i * JournalLimits.MaxPartBytes;
      var length = Math.Min(JournalLimits.MaxPartBytes, fullPayload.Length - offset);
      var part = fullPayload.AsSpan(offset, length).ToArray();
      var partHash = JournalSha256.Hex(part);
      parts.Add(new JournalOutboundPart(
        newChangeUid(), metadata, part, partHash, totalHash,
        (ulong)fullPayload.Length, (uint)i, (uint)count));
    }
    return parts;
  }
}

public static class JournalBackoff
{
  /// <summary>Exponential backoff with jitter clamped to the configured bounds.</summary>
  public static TimeSpan Next(int attempt, TimeSpan min, TimeSpan max, Random? random = null)
  {
    if (max <= TimeSpan.Zero)
      max = TimeSpan.FromSeconds(60);
    if (min <= TimeSpan.Zero)
      min = TimeSpan.FromSeconds(1);
    if (min > max)
      min = max;
    random ??= Random.Shared;
    var exponent = Math.Min(Math.Max(attempt, 0), 20);
    var raw = Math.Min(max.TotalMilliseconds, min.TotalMilliseconds * Math.Pow(2, exponent));
    var jittered = raw * (0.5 + random.NextDouble() * 0.5);
    var bounded = Math.Clamp(jittered, min.TotalMilliseconds, max.TotalMilliseconds);
    return TimeSpan.FromMilliseconds(Math.Max(1, bounded));
  }
}

/// <summary>Conversions at the protobuf boundary; times are normalized to UTC.</summary>
public static class JournalProto
{
  public static Timestamp ToTimestamp(DateTime value) =>
    Timestamp.FromDateTime(JournalSnapshots.NormalizeUtc(value));

  public static DateTime ToUtc(DateTime? value, string field) =>
    value is null
      ? throw new InvalidDataException($"{field} is missing")
      : JournalSnapshots.NormalizeUtc(value.Value);

  public static ProtoJournal.JournalStream ToProto(JournalStreamKey key) => new()
  {
    MembershipId = key.MembershipId,
    Producer = key.Producer,
    Receiver = key.Receiver,
    Partition = key.Partition,
    TargetParent = key.TargetParent,
  };

  public static JournalStreamKey ToStreamKey(ProtoJournal.JournalStream stream) =>
    new(stream.MembershipId, stream.Producer, stream.Receiver, stream.Partition, stream.TargetParent);

  public static ProtoJournal.OutboundJournalEntry ToProto(JournalEntry entry) => new()
  {
    Seq = entry.Seq,
    ChangeUid = entry.ChangeUid.ToString("D"),
    FactKind = entry.FactKind,
    FactUuid = entry.FactUuid.ToString("D"),
    FactRevision = (ulong)entry.FactRevision,
    Payload = Google.Protobuf.ByteString.CopyFrom(entry.Payload),
    PartSha256 = entry.PartSha256,
    PayloadSha256 = entry.PayloadSha256,
    TotalLength = entry.TotalLength,
    PartIndex = entry.PartIndex,
    PartCount = entry.PartCount,
    OccurredAt = ToTimestamp(entry.OccurredAtUtc),
    SourceSessionNumber = entry.SourceSessionNumber,
    AssignmentRevision = entry.AssignmentRevision,
    ConfigGeneration = entry.ConfigGeneration,
    TargetParent = entry.TargetParent,
    Epoch = entry.Epoch,
    Origin = entry.Origin,
  };

  public static JournalEntry FromProto(ProtoJournal.OutboundJournalEntry entry) => new(
    entry.Seq,
    ParseUuid(entry.ChangeUid, "change_uid"),
    entry.FactKind,
    ParseUuid(entry.FactUuid, "fact_uuid"),
    (long)entry.FactRevision,
    entry.Payload.ToByteArray(),
    entry.PartSha256,
    entry.PayloadSha256,
    entry.TotalLength,
    entry.PartIndex,
    entry.PartCount,
    ToUtc(entry.OccurredAt?.ToDateTime(), "occurred_at"),
    entry.SourceSessionNumber,
    entry.AssignmentRevision,
    entry.ConfigGeneration,
    entry.TargetParent,
    entry.Epoch,
    entry.Origin);

  public static ProtoJournal.OutboundJournalBatch ToProto(JournalBatch batch)
  {
    var proto = new ProtoJournal.OutboundJournalBatch
    {
      Stream = ToProto(batch.Stream),
      DeliverySessionNumber = batch.DeliverySessionNumber,
      FromSeq = batch.FromSeq,
      NextSeq = batch.NextSeq,
      HasMore = batch.HasMore,
    };
    foreach (var entry in batch.Entries)
      proto.Entries.Add(ToProto(entry));
    return proto;
  }

  public static JournalBatch FromProto(ProtoJournal.OutboundJournalBatch batch) => new(
    ToStreamKey(batch.Stream ?? new ProtoJournal.JournalStream()),
    batch.Entries.Select(FromProto).ToList(),
    batch.DeliverySessionNumber,
    batch.FromSeq,
    batch.NextSeq,
    batch.HasMore);

  public static ProtoJournal.OutboundJournalAck ToProto(JournalAck ack) => new()
  {
    Stream = ToProto(ack.Stream),
    AckSeq = ack.AckSeq,
    ExpectedSeq = ack.ExpectedSeq,
    Gap = ack.Gap,
    Quarantined = ack.Quarantined,
    Detail = ack.Detail,
    SchemaError = ack.SchemaError,
    RecoveryRequired = ack.RecoveryRequired,
    RecoveryDetail = ack.RecoveryDetail,
  };

  public static JournalAck FromProto(ProtoJournal.OutboundJournalAck ack) => new(
    ToStreamKey(ack.Stream ?? new ProtoJournal.JournalStream()),
    ack.AckSeq,
    ack.ExpectedSeq,
    ack.Gap,
    ack.Quarantined,
    ack.Detail,
    ack.SchemaError,
    ack.RecoveryRequired,
    ack.RecoveryDetail);

  private static Guid ParseUuid(string? value, string field) =>
    Guid.TryParse(value, out var parsed)
      ? parsed
      : throw new InvalidDataException($"{field} '{value}' is not a UUID");
}
