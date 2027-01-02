using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using VmsJournal;

namespace VmsCfg;

public sealed record AppliedArmingBoundary(
  string ObjectId,
  string SourceKind,
  string SourceId,
  string PartKind,
  string PartToken,
  DateTime At,
  bool Armed,
  string Mode,
  string Source,
  string SourceObjectId,
  bool Bypassed,
  string[] ReasonObjectIds);

public sealed record ApplyDueArmingResult(
  bool Applied,
  long Revision,
  IReadOnlyList<AppliedArmingBoundary> Boundaries);

/// <summary>
/// Plan 47e §2: materializes the executable arming plan from a verified map slice into the local
/// ta_cfg, keeps the per-subject execution watermark across revisions and applies due bypass
/// boundaries atomically. The watermark is compared against the boundary time, not the wall clock,
/// so a clock rollback can never restore an exclusion that has already expired (plan 47 contract:
/// changes are not sorted by UTC after the fact).
/// </summary>
public static class NodeArmingPlanStore
{
  public const string PlanChangedTopic = "node-arming-plan-changed";

  private static readonly HashSet<string> CameraPartKinds = new(StringComparer.Ordinal)
  {
    "device",
  };

  /// <summary>
  /// Replaces the stored plan with a newer map slice revision, applies boundaries already due at
  /// <paramref name="now"/> and updates camera_states from the resulting effective state. Returns
  /// true when the plan revision changed. The caller holds the apply transaction.
  /// </summary>
  internal static async Task<bool> SyncAsync(
    VmsCfgDbContext db,
    NodeConfigMapSlice slice,
    string serverId,
    DateTime now,
    NodeConfigInvalidationTracker? tracker,
    CancellationToken ct)
  {
    byte[] payload;
    MapSliceDocument document;
    try
    {
      payload = Convert.FromBase64String(slice.PayloadBase64 ?? string.Empty);
      document = MapSliceCodec.Deserialize(payload);
      MapSliceCodec.Validate(document);
    }
    catch (Exception ex) when (ex is FormatException or InvalidDataException)
    {
      throw new NodeConfigApplyRejectedException(
        $"map slice payload is invalid: {ex.Message}", ex);
    }
    if (!string.Equals(document.ServerId, serverId, StringComparison.Ordinal))
      throw new NodeConfigApplyRejectedException(
        $"map slice addresses node '{document.ServerId}', not '{serverId}'");
    if (slice.Revision <= 0 || slice.Revision > long.MaxValue)
      throw new NodeConfigApplyRejectedException("map slice revision is out of range");

    var revision = (long)slice.Revision;
    var state = await db.NodeArmingPlanStates.SingleOrDefaultAsync(s => s.Id == 1, ct);
    if (state is not null)
    {
      if (revision < state.Revision)
        throw new NodeConfigApplyRejectedException(
          $"map slice revision {revision} is older than the applied arming plan revision {state.Revision}");
      if (revision == state.Revision)
        return false;
    }

    var existingSubjects = await db.NodeArmingSubjects.ToListAsync(ct);
    var existingTransitions = await db.NodeArmingTransitions.ToListAsync(ct);
    db.NodeArmingTransitions.RemoveRange(existingTransitions);
    db.NodeArmingSubjects.RemoveRange(existingSubjects);
    await db.SaveChangesAsync(ct);
    db.ChangeTracker.Clear();

    foreach (var subject in document.Arming.Subjects)
    {
      db.NodeArmingSubjects.Add(new DbNodeArmingSubject
      {
        ObjectId = subject.ObjectId,
        SourceKind = subject.SourceKind,
        SourceId = subject.SourceId,
        PartKind = subject.PartKind,
        PartToken = subject.PartToken ?? string.Empty,
        Armed = subject.Armed,
        Mode = subject.Mode,
        Source = subject.Source,
        SourceObjectId = subject.SourceObjectId ?? string.Empty,
        Bypassed = subject.Bypassed,
        BypassUntil = subject.BypassUntil,
        PlanRevision = revision,
        AlarmEnabled = subject.AlarmEnabled,
        TriggerOn = string.IsNullOrWhiteSpace(subject.TriggerOn) ? null : subject.TriggerOn,
      });
    }
    await db.SaveChangesAsync(ct);

    var existingParts = await db.NodeMapParts.ToListAsync(ct);
    db.NodeMapParts.RemoveRange(existingParts);
    await db.SaveChangesAsync(ct);
    db.ChangeTracker.Clear();
    foreach (var part in document.Parts)
    {
      db.NodeMapParts.Add(new DbNodeMapPart
      {
        ObjectId = part.ObjectId,
        SourceKind = part.SourceKind,
        SourceId = part.SourceId,
        PartKind = part.PartKind,
        PartToken = part.PartToken ?? string.Empty,
      });
    }
    await db.SaveChangesAsync(ct);
    db.ChangeTracker.Clear();

    foreach (var transition in document.Arming.Transitions)
    {
      db.NodeArmingTransitions.Add(new DbNodeArmingTransition
      {
        ObjectId = transition.ObjectId,
        At = transition.At,
        Armed = transition.Armed,
        Mode = transition.Mode,
        Source = transition.Source,
        SourceObjectId = transition.SourceObjectId ?? string.Empty,
        Bypassed = transition.Bypassed,
        BypassUntil = transition.BypassUntil,
        ReasonObjectIds = transition.ReasonObjectIds.ToArray(),
        PlanRevision = revision,
      });
    }

    if (state is not null)
      state = await db.NodeArmingPlanStates.SingleAsync(s => s.Id == 1, ct);
    else
    {
      state = new DbNodeArmingPlanState { Id = 1 };
      db.NodeArmingPlanStates.Add(state);
    }
    state.Revision = revision;
    state.ServerId = serverId;
    state.AppliedAt = now;
    await db.SaveChangesAsync(ct);

    // The plan's initial state is the new effective arming of every subject; a camera's editable
    // flag in camera_states follows it at once, and due boundaries then move it further in the
    // same transaction.
    var cameraSubjects = document.Arming.Subjects
      .Where(s => string.Equals(s.SourceKind, "camera", StringComparison.Ordinal) &&
                  CameraPartKinds.Contains(s.PartKind))
      .ToList();
    if (cameraSubjects.Count > 0)
    {
      var cameraStates = await db.CameraStates.ToListAsync(ct);
      var cameraStateById = cameraStates.ToDictionary(s => s.CameraId, StringComparer.Ordinal);
      foreach (var subject in cameraSubjects)
      {
        if (!cameraStateById.TryGetValue(subject.SourceId, out var cameraState))
        {
          cameraState = new DbCameraState { CameraId = subject.SourceId };
          cameraStates.Add(cameraState);
          cameraStateById[subject.SourceId] = cameraState;
          db.CameraStates.Add(cameraState);
        }
        cameraState.Armed = subject.Armed;
      }
      tracker?.Observe(db);
      await db.SaveChangesAsync(ct);
    }

    await ApplyDueCoreAsync(db, revision, now, tracker, ct);
    return true;
  }

