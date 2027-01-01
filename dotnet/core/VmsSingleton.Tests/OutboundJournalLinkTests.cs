using Google.Protobuf;
using Grpc.Core;
using Vms.Link;
using VmsJournal;
using ProtoJournal = Vms.Journal;

namespace VmsSingleton.Tests;

[Collection("link-transport")]
public sealed class OutboundJournalLinkTests
{
  private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

  private static JournalFactMetadata Metadata(Guid eventUuid, long revision = 1, ulong sourceSession = 1) =>
    new(
      JournalFactKinds.RetentionEpisode,
      eventUuid,
      revision,
      DateTime.UtcNow,
      sourceSession,
      3,
      11,
      LinkTestData.AuthorityId,
      LinkTestData.MembershipId,
      $"vmsfs/{LinkTestData.MemberServerId}");

  private static byte[] RetentionPayload(Guid eventUuid, Guid cameraId, long revision = 1)
  {
    var now = DateTime.UtcNow;
    return JournalSnapshots.SerializeRetention(new RetentionEpisodeSnapshot(
      eventUuid.ToString("D"),
      "group-" + eventUuid.ToString("N"),
      cameraId.ToString("D"),
      "main",
      now.AddSeconds(-5),
      now.AddMinutes(5),
      now.AddMinutes(5).AddSeconds(30),
      null,
      "motion",
      true,
      30,
      30,
      revision));
  }

  private static async Task WaitUntilAsync(Func<bool> condition, string what)
  {
    var deadline = DateTime.UtcNow + WaitTimeout;
    while (DateTime.UtcNow < deadline)
    {
      if (condition())
        return;
      await Task.Delay(20);
    }
    throw new TimeoutException($"condition not reached in time: {what}");
  }

  [Fact]
  public async Task OutboundJournal_flows_through_the_link_and_ack_releases_the_prefix()
  {
    await using var world = new LinkTestWorld { OutboundJournalEnabled = true };
    var stream = JournalStreamKey.Create(
      LinkTestData.MembershipId, LinkTestData.FsAppId, JournalReceivers.Map,
      LinkTestData.AuthorityId);
    var firstUuid = Guid.NewGuid();
    var cameraId = Guid.NewGuid();
    await world.StartBothAsync();
    await WaitUntilAsync(() => world.LiveRecorder.Marks.Any(m => m.Session == 1), "live mark");
    world.NodeJournalSource.Enqueue(stream, Metadata(firstUuid, 1, 1),
      RetentionPayload(firstUuid, cameraId, 1));

    await WaitUntilAsync(() =>
      world.SiteJournalIngress.Checkpoint(LinkTestData.MembershipId, LinkTestData.FsAppId,
        JournalReceivers.Map, JournalStreamKey.DefaultPartition) == 1 &&
      world.NodeJournalSource.Acked(stream) == 1, "first entry acknowledged");

    var siteBarrier = world.SiteJournalIngress.BarrierFor(LinkTestData.MembershipId);
    Assert.True(siteBarrier.HasBarrier);
    Assert.True(siteBarrier.Allowed);
    Assert.Equal(1UL, siteBarrier.Session);
    var sourceBarrier = world.NodeJournalSource.Barrier(LinkTestData.FsAppId, LinkTestData.MembershipId);
    Assert.NotNull(sourceBarrier);
    Assert.Equal((1UL, true), sourceBarrier!.Value);

    var delivered = Assert.Single(world.SiteJournalIngress.Delivered);
    Assert.Equal(1UL, delivered.DeliverySession);
    Assert.Equal(1, delivered.Entries);
    var batch = Assert.Single(world.SiteJournalIngress.Batches);
    Assert.Equal(firstUuid, Guid.Parse(Assert.Single(batch.Entries).FactUuid));
    Assert.Equal(1UL, batch.Entries[0].SourceSessionNumber);
    Assert.Equal("vmsfs/vms-east", batch.Entries[0].Origin);

    // A second entry is delivered with the same session and releases the prefix up to 2.
    var secondUuid = Guid.NewGuid();
    world.NodeJournalSource.Enqueue(stream, Metadata(secondUuid, 1, 1),
      RetentionPayload(secondUuid, cameraId, 1));
    await WaitUntilAsync(() => world.NodeJournalSource.Acked(stream) == 2, "second entry acknowledged");
    Assert.Equal(2UL, world.SiteJournalIngress.Checkpoint(
      LinkTestData.MembershipId, LinkTestData.FsAppId, JournalReceivers.Map,
      JournalStreamKey.DefaultPartition));

    // Stopping the Node disallows its source barrier and clears the live marker.
    await world.StopNodeAsync();
    await WaitUntilAsync(() =>
      world.NodeJournalSource.Barrier(LinkTestData.FsAppId, LinkTestData.MembershipId) is { Allowed: false },
      "source barrier disallowed");
    Assert.Contains(world.LiveRecorder.Clears, c => c.Session == 1);
  }

