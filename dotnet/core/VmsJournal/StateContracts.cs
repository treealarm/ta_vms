using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using System.Text;
using System.Text.RegularExpressions;
using ProtoState = Vms.State;

namespace VmsJournal;

/// <summary>Replaceable state kinds carried by the 47g state channel (plan 47g §2).</summary>
public static class StateKinds
{
  public const string MediaServerHeartbeat = "media_server.heartbeat";
  public const string StreamStats = "stream.stats";
  public const string RecorderState = "recorder.state";
  public const string StorageSpace = "storage.space";
  public const string QueueState = "queue.state";
  public const string DeviceGpu = "device.gpu";
  public const string DeviceModels = "device.models";
  public const string DeviceServices = "device.services";
  public const string RuntimeDecision = "runtime.decision";
  /// <summary>The last arming bypass boundary a Node executed locally (plan 47e §2): an
  /// observation sent up, never a command applied back.</summary>
  public const string ArmingExecution = "arming.execution";

  public static readonly IReadOnlyList<string> All =
  [
    MediaServerHeartbeat, StreamStats, RecorderState, StorageSpace, QueueState,
    DeviceGpu, DeviceModels, DeviceServices, RuntimeDecision, ArmingExecution,
  ];

  public static bool IsKnown(string? kind) =>
    !string.IsNullOrWhiteSpace(kind) && All.Contains(kind, StringComparer.Ordinal);
}

/// <summary>
/// Structured state identifiers. A state key names a domain subject; it is never a local Dapr
/// state-store key copied across the link (for example <c>stream-stats-...</c> or
/// <c>ms-status-...</c> stays local on the Node owner).
/// </summary>
public static class StateKeys
{
  public static string MediaServerHeartbeat(string serverId) =>
    $"server:{RequireSegment(serverId, nameof(serverId))}";

  public static string StreamStats(string cameraId, string streamName) =>
    $"stream:{RequireSegment(cameraId, nameof(cameraId))}/{RequireSegment(streamName, nameof(streamName))}";

  public static string StorageSpace(string storageId) =>
    $"storage:{RequireSegment(storageId, nameof(storageId))}";

  public static string QueueState(string scope) =>
    $"queue:{RequireSegment(scope, nameof(scope))}";

  public static string RecorderState(string cameraId) =>
    $"recorder:{RequireSegment(cameraId, nameof(cameraId))}";

  public static string Device(string kind, string deviceId) =>
    $"{RequireSegment(kind, nameof(kind))}:{RequireSegment(deviceId, nameof(deviceId))}";

  public static string RuntimeDecision(string cameraId, string streamName) =>
    $"runtime:{RequireSegment(cameraId, nameof(cameraId))}/{RequireSegment(streamName, nameof(streamName))}";

  public static string ArmingExecution(string objectId) =>
    $"arming:{RequireSegment(objectId, nameof(objectId))}";

  private static string RequireSegment(string value, string name)
  {
    if (string.IsNullOrWhiteSpace(value))
      throw new ArgumentException("state key segment is empty", name);
    if (value.Any(char.IsWhiteSpace) || value.Contains('\0'))
      throw new ArgumentException("state key segment contains whitespace", name);
    return value;
  }
}

public static class StateLimits
{
  public const int MaxBatchRecords = 256;
  public const int MaxBatchBytes = 1024 * 1024;
  public const int MaxSnapshotPageRecords = 256;
  public const int MaxSnapshotPageBytes = 1024 * 1024;
  public const int MaxEntryOverheadBytes = 1024;

  public const int KeepSnapshotCount = 4;
  public const int KeepChangeCount = 10_000;
}

/// <summary>Source envelope and snapshot completeness rules for replaceable state.</summary>
public static class StateRules
{
  private static readonly Regex KindPattern =
    new(@"\A[a-z][a-z0-9_.-]*\z", RegexOptions.CultureInvariant);
  private static readonly Regex KeyPattern =
    new(@"\A[a-z][a-z0-9_.-]*:[^\s\0]+\z", RegexOptions.CultureInvariant);

