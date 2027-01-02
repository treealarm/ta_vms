using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsSingleton.Reactions;

namespace VmsSingleton.Tests;

// Plan 47e §2: the Node applies the map-computed arming boundaries on its own clock, once each,
// and a newer plan revision replaces the pending transitions without resurrecting executed ones.
public class NodeArmingRuntimeTests
{
  private const string CameraObjectId = "camera-object";
  private const string CameraId = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";

  private sealed class MutableClock(DateTime utcNow) : TimeProvider
  {
    public DateTime UtcNow { get; set; } = utcNow;

    public override DateTimeOffset GetUtcNow() => new(UtcNow, TimeSpan.Zero);
  }

  private sealed class FakeCfg : CfgService.CfgServiceClient
  {
    public NodeArmingPlanResponse Plan { get; set; } = new();
    public Queue<NodeArmingPlanResponse> Plans { get; } = new();
    public Queue<ApplyDueNodeArmingBoundariesResponse> ApplyResponses { get; } = new();
    public List<ulong> ApplyRequests { get; } = [];

    public override AsyncUnaryCall<NodeArmingPlanResponse> GetNodeArmingPlanAsync(
      GetNodeArmingPlanRequest request, CallOptions options) =>
      Unary(Plans.Count > 0 ? Plans.Dequeue() : Plan);

    public override AsyncUnaryCall<ApplyDueNodeArmingBoundariesResponse>
      ApplyDueNodeArmingBoundariesAsync(
        ApplyDueNodeArmingBoundariesRequest request, CallOptions options)
    {
      ApplyRequests.Add(request.PlanRevision);
      return Unary(ApplyResponses.Count > 0
        ? ApplyResponses.Dequeue()
        : new ApplyDueNodeArmingBoundariesResponse
        {
          Applied = true,
          Revision = request.PlanRevision,
        });
    }

    private static AsyncUnaryCall<T> Unary<T>(T response) => new(
      Task.FromResult(response),
      Task.FromResult(new Metadata()),
      () => Status.DefaultSuccess,
      () => [],
      () => { });
  }

  private static NodeArmingPlanResponse PlanRevision(
    ulong revision, bool transitionExecuted = false, DateTime? transitionAt = null)
  {
    var response = new NodeArmingPlanResponse
    {
      Revision = revision,
      ServerId = "node",
      AppliedAt = Timestamp.FromDateTime(DateTime.UtcNow),
    };
    response.Subjects.Add(new NodeArmingSubject
    {
      ObjectId = CameraObjectId,
      SourceKind = "camera",
      SourceId = CameraId,
      PartKind = "device",
      Armed = transitionExecuted,
      Mode = transitionExecuted ? "armed" : "disarmed",
      Source = "explicit",
    });
    if (transitionAt is { } at)
    {
      response.Transitions.Add(new NodeArmingTransition
      {
        ObjectId = CameraObjectId,
        At = Timestamp.FromDateTime(at),
        Armed = true,
        Mode = "armed",
        Source = "explicit",
        Executed = transitionExecuted,
        ReasonObjectIds = { CameraObjectId },
      });
    }
    return response;
  }

  [Fact]
  public async Task ADueBoundaryIsDrivenOnceAndNewRevisionsReplaceThePendingSet()
  {
    var start = new DateTime(2026, 1, 2, 7, 59, 0, DateTimeKind.Utc);
    var deadline = start.AddMinutes(1);
    var clock = new MutableClock(start);
    var cfg = new FakeCfg
    {
      Plan = PlanRevision(1, transitionAt: deadline),
    };
    var runtime = new NodeArmingRuntime(
      cfg, NullLogger<NodeArmingRuntime>.Instance, clock);

    // Before the deadline nothing is applied; the subject is still disarmed.
    var applied = await runtime.EnsureDueAsync(CancellationToken.None);
    Assert.Empty(applied);
    Assert.Empty(cfg.ApplyRequests);
    Assert.False((await runtime.GetStateAsync(CameraObjectId, CancellationToken.None))!.Armed);

    // At the deadline the local VmsCfg applies it and the runtime reflects the new state once.
    clock.UtcNow = deadline;
    var response = new ApplyDueNodeArmingBoundariesResponse { Applied = true, Revision = 1 };
    response.Boundaries.Add(new NodeArmingBoundaryApplied
    {
      ObjectId = CameraObjectId,
      SourceKind = "camera",
      SourceId = CameraId,
      PartKind = "device",
      At = Timestamp.FromDateTime(deadline),
      Armed = true,
      Mode = "armed",
      Source = "explicit",
      ReasonObjectIds = { CameraObjectId },
    });
    cfg.ApplyResponses.Enqueue(response);
    applied = await runtime.EnsureDueAsync(CancellationToken.None);
    var boundary = Assert.Single(applied);
    Assert.Equal(CameraObjectId, boundary.ObjectId);
    Assert.Equal([1UL], cfg.ApplyRequests);
    Assert.True((await runtime.GetStateAsync(CameraObjectId, CancellationToken.None))!.Armed);

    // Asking again at the same time drives nothing more: the boundary is no longer pending.
    applied = await runtime.EnsureDueAsync(CancellationToken.None);
    Assert.Empty(applied);
    Assert.Single(cfg.ApplyRequests);

    // A newer plan revision with the boundary already executed (watermark in ta_cfg) replaces
    // the plan without re-applying anything, even after a clock rollback.
    cfg.Plan = PlanRevision(2, transitionExecuted: true, transitionAt: deadline);
    runtime.NotifyPlanChanged();
    clock.UtcNow = deadline.AddHours(-1);
    applied = await runtime.EnsureDueAsync(CancellationToken.None);
    Assert.Empty(applied);
    Assert.Equal(2UL, runtime.Revision);
    Assert.True((await runtime.GetStateAsync(CameraObjectId, CancellationToken.None))!.Armed);
  }

  [Fact]
  public async Task AStaleRevisionReloadsTheNewerPlanBeforeDrivingBoundaries()
  {
    var start = new DateTime(2026, 1, 2, 8, 0, 0, DateTimeKind.Utc);
    var clock = new MutableClock(start);
    var cfg = new FakeCfg
    {
      Plan = PlanRevision(2),
    };
    cfg.Plans.Enqueue(PlanRevision(1, transitionAt: start));
    cfg.ApplyResponses.Enqueue(new ApplyDueNodeArmingBoundariesResponse
    {
      Applied = false,
      Revision = 2,
    });
    cfg.ApplyResponses.Enqueue(new ApplyDueNodeArmingBoundariesResponse
    {
      Applied = true,
      Revision = 2,
    });
    var runtime = new NodeArmingRuntime(
      cfg, NullLogger<NodeArmingRuntime>.Instance, clock);

    // The first ApplyDue is refused as stale (a newer plan arrived in the local VmsCfg); the
    // runtime reloads it, sees no unexecuted pending boundary in the new revision, and stops.
    var applied = await runtime.EnsureDueAsync(CancellationToken.None);
    Assert.Empty(applied);
    Assert.Equal(2UL, runtime.Revision);
    Assert.Single(cfg.ApplyRequests);
  }
}
