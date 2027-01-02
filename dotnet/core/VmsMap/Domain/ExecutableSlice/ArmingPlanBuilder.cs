using VmsJournal;
using VmsMap.Domain.Arming;

namespace VmsMap.Domain.ExecutableSlice;

/// <summary>One armable device part as the map's tables describe it.</summary>
public sealed record ArmingPlanSubjectRow(
  string ObjectId,
  string SourceKind,
  string SourceId,
  string PartKind,
  string PartToken,
  string Mode,
  DateTime? BypassUntil,
  string? RestoreMode,
  bool AlarmEnabled = false,
  string? TriggerOn = null);

/// <summary>One container on the walk from a device's reference replica up to the root, nearest
/// first. A null <see cref="Armed"/> means the container carries no arming row and follows its
/// parent.</summary>
public sealed record ArmingPlanContainerRow(
  string ObjectId,
  bool? Armed,
  DateTime? BypassUntil,
  string? RestoreMode);

/// <summary>
/// Computes the 47e executable arming plan for a Node's device parts: the initial effective arming
/// and every boundary at which it changes, including exclusions carried by ancestors. The rules
/// are the same ones <see cref="EffectiveArmingResolver"/> resolves with and
/// <see cref="NodeArmingService.ExpireBypassAsync"/> / ArmingBypassSweep expire with: an explicit
/// mode wins; `inherit` follows the nearest explicit container row; an unset camera is off while a
/// sensor under it follows the camera's own flag; a deadline rewrites the row to its
/// `restore_mode` (`inherit` means the row disappears and the walk continues upward).
/// </summary>
public static class ArmingPlanBuilder
{
  private const string DevicePart = DeviceObjectId.DevicePart;
  private const string DigitalInputPart = DeviceObjectId.DigitalInputPart;

  private sealed record EffectiveState(
    bool Armed, string Mode, string Source, string SourceObjectId, bool Bypassed);

  private sealed class MutableDevice(string mode, DateTime? until, string? restoreMode)
  {
    public string Mode { get; set; } = mode;
    public DateTime? BypassUntil { get; set; } = until;
    public string? RestoreMode { get; set; } = restoreMode;
  }

  private sealed class MutableContainer(
    string objectId, bool? armed, DateTime? until, string? restoreMode)
  {
    public string ObjectId { get; } = objectId;
    public bool? Armed { get; set; } = armed;
    public DateTime? BypassUntil { get; set; } = until;
    public string? RestoreMode { get; set; } = restoreMode;
  }

