using Google.Protobuf;
using Grpc.Core;
using Vms.Link;
using VmsSingleton.Link;
using VmsJournal;
using ProtoState = Vms.State;

namespace VmsSingleton.Tests;

[Collection("link-transport")]
public sealed class OutboundStateLinkTests
{
  private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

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
  public async Task State_snapshot_and_deltas_flow_independently_and_reconcile_on_reconnect()
  {
    await using var world = new LinkTestWorld { OutboundStateEnabled = true };
    await world.StartBothAsync();
    await WaitUntilAsync(() => world.LiveRecorder.Marks.Any(m => m.Session == 1),
      "session live marker");

    var sourceId = LinkTestData.MemberServerId;
    var heartbeatKey = StateKeys.MediaServerHeartbeat(sourceId);
    var streamKey = StateKeys.StreamStats("camera-1", "main");
    Assert.Equal(1UL, world.NodeStateSource.Publish(
      LinkTestData.MembershipId, sourceId, StateKinds.MediaServerHeartbeat,
      heartbeatKey, "\"online\""));
    await WaitUntilAsync(() =>
      world.SiteStateIngress.Live(sourceId, StateKinds.MediaServerHeartbeat, heartbeatKey) is { Seq: 1 },
      "first delta delivered");
    var firstBatch = Assert.Single(world.SiteStateIngress.Changes,
      c => c.Records.Any(r => r.Seq == 1));
    Assert.Equal(1UL, firstBatch.DeliverySessionNumber);
    Assert.True(firstBatch.Records.Count > 0);
    Assert.NotEmpty(world.SiteStateIngress.Pages);
    Assert.Contains(world.SiteStateIngress.Pages, p => p.FinalPage && p.DeliverySessionNumber == 1);

    Assert.Equal(2UL, world.NodeStateSource.Publish(
      LinkTestData.MembershipId, sourceId, StateKinds.StreamStats,
      streamKey, """{"width":1280,"height":720}"""));
    await WaitUntilAsync(() =>
      world.SiteStateIngress.Live(sourceId, StateKinds.StreamStats, streamKey) is { Seq: 2 },
      "second delta delivered");

    // While offline the Node keeps publishing; reconnect replaces the projection through a fresh
    // paginated snapshot with a new boundary and stamps the new session on every delivery.
    await world.StopNodeAsync();
    Assert.Equal(3UL, world.NodeStateSource.Publish(
      LinkTestData.MembershipId, sourceId, StateKinds.RecorderState,
      StateKeys.RecorderState("camera-1"), """{"recording":true}"""));
    await world.StartNodeAsync();
    await WaitUntilAsync(() => world.SiteState!.Get(sourceId)?.SessionNumber == 2,
      "second session");
    await WaitUntilAsync(() =>
      world.SiteStateIngress.Pages.Any(p =>
        p.FinalPage && p.DeliverySessionNumber == 2 && p.BoundarySeq == 3),
      "fresh snapshot delivered");
    await WaitUntilAsync(() =>
      world.SiteStateIngress.Live(sourceId, StateKinds.RecorderState,
        StateKeys.RecorderState("camera-1")) is { Seq: 3 },
      "offline state reconciled");
    var snapshotPages = world.SiteStateIngress.Pages
      .Where(p => p.DeliverySessionNumber == 2).OrderBy(p => p.PageIndex).ToList();
    Assert.Equal(3UL, Assert.Single(snapshotPages, p => p.FinalPage).BoundarySeq);
    Assert.All(snapshotPages, p => Assert.Equal(2UL, p.DeliverySessionNumber));
    Assert.True(snapshotPages.Count >= 2);
  }