  public static readonly byte[] EmptyPayloadSha256 = Encoding.ASCII.GetBytes(
    JournalSha256.Hex(Array.Empty<byte>()));

  public static string Sha256OfEmpty => JournalSha256.Hex(Array.Empty<byte>());

  public static string ComputeHash(byte[]? payload) =>
    JournalSha256.Hex(payload ?? Array.Empty<byte>());

  public static void ValidateRecord(ProtoState.StateRecord record)
  {
    if (string.IsNullOrWhiteSpace(record.MembershipId))
      throw new InvalidDataException("state record membership_id is missing");
    if (string.IsNullOrWhiteSpace(record.SourceId))
      throw new InvalidDataException("state record source_id is missing");
    if (!StateKinds.IsKnown(record.Kind))
      throw new InvalidDataException($"unknown state kind '{record.Kind}'");
    if (string.IsNullOrWhiteSpace(record.Kind) || !KindPattern.IsMatch(record.Kind))
      throw new InvalidDataException($"state kind '{record.Kind}' is malformed");
    if (record.StateKey.StartsWith("ms-status-", StringComparison.Ordinal) ||
        record.StateKey.StartsWith("stream-stats-", StringComparison.Ordinal))
      throw new InvalidDataException("local Dapr state-store key must not be used as a state identifier");
    if (string.IsNullOrWhiteSpace(record.StateKey) || !KeyPattern.IsMatch(record.StateKey))
      throw new InvalidDataException($"state key '{record.StateKey}' is not a structured identifier");
    if (record.Seq == 0)
      throw new InvalidDataException("state record seq must be positive");
    if (!JournalSha256.IsHexDigest(record.PayloadSha256))
      throw new InvalidDataException("state record payload_sha256 is not a SHA-256 digest");
    if (record.SourceTime is null)
      throw new InvalidDataException("state record source_time is missing");
    if (record.Deleted)
    {
      if (record.Payload.Length != 0)
        throw new InvalidDataException("deleted state record must not carry a payload");
      if (!string.Equals(record.PayloadSha256, Sha256OfEmpty, StringComparison.Ordinal))
        throw new InvalidDataException("deleted state record hash must be the empty payload hash");
    }
    else if (!string.Equals(
               JournalSha256.Hex(record.Payload.Span), record.PayloadSha256, StringComparison.Ordinal))
    {
      throw new InvalidDataException("state record payload hash does not match its payload");
    }
  }

  public static void ValidateBatch(ProtoState.StateChangeBatch batch)
  {
    if (string.IsNullOrWhiteSpace(batch.MembershipId) || string.IsNullOrWhiteSpace(batch.SourceId))
      throw new InvalidDataException("state change batch identity is incomplete");
    if (batch.Records.Count > StateLimits.MaxBatchRecords)
      throw new InvalidDataException("state change batch exceeds the record limit");
    ulong previous = 0;
    foreach (var record in batch.Records)
    {
      ValidateRecord(record);
      if (!string.Equals(record.MembershipId, batch.MembershipId, StringComparison.Ordinal) ||
          !string.Equals(record.SourceId, batch.SourceId, StringComparison.Ordinal))
        throw new InvalidDataException("state record identity does not match its batch");
      if (record.Seq <= previous)
        throw new InvalidDataException("state change batch records are not in increasing seq order");
      previous = record.Seq;
    }
    if (batch.FromSeq > batch.NextSeq)
      throw new InvalidDataException("state change batch from_seq is above next_seq");
    if (batch.Records.Count > 0 && batch.NextSeq != batch.Records[^1].Seq)
      throw new InvalidDataException("state change batch next_seq does not match its last record");
  }

