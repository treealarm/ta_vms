using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Vms.Cfg;

namespace VmsCfg;

/// <summary>
/// Local VmsCfg side of the Node arming plan (plan 47e §2): serves the materialized plan to the
/// Node's VmsSingleton and applies due bypass boundaries atomically on its request.
/// </summary>
public sealed class NodeArmingPlanService(
  IDbContextFactory<VmsCfgDbContext> dbFactory,
  TimeProvider? clock = null)
{
  private readonly TimeProvider _clock = clock ?? TimeProvider.System;

  public async Task<NodeArmingPlanResponse> GetPlanAsync(string? serverId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var state = await db.NodeArmingPlanStates.AsNoTracking()
      .SingleOrDefaultAsync(s => s.Id == 1, ct);
    if (state is null)
      return new NodeArmingPlanResponse();
    if (!string.IsNullOrWhiteSpace(serverId) &&
        !string.Equals(state.ServerId, serverId.Trim(), StringComparison.Ordinal))
      return new NodeArmingPlanResponse();

    var executions = (await db.NodeArmingExecutions.AsNoTracking().ToListAsync(ct))
      .ToDictionary(e => e.ObjectId, StringComparer.Ordinal);
    var response = new NodeArmingPlanResponse
    {
      Revision = (ulong)Math.Max(0, state.Revision),
      ServerId = state.ServerId,
      AppliedAt = Timestamp.FromDateTime(Utc(state.AppliedAt)),
    };
    var subjects = await db.NodeArmingSubjects.AsNoTracking()
      .OrderBy(s => s.ObjectId)
      .ToListAsync(ct);
    foreach (var subject in subjects)
    {
      var message = new NodeArmingSubject
      {
        ObjectId = subject.ObjectId,
        SourceKind = subject.SourceKind,
        SourceId = subject.SourceId,
        PartKind = subject.PartKind,
        PartToken = subject.PartToken,
        Armed = subject.Armed,
        Mode = subject.Mode,
        Source = subject.Source,
        SourceObjectId = subject.SourceObjectId,
        Bypassed = subject.Bypassed,
        AlarmEnabled = subject.AlarmEnabled,
        TriggerOn = subject.TriggerOn ?? string.Empty,
      };
      if (subject.BypassUntil is { } until)
        message.BypassUntil = Timestamp.FromDateTime(Utc(until));
      if (executions.TryGetValue(subject.ObjectId, out var execution))
        message.LastExecutedBoundary = Timestamp.FromDateTime(Utc(execution.LastExecutedAt));
      response.Subjects.Add(message);
    }

    // Only the boundaries not yet behind their subject's execution watermark are still to drive;
    // passing the rest would make a clock rollback look like new work.
    var transitions = await db.NodeArmingTransitions.AsNoTracking()
      .OrderBy(t => t.At)
      .ThenBy(t => t.ObjectId)
      .ToListAsync(ct);
    foreach (var transition in transitions)
    {
      var executed = executions.TryGetValue(transition.ObjectId, out var execution) &&
                     transition.At <= execution.LastExecutedAt;
      var message = new NodeArmingTransition
      {
        ObjectId = transition.ObjectId,
        At = Timestamp.FromDateTime(Utc(transition.At)),
        Armed = transition.Armed,
        Mode = transition.Mode,
        Source = transition.Source,
        SourceObjectId = transition.SourceObjectId,
        Bypassed = transition.Bypassed,
        Executed = executed,
      };
      if (transition.BypassUntil is { } until)
        message.BypassUntil = Timestamp.FromDateTime(Utc(until));
      message.ReasonObjectIds.AddRange(transition.ReasonObjectIds);
      response.Transitions.Add(message);
    }
    return response;
  }

  public async Task<ApplyDueNodeArmingBoundariesResponse> ApplyDueAsync(
    ulong planRevision, CancellationToken ct)
  {
    if (planRevision == 0 || planRevision > long.MaxValue)
      throw new InvalidOperationException("plan_revision is out of range");
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var result = await NodeArmingPlanStore.ApplyDueAsync(
      db, (long)planRevision, _clock.GetUtcNow().UtcDateTime, ct);
    var response = new ApplyDueNodeArmingBoundariesResponse
    {
      Applied = result.Applied,
      Revision = (ulong)Math.Max(0, result.Revision),
    };
    foreach (var boundary in result.Boundaries)
    {
      var message = new NodeArmingBoundaryApplied
      {
        ObjectId = boundary.ObjectId,
        SourceKind = boundary.SourceKind,
        SourceId = boundary.SourceId,
        PartKind = boundary.PartKind,
        PartToken = boundary.PartToken,
        At = Timestamp.FromDateTime(Utc(boundary.At)),
        Armed = boundary.Armed,
        Mode = boundary.Mode,
        Source = boundary.Source,
        SourceObjectId = boundary.SourceObjectId,
        Bypassed = boundary.Bypassed,
      };
      message.ReasonObjectIds.AddRange(boundary.ReasonObjectIds);
      response.Boundaries.Add(message);
    }
    return response;
  }

  private static DateTime Utc(DateTime value) => value.Kind switch
  {
    DateTimeKind.Utc => value,
    DateTimeKind.Local => value.ToUniversalTime(),
    _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
  };
}