  [Fact]
  public async Task Interrupted_snapshot_is_replaced_by_a_fresh_complete_snapshot()
  {
    await using var world = new LinkTestWorld { OutboundStateEnabled = true };
    var sourceId = LinkTestData.MemberServerId;
    var heartbeatKey = StateKeys.MediaServerHeartbeat(sourceId);
    var streamKey = StateKeys.StreamStats("camera-1", "main");
    var recorderKey = StateKeys.RecorderState("camera-1");
    Assert.Equal(1UL, world.NodeStateSource.Publish(
      LinkTestData.MembershipId, sourceId, StateKinds.MediaServerHeartbeat,
      heartbeatKey, "\"online\""));
    Assert.Equal(2UL, world.NodeStateSource.Publish(
      LinkTestData.MembershipId, sourceId, StateKinds.StreamStats,
      streamKey, """{"width":1280,"height":720}"""));
    Assert.Equal(3UL, world.NodeStateSource.Publish(
      LinkTestData.MembershipId, sourceId, StateKinds.RecorderState,
      recorderKey, """{"recording":true}"""));

    // The first page of the first full snapshot is lost in transit; the Node must retry with a
    // fresh snapshot instead of applying the remaining pages or keeping the partial one.
    world.SiteStateIngress.RejectNextSnapshotPage = true;
    await world.StartBothAsync();
    await WaitUntilAsync(() =>
      world.SiteStateIngress.Pages.Any(p => p.FinalPage), "fresh snapshot delivered");
    await WaitUntilAsync(() =>
      world.SiteStateIngress.Live(sourceId, StateKinds.RecorderState, recorderKey) is { Seq: 3 },
      "all state projected after retry");

    Assert.Equal(1, world.SiteStateIngress.RejectedSnapshotPages);
    var pages = world.SiteStateIngress.Pages;
    var final = Assert.Single(pages, p => p.FinalPage);
    Assert.Equal(3UL, final.BoundarySeq);
    Assert.Equal(1UL, final.DeliverySessionNumber);
    Assert.Equal(2UL, final.TotalPages);
    Assert.Equal(3, pages.Sum(p => p.Records.Count));
    Assert.NotNull(world.SiteStateIngress.Live(sourceId, StateKinds.MediaServerHeartbeat, heartbeatKey));
    Assert.NotNull(world.SiteStateIngress.Live(sourceId, StateKinds.StreamStats, streamKey));
    Assert.NotNull(world.SiteStateIngress.Live(sourceId, StateKinds.RecorderState, recorderKey));
  }

  [Fact]
  public async Task Site_gateway_refuses_forged_membership_or_source_before_the_receiver()
  {
    await using var world = new LinkTestWorld { OutboundStateEnabled = true };
    await world.StartBothAsync();
    var session = world.SiteState!.Get(LinkTestData.MemberServerId)!;
    using var channel = world.CreateSiteLinkChannelFromNode();
    var client = new LinkControl.LinkControlClient(channel);
    var headers = VmsLog.LinkInvocation.BuildCrossContourMetadata(
      null, LinkTestData.MemberServerId, session.SessionId);

    ProtoState.StateTransfer Transfer(string membership, string sourceId)
    {
      var bytes = System.Text.Encoding.UTF8.GetBytes("\"online\"");
      var batch = new ProtoState.StateChangeBatch
      {
        MembershipId = membership,
        SourceId = sourceId,
        NextSeq = 1,
      };
      batch.Records.Add(new ProtoState.StateRecord
      {
        MembershipId = membership,
        Producer = "vmscfg",
        SourceId = sourceId,
        Kind = StateKinds.MediaServerHeartbeat,
        StateKey = StateKeys.MediaServerHeartbeat(LinkTestData.MemberServerId),
        Seq = 1,
        SourceTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
        Payload = ByteString.CopyFrom(bytes),
        PayloadSha256 = JournalSha256.Hex(bytes),
      });
      return new ProtoState.StateTransfer { Changes = batch };
    }

    var wrongMembership = await Assert.ThrowsAsync<RpcException>(() =>
      client.DeliverStateAsync(
        new LinkStateRequest
        {
          Transfer = ByteString.CopyFrom(Transfer("other-membership", LinkTestData.MemberServerId).ToByteArray()),
        },
        headers, DateTime.UtcNow.AddSeconds(10), CancellationToken.None).ResponseAsync);
    Assert.Equal(StatusCode.PermissionDenied, wrongMembership.StatusCode);

    var wrongSource = await Assert.ThrowsAsync<RpcException>(() =>
      client.DeliverStateAsync(
        new LinkStateRequest
        {
          Transfer = ByteString.CopyFrom(Transfer(LinkTestData.MembershipId, "other-node").ToByteArray()),
        },
        headers, DateTime.UtcNow.AddSeconds(10), CancellationToken.None).ResponseAsync);
    Assert.Equal(StatusCode.PermissionDenied, wrongSource.StatusCode);
    Assert.Empty(world.SiteStateIngress.Changes);

    var accepted = await client.DeliverStateAsync(
      new LinkStateRequest
      {
        Transfer = ByteString.CopyFrom(Transfer(LinkTestData.MembershipId, LinkTestData.MemberServerId).ToByteArray()),
      },
      headers, DateTime.UtcNow.AddSeconds(10), CancellationToken.None);
    var status = ProtoState.StateOperationStatus.Parser.ParseFrom(accepted.Status);
    Assert.True(status.Success);
    var stamped = Assert.Single(world.SiteStateIngress.Changes);
    Assert.Equal(session.SessionNumber, stamped.DeliverySessionNumber);
  }
}