  public static MapSliceArmingPlan Build(
    IReadOnlyList<ArmingPlanSubjectRow> subjects,
    IReadOnlyDictionary<string, IReadOnlyList<ArmingPlanContainerRow>> spaceChains,
    IReadOnlyDictionary<string, bool> cameraFlags)
  {
    var planSubjects = new List<MapSliceArmingSubject>();
    var planTransitions = new List<MapSliceArmingTransition>();

    foreach (var subject in subjects.OrderBy(s => s.ObjectId, StringComparer.Ordinal))
    {
      var chainRows = spaceChains.TryGetValue(subject.SourceId, out var rows) ? rows : [];
      var device = new MutableDevice(subject.Mode, subject.BypassUntil, subject.RestoreMode);
      var chain = chainRows
        .Select(r => new MutableContainer(r.ObjectId, r.Armed, r.BypassUntil, r.RestoreMode))
        .ToList();
      var chainIds = chainRows.Select(r => r.ObjectId).ToList();
      var cameraFlag = cameraFlags.GetValueOrDefault(subject.SourceId);

      var initial = Evaluate(subject.PartKind, device, chain, cameraFlag);
      planSubjects.Add(new MapSliceArmingSubject
      {
        ObjectId = subject.ObjectId,
        SourceKind = subject.SourceKind,
        SourceId = subject.SourceId,
        PartKind = subject.PartKind,
        PartToken = subject.PartToken,
        Armed = initial.Armed,
        Mode = initial.Mode,
        Source = initial.Source,
        SourceObjectId = initial.SourceObjectId,
        Bypassed = initial.Bypassed,
        BypassUntil = CurrentDeadline(initial, device),
        AlarmEnabled = subject.AlarmEnabled,
        TriggerOn = string.IsNullOrWhiteSpace(subject.TriggerOn) ? null : subject.TriggerOn,
      });

      var events = new List<(DateTime At, string ObjectId, bool IsDevice)>();
      if (device.BypassUntil is { } ownDeadline)
        events.Add((Utc(ownDeadline), subject.ObjectId, true));
      for (var i = 0; i < chain.Count; i++)
      {
        if (chain[i].BypassUntil is { } deadline)
          events.Add((Utc(deadline), chainIds[i], false));
      }
      if (events.Count == 0)
        continue;

      var previous = initial;
      foreach (var group in events
                 .OrderBy(e => e.At)
                 .ThenBy(e => e.IsDevice ? 0 : 1)
                 .ThenBy(e => e.ObjectId, StringComparer.Ordinal)
                 .GroupBy(e => e.At))
      {
        var reasons = new List<string>();
        foreach (var boundary in group)
        {
          if (boundary.IsDevice)
          {
            if (device.BypassUntil is { } deadline && Utc(deadline) == boundary.At)
            {
              device.Mode = string.IsNullOrWhiteSpace(device.RestoreMode)
                ? ArmMode.Inherit
                : device.RestoreMode!;
              device.BypassUntil = null;
              device.RestoreMode = null;
              reasons.Add(subject.ObjectId);
            }
            continue;
          }

          var index = chainIds.IndexOf(boundary.ObjectId);
          if (index < 0)
            continue;
          var container = chain[index];
          if (container.BypassUntil is not { } containerDeadline ||
              Utc(containerDeadline) != boundary.At)
            continue;
          container.Armed = ArmMode.Value(string.IsNullOrWhiteSpace(container.RestoreMode)
            ? ArmMode.Inherit
            : container.RestoreMode);
          container.BypassUntil = null;
          container.RestoreMode = null;
          reasons.Add(boundary.ObjectId);
        }

        var next = Evaluate(subject.PartKind, device, chain, cameraFlag);
        if (next == previous)
          continue;
        previous = next;
        planTransitions.Add(new MapSliceArmingTransition
        {
          ObjectId = subject.ObjectId,
          SourceKind = subject.SourceKind,
          SourceId = subject.SourceId,
          PartKind = subject.PartKind,
          PartToken = subject.PartToken,
          At = group.Key,
          Armed = next.Armed,
          Mode = next.Mode,
          Source = next.Source,
          SourceObjectId = next.SourceObjectId,
          Bypassed = next.Bypassed,
          BypassUntil = CurrentDeadline(next, device),
          ReasonObjectIds = reasons.Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList(),
        });
      }
    }

    return new MapSliceArmingPlan
    {
      Subjects = planSubjects,
      Transitions = planTransitions,
    };
  }

  private static EffectiveState Evaluate(
    string partKind, MutableDevice device, IReadOnlyList<MutableContainer> chain, bool cameraFlag)
  {
    var zone = chain.FirstOrDefault(c => c.Armed is not null);

    if (string.Equals(device.Mode, ArmMode.Armed, StringComparison.Ordinal))
      return new EffectiveState(
        true, ArmMode.Armed, EffectiveArmingResolver.Explicit, string.Empty, false);

    if (string.Equals(device.Mode, ArmMode.Disarmed, StringComparison.Ordinal))
    {
      var bypassed = CanBeBypassed(partKind) && zone is { Armed: true };
      return new EffectiveState(
        false, ArmMode.Disarmed, EffectiveArmingResolver.Explicit,
        bypassed ? zone!.ObjectId : string.Empty, bypassed);
    }

    if (zone is not null)
      return new EffectiveState(
        zone.Armed!.Value, ArmMode.Inherit, EffectiveArmingResolver.Space, zone.ObjectId, false);

    // Nothing above the camera is set. A camera is off; a sensor under that camera follows the
    // camera's own effective flag, which is the same answer EffectiveArmingResolver returns.
    return string.Equals(partKind, DevicePart, StringComparison.Ordinal)
      ? new EffectiveState(false, ArmMode.Inherit, EffectiveArmingResolver.None, string.Empty, false)
      : new EffectiveState(
          cameraFlag, ArmMode.Inherit, EffectiveArmingResolver.Camera, string.Empty, false);
  }

  private static DateTime? CurrentDeadline(EffectiveState state, MutableDevice device) =>
    string.Equals(state.Mode, ArmMode.Disarmed, StringComparison.Ordinal) &&
    device.BypassUntil is { } until
      ? Utc(until)
      : null;

  private static bool CanBeBypassed(string partKind) =>
    string.Equals(partKind, DevicePart, StringComparison.Ordinal) ||
    string.Equals(partKind, DigitalInputPart, StringComparison.Ordinal);

  private static DateTime Utc(DateTime value) => value.Kind switch
  {
    DateTimeKind.Utc => value,
    DateTimeKind.Local => value.ToUniversalTime(),
    _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
  };
}
