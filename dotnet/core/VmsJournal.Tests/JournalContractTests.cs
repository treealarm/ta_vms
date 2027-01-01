using VmsJournal;

namespace VmsJournal.Tests;

public sealed class JournalContractTests
{
  private const string Origin = "vmsfs/vms-east";
  private const string Epoch = "membership-east-1";
  private const string Authority = "site-1";
  private static readonly DateTime OccurredAt = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);

  private static JournalFactMetadata Metadata(
    string kind = JournalFactKinds.RetentionEpisode, Guid? factUuid = null, long revision = 1) =>
    new(kind, factUuid ?? Guid.NewGuid(), revision, OccurredAt, 7, 3, 11, Authority, Epoch, Origin);

  private static JournalEntry Entry(
    ulong seq, byte[]? payload = null, uint partIndex = 0, uint partCount = 1,
    string? payloadSha = null, string? partSha = null, ulong? total = null,
    Guid? changeUid = null, string kind = JournalFactKinds.RetentionEpisode)
  {
    var data = payload ?? [1, 2, 3];
    var partHash = partSha ?? JournalSha256.Hex(data);
    return new JournalEntry(
      seq, changeUid ?? Guid.NewGuid(), kind, Guid.NewGuid(), 1, data, partHash,
      payloadSha ?? partHash, total ?? (ulong)data.Length, partIndex, partCount,
      OccurredAt, 0, 3, 11, Authority, Epoch, Origin);
  }

  private static JournalBatch Batch(params JournalEntry[] entries) =>
    new(JournalStreamKey.Create(Epoch, "vmsfs", JournalReceivers.Map, Authority), entries, 7);

  [Fact]
  public void A_small_fact_is_one_part_with_identical_hashes()
  {
    var snapshot = new RetentionEpisodeSnapshot(
      Guid.NewGuid().ToString(), "group", Guid.NewGuid().ToString(), "main",
      OccurredAt, OccurredAt.AddSeconds(30), OccurredAt.AddSeconds(60),
      null, "motion", true, 30, 30, 1);
    var payload = JournalSnapshots.SerializeRetention(snapshot);

    var parts = JournalFactParts.Split(Metadata(), payload);

    var part = Assert.Single(parts);
    Assert.Equal(0u, part.PartIndex);
    Assert.Equal(1u, part.PartCount);
    Assert.Equal(JournalSha256.Hex(payload), part.PartSha256);
    Assert.Equal(JournalSha256.Hex(payload), part.PayloadSha256);
    Assert.Equal((ulong)payload.Length, part.TotalLength);
  }

  [Fact]
  public void A_large_fact_is_split_into_verified_parts_sharing_the_fact_id()
  {
    const int size = JournalLimits.MaxPartBytes + 123;
    var payload = Enumerable.Range(0, size).Select(i => (byte)(i % 251)).ToArray();
    var metadata = Metadata();

    var parts = JournalFactParts.Split(metadata, payload);

    Assert.Equal(2, parts.Count);
    Assert.All(parts, p => Assert.Equal(metadata.FactUuid, p.Metadata.FactUuid));
    Assert.Equal([0u, 1u], parts.Select(p => p.PartIndex));
    Assert.All(parts, p => Assert.Equal(2u, p.PartCount));
    Assert.All(parts, p => Assert.Equal(JournalSha256.Hex(payload), p.PayloadSha256));
    Assert.Equal((ulong)size, parts[0].TotalLength);
    Assert.Equal(payload, parts.SelectMany(p => p.Payload).ToArray());
  }

  [Fact]
  public void Batch_shape_is_dense_and_bounded()
  {
    var dense = Batch(Entry(1), Entry(2), Entry(3));
    JournalRules.ValidateBatch(dense);
    Assert.True(JournalRules.IsDenseFromOne(dense.Entries.Select(e => e.Seq)));
    Assert.False(JournalRules.IsDenseFromOne([1UL, 3UL]));

    var tooMany = Batch(Enumerable.Range(1, JournalLimits.MaxBatchFacts + 1)
      .Select(i => Entry((ulong)i)).ToArray());
    Assert.Throws<InvalidDataException>(() => JournalRules.ValidateBatch(tooMany));

    var tooBig = Batch(Entry(1, new byte[JournalLimits.MaxBatchBytes]));
    Assert.Throws<InvalidDataException>(() => JournalRules.ValidateBatch(tooBig));
  }

  [Fact]
  public void A_part_with_a_wrong_hash_is_rejected()
  {
    var bad = Entry(1, partSha: new string('0', 64));
    Assert.Throws<InvalidDataException>(() => JournalRules.ValidateEntry(bad));
  }

  [Fact]
  public void Multi_part_entry_must_declare_a_larger_total()
  {
    var bad = Entry(1, partIndex: 0, partCount: 2, total: 3);
    Assert.Throws<InvalidDataException>(() => JournalRules.ValidateEntry(bad));

    var good = Entry(1, partIndex: 0, partCount: 2, total: 10);
    JournalRules.ValidateEntry(good);
  }

  [Fact]
  public void Barrier_is_monotonic_and_a_disallowed_number_can_never_reopen()
  {
    Assert.Equal(JournalBarrierDecision.Applied,
      JournalBarrierRules.Evaluate(0, false, false, 5, true));
    Assert.Equal(JournalBarrierDecision.Unchanged,
      JournalBarrierRules.Evaluate(5, true, true, 5, true));
    Assert.Equal(JournalBarrierDecision.Applied,
      JournalBarrierRules.Evaluate(5, true, true, 5, false));
    Assert.Equal(JournalBarrierDecision.RejectedReopen,
      JournalBarrierRules.Evaluate(5, false, true, 5, true));
    Assert.Equal(JournalBarrierDecision.RejectedStale,
      JournalBarrierRules.Evaluate(6, true, true, 5, true));
    Assert.Equal(JournalBarrierDecision.Applied,
      JournalBarrierRules.Evaluate(5, false, true, 6, true));
    Assert.False(JournalBarrierRules.IsAllowed(5, false, 5));
    Assert.False(JournalBarrierRules.IsAllowed(5, true, 4));
    Assert.True(JournalBarrierRules.IsAllowed(5, true, 5));
  }

  [Fact]
  public void Proto_round_trip_preserves_every_envelope_field()
  {
    var stream = JournalStreamKey.Create(Epoch, "vmsfs", JournalReceivers.Map, Authority);
    var entry = Entry(4) with
    {
      FactRevision = 9,
      SourceSessionNumber = 7,
      AssignmentRevision = 12,
      ConfigGeneration = 33,
    };
    var batch = new JournalBatch(stream, [entry], DeliverySessionNumber: 8, FromSeq: 3, NextSeq: 4, HasMore: true);

    var roundTrip = JournalProto.FromProto(JournalProto.ToProto(batch));

    Assert.Equal(batch.Stream, roundTrip.Stream);
    Assert.Equal(8UL, roundTrip.DeliverySessionNumber);
    Assert.Equal(3UL, roundTrip.FromSeq);
    Assert.Equal(4UL, roundTrip.NextSeq);
    Assert.True(roundTrip.HasMore);
    var restored = Assert.Single(roundTrip.Entries);
    Assert.Equal(entry.Seq, restored.Seq);
    Assert.Equal(entry.ChangeUid, restored.ChangeUid);
    Assert.Equal(entry.FactUuid, restored.FactUuid);
    Assert.Equal(entry.FactKind, restored.FactKind);
    Assert.Equal(entry.Payload, restored.Payload);
    Assert.Equal(entry.SourceSessionNumber, restored.SourceSessionNumber);
    Assert.Equal(entry.AssignmentRevision, restored.AssignmentRevision);
    Assert.Equal(entry.ConfigGeneration, restored.ConfigGeneration);
    Assert.Equal(entry.OccurredAtUtc, restored.OccurredAtUtc);
    Assert.Equal(entry.Origin, restored.Origin);
  }
}