  [Fact]
  public async Task Reconnect_starts_a_new_session_barrier_and_delivers_offline_facts_as_history()
  {
    await using var world = new LinkTestWorld { OutboundJournalEnabled = true };
    var stream = JournalStreamKey.Create(
      LinkTestData.MembershipId, LinkTestData.FsAppId, JournalReceivers.Map,
      LinkTestData.AuthorityId);
    var cameraId = Guid.NewGuid();
    await world.StartBothAsync();
    var firstUuid = Guid.NewGuid();
    world.NodeJournalSource.Enqueue(stream, Metadata(firstUuid, 1, 1),
      RetentionPayload(firstUuid, cameraId, 1));
    await WaitUntilAsync(() => world.NodeJournalSource.Acked(stream) == 1, "first session delivery");

    await world.StopNodeAsync();
    await WaitUntilAsync(() =>
      world.NodeJournalSource.Barrier(LinkTestData.FsAppId, LinkTestData.MembershipId) is { Allowed: false },
      "old source barrier disallowed");

    // The fact is written while the link is down: source_session_number is 0 (no link).
    var offlineUuid = Guid.NewGuid();
    world.NodeJournalSource.Enqueue(stream, Metadata(offlineUuid, 1, 0),
      RetentionPayload(offlineUuid, cameraId, 1));

    await world.StartNodeAsync();
    await WaitUntilAsync(() => world.NodeJournalSource.Acked(stream) == 2, "offline fact delivered");
    var siteBarrier = world.SiteJournalIngress.BarrierFor(LinkTestData.MembershipId);
    Assert.Equal(2UL, siteBarrier.Session);
    Assert.True(siteBarrier.Allowed);
    var sourceBarrier = world.NodeJournalSource.Barrier(LinkTestData.FsAppId, LinkTestData.MembershipId);
    Assert.Equal((2UL, true), sourceBarrier!.Value);
    Assert.Contains(world.SiteJournalIngress.BarrierInstalls,
      b => b.Session == 1 && !b.Allowed && b.Success);
    Assert.Contains(world.SiteJournalIngress.BarrierInstalls,
      b => b.Session == 2 && b.Allowed && b.Success);

    var offlineBatch = world.SiteJournalIngress.Batches
      .SelectMany(b => b.Entries.Select(e => (b, e)))
      .Single(pair => Guid.Parse(pair.e.FactUuid) == offlineUuid);
    Assert.Equal(2UL, offlineBatch.b.DeliverySessionNumber);
    Assert.Equal(0UL, offlineBatch.e.SourceSessionNumber);
    Assert.Contains(world.LiveRecorder.Marks, m => m.Session == 2);
  }

  [Fact]
  public async Task Site_gateway_refuses_a_forged_membership_or_producer_before_the_receiver()
  {
    await using var world = new LinkTestWorld { OutboundJournalEnabled = true };
    await world.StartBothAsync();
    var session = world.SiteState!.Get(LinkTestData.MemberServerId)!;
    using var channel = world.CreateSiteLinkChannelFromNode();
    var client = new LinkControl.LinkControlClient(channel);
    var headers = VmsLog.LinkInvocation.BuildCrossContourMetadata(
      null, LinkTestData.MemberServerId, session.SessionId);

    ProtoJournal.OutboundJournalBatch Forged(string membership, string producer)
    {
      var eventUuid = Guid.NewGuid();
      var payload = RetentionPayload(eventUuid, Guid.NewGuid());
      var batch = new ProtoJournal.OutboundJournalBatch
      {
        Stream = new ProtoJournal.JournalStream
        {
          MembershipId = membership,
          Producer = producer,
          Receiver = JournalReceivers.Map,
          Partition = JournalStreamKey.DefaultPartition,
          TargetParent = LinkTestData.AuthorityId,
        },
        DeliverySessionNumber = session.SessionNumber,
      };
      batch.Entries.Add(new ProtoJournal.OutboundJournalEntry
      {
        Seq = 1,
        ChangeUid = Guid.NewGuid().ToString("D"),
        FactKind = JournalFactKinds.RetentionEpisode,
        FactUuid = eventUuid.ToString("D"),
        FactRevision = 1,
        Payload = ByteString.CopyFrom(payload),
        PartSha256 = JournalSha256.Hex(payload),
        PayloadSha256 = JournalSha256.Hex(payload),
        TotalLength = (ulong)payload.Length,
        PartIndex = 0,
        PartCount = 1,
        OccurredAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
        SourceSessionNumber = session.SessionNumber,
        Origin = $"vmsfs/{LinkTestData.MemberServerId}",
        Epoch = membership,
      });
      return batch;
    }

    var wrongMembership = await Assert.ThrowsAsync<RpcException>(() =>
      client.DeliverOutboundBatchAsync(
        new LinkOutboundBatchRequest
        {
          Batch = ByteString.CopyFrom(Forged("other-membership", LinkTestData.FsAppId).ToByteArray()),
        },
        headers, DateTime.UtcNow.AddSeconds(10), CancellationToken.None).ResponseAsync);
    Assert.Equal(StatusCode.PermissionDenied, wrongMembership.StatusCode);

    var wrongProducer = await Assert.ThrowsAsync<RpcException>(() =>
      client.DeliverOutboundBatchAsync(
        new LinkOutboundBatchRequest
        {
          Batch = ByteString.CopyFrom(Forged(LinkTestData.MembershipId, "not-the-fs").ToByteArray()),
        },
        headers, DateTime.UtcNow.AddSeconds(10), CancellationToken.None).ResponseAsync);
    Assert.Equal(StatusCode.PermissionDenied, wrongProducer.StatusCode);
    Assert.Empty(world.SiteJournalIngress.Batches);

    // The same envelope with the member's own identity is accepted and stamped with the session.
    var accepted = await client.DeliverOutboundBatchAsync(
      new LinkOutboundBatchRequest
      {
        Batch = ByteString.CopyFrom(Forged(
          LinkTestData.MembershipId, LinkTestData.FsAppId).ToByteArray()),
      },
      headers, DateTime.UtcNow.AddSeconds(10), CancellationToken.None);
    var ack = ProtoJournal.OutboundJournalAck.Parser.ParseFrom(accepted.Ack);
    Assert.Equal(1UL, ack.AckSeq);
    Assert.Equal(session.SessionNumber, Assert.Single(world.SiteJournalIngress.Batches).DeliverySessionNumber);
  }
}