  /// <summary>Applies the boundaries of the plan that are due at <paramref name="now"/>.</summary>
  public static async Task<ApplyDueArmingResult> ApplyDueAsync(
    VmsCfgDbContext db,
    long planRevision,
    DateTime now,
    CancellationToken ct)
  {
    var relational = db.Database.IsRelational();
    await using var tx = relational && db.Database.CurrentTransaction is null
      ? await db.Database.BeginTransactionAsync(ct)
      : null;
    if (relational)
      await AcquirePlanLockAsync(db, ct);

    var state = await db.NodeArmingPlanStates.AsNoTracking().SingleOrDefaultAsync(s => s.Id == 1, ct);
    if (state is null)
    {
      if (tx is not null)
        await tx.CommitAsync(ct);
      return new ApplyDueArmingResult(false, 0, []);
    }
    if (planRevision != state.Revision)
    {
      if (tx is not null)
        await tx.CommitAsync(ct);
      return new ApplyDueArmingResult(false, state.Revision, []);
    }

    var applied = await ApplyDueCoreAsync(db, planRevision, now, tracker: null, ct);
    if (tx is not null)
      await tx.CommitAsync(ct);
    return new ApplyDueArmingResult(true, state.Revision, applied);
  }

  private static async Task<IReadOnlyList<AppliedArmingBoundary>> ApplyDueCoreAsync(
    VmsCfgDbContext db,
    long planRevision,
    DateTime now,
    NodeConfigInvalidationTracker? tracker,
    CancellationToken ct)
  {
    var subjects = await db.NodeArmingSubjects.ToListAsync(ct);
    if (subjects.Count == 0)
      return [];
    var subjectById = subjects.ToDictionary(s => s.ObjectId, StringComparer.Ordinal);
    var transitions = await db.NodeArmingTransitions.AsNoTracking()
      .Where(t => t.PlanRevision == planRevision && t.At <= now)
      .OrderBy(t => t.At)
      .ThenBy(t => t.ObjectId)
      .ToListAsync(ct);
    if (transitions.Count == 0)
      return [];

    var executions = await db.NodeArmingExecutions.ToListAsync(ct);
    var executionById = executions.ToDictionary(e => e.ObjectId, StringComparer.Ordinal);
    var applied = new List<AppliedArmingBoundary>();
    var cameraStates = await db.CameraStates.ToListAsync(ct);
    var cameraStateById = cameraStates.ToDictionary(s => s.CameraId, StringComparer.Ordinal);

    foreach (var transition in transitions)
    {
      if (!subjectById.TryGetValue(transition.ObjectId, out var subject))
        continue;
      if (executionById.TryGetValue(transition.ObjectId, out var executed) &&
          transition.At <= executed.LastExecutedAt)
        continue;

      subject.Armed = transition.Armed;
      subject.Mode = transition.Mode;
      subject.Source = transition.Source;
      subject.SourceObjectId = transition.SourceObjectId;
      subject.Bypassed = transition.Bypassed;
      subject.BypassUntil = transition.BypassUntil;

      if (IsCameraSubject(subject))
      {
        if (!cameraStateById.TryGetValue(subject.SourceId, out var cameraState))
        {
          cameraState = new DbCameraState { CameraId = subject.SourceId };
          cameraStates.Add(cameraState);
          cameraStateById[subject.SourceId] = cameraState;
          db.CameraStates.Add(cameraState);
        }
        cameraState.Armed = transition.Armed;
      }

      if (executed is null)
      {
        executed = new DbNodeArmingExecution { ObjectId = transition.ObjectId };
        executions.Add(executed);
        executionById[transition.ObjectId] = executed;
        db.NodeArmingExecutions.Add(executed);
      }
      executed.LastExecutedAt = transition.At;
      executed.PlanRevision = planRevision;
      executed.ExecutedAt = now;

      applied.Add(new AppliedArmingBoundary(
        transition.ObjectId,
        subject.SourceKind,
        subject.SourceId,
        subject.PartKind,
        subject.PartToken,
        transition.At,
        transition.Armed,
        transition.Mode,
        transition.Source,
        transition.SourceObjectId,
        transition.Bypassed,
        transition.ReasonObjectIds));
    }

    tracker?.Observe(db);
    await db.SaveChangesAsync(ct);
    return applied;
  }

  private static bool IsCameraSubject(DbNodeArmingSubject subject) =>
    string.Equals(subject.SourceKind, "camera", StringComparison.Ordinal) &&
    CameraPartKinds.Contains(subject.PartKind);

  private static async Task AcquirePlanLockAsync(VmsCfgDbContext db, CancellationToken ct)
  {
    var connection = (Npgsql.NpgsqlConnection)db.Database.GetDbConnection();
    var transaction = (Npgsql.NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
    await using var command = new Npgsql.NpgsqlCommand(
      "SELECT pg_advisory_xact_lock(hashtext('node_arming_plan'));",
      connection, transaction);
    await command.ExecuteNonQueryAsync(ct);
  }
}