  public static void ValidateSnapshotPage(ProtoState.StateSnapshotPage page)
  {
    if (string.IsNullOrWhiteSpace(page.SnapshotId))
      throw new InvalidDataException("state snapshot page has no snapshot_id");
    if (page.TotalPages == 0 || page.PageIndex >= page.TotalPages)
      throw new InvalidDataException("state snapshot page index is outside the snapshot");
    if (page.FinalPage != (page.PageIndex == page.TotalPages - 1))
      throw new InvalidDataException("state snapshot final_page marker does not match the page index");
    if (page.Records.Count > StateLimits.MaxSnapshotPageRecords)
      throw new InvalidDataException("state snapshot page exceeds the record limit");
    var seen = new HashSet<string>(StringComparer.Ordinal);
    foreach (var record in page.Records)
    {
      ValidateRecord(record);
      if (record.Deleted)
        throw new InvalidDataException("state snapshot must contain only live records");
      if (!string.Equals(record.MembershipId, page.MembershipId, StringComparison.Ordinal) ||
          !string.Equals(record.SourceId, page.SourceId, StringComparison.Ordinal))
        throw new InvalidDataException("state snapshot record identity does not match its page");
      if (record.Seq > page.BoundarySeq)
        throw new InvalidDataException("state snapshot record is newer than the snapshot boundary");
      if (!seen.Add(record.Kind + "\n" + record.StateKey))
        throw new InvalidDataException("state snapshot page has a duplicate state key");
    }
  }

  /// <summary>
  /// Completeness digest of a full snapshot: canonical order by (kind, state_key), then the stable
  /// fields of every live record. A snapshot whose page count, entry count or digest disagrees
  /// with its descriptor must not remove anything at the receiver.
  /// </summary>
  public static string SnapshotDigest(IEnumerable<ProtoState.StateRecord> records)
  {
    var builder = new StringBuilder();
    var count = 0;
    foreach (var record in records
               .OrderBy(r => r.Kind, StringComparer.Ordinal)
               .ThenBy(r => r.StateKey, StringComparer.Ordinal))
    {
      builder.Append(record.Kind).Append('\t')
        .Append(record.StateKey).Append('\t')
        .Append(record.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\t')
        .Append(record.PayloadSha256).Append('\n');
      count++;
    }
    var header = $"v1\t{count}\n";
    return JournalSha256.Hex(Encoding.UTF8.GetBytes(header + builder));
  }

  public static Timestamp ToTimestamp(DateTime utc) =>
    Timestamp.FromDateTime(JournalSnapshots.NormalizeUtc(utc));

  public static ProtoState.StateRecord FromPublish(ProtoState.PublishStateRequest request, ulong seq)
  {
    var payload = request.Payload.ToByteArray();
    var record = new ProtoState.StateRecord
    {
      MembershipId = request.MembershipId,
      Producer = request.Producer,
      SourceId = request.SourceId,
      Kind = request.Kind,
      StateKey = request.StateKey,
      Seq = seq,
      SourceVersion = request.SourceVersion,
      DeviceEpoch = request.DeviceEpoch,
      DeviceSeq = request.DeviceSeq,
      SourceTime = request.SourceTime ?? Timestamp.FromDateTime(DateTime.UtcNow),
      AssignmentRevision = request.AssignmentRevision,
      PairServerId = request.PairServerId,
      PairFsId = request.PairFsId,
      PairOnvifId = request.PairOnvifId,
      Payload = ByteString.CopyFrom(payload),
      PayloadSha256 = string.IsNullOrWhiteSpace(request.PayloadSha256)
        ? JournalSha256.Hex(payload)
        : request.PayloadSha256.Trim().ToLowerInvariant(),
      Deleted = false,
    };
    return record;
  }

  public static ProtoState.StateRecord FromDelete(ProtoState.DeleteStateRequest request, ulong seq) =>
    new()
    {
      MembershipId = request.MembershipId,
      Producer = request.Producer,
      SourceId = request.SourceId,
      Kind = request.Kind,
      StateKey = request.StateKey,
      Seq = seq,
      SourceTime = request.SourceTime ?? Timestamp.FromDateTime(DateTime.UtcNow),
      AssignmentRevision = request.AssignmentRevision,
      PairServerId = request.PairServerId,
      PairFsId = request.PairFsId,
      PairOnvifId = request.PairOnvifId,
      PayloadSha256 = Sha256OfEmpty,
      Deleted = true,
    };
}
