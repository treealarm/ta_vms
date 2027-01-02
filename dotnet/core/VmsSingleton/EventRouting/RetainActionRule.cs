namespace VmsSingleton.EventRouting;

/// <summary>One resolved target of a <c>retain_recording</c> action.</summary>
public sealed record RetainActionTarget(string CameraId, RetainRecordingCommand Command);

/// <summary>
/// The pure half of <c>retain_recording</c>: turns a subscription action and its trigger into the
/// ordered commands its targets receive. The Site router and the Node's local rule handler both
/// use it so the event id template, the hold start and the stable delivery key stay identical.
/// </summary>
public static class RetainActionRule
{
  public static IReadOnlyList<RetainActionTarget> Plan(
    SubscriptionSnapshot subscription, EventFacts trigger, ActionSpec action)
  {
    var parameters = action.Params;
    var timeout = parameters.GetProperty("timeout_seconds").GetInt32();
    var raiseAlarm = parameters.TryGetProperty("raise_alarm", out var raise) && raise.GetBoolean();
    var template = parameters.TryGetProperty("event_id", out var idTemplate)
      ? idTemplate.GetString()
      : null;

    var cameras = parameters.GetProperty("cameras").EnumerateArray()
      .Select(x => x.GetString()!)
      .ToList();

    // Every camera of one action shares the episode key except for the {camera_id} part of the
    // template: VmsFs opens one episode per (event_id, camera_id), so a rule that retains two
    // cameras leaves two episodes — which is what the operator asked for, and what makes a repeat
    // extend both rather than open two more.
    var targets = new List<RetainActionTarget>(cameras.Count);
    foreach (var camera in cameras)
    {
      var cameraId = camera == Routing.SourceCamera ? RequireSourceCamera(trigger) : camera;
      var eventId = Routing.ExpandTemplate(
        template ?? Routing.DefaultRetentionEventId, subscription.Id, trigger.ObjectId, cameraId);

      // The hold starts at the original event, not at the router's receipt time: after a
      // reconnect an older fact must not open a fresh hold window (plan 47e §3.3). The delivery
      // key repeats across retries of the same run action and target so VmsFs keeps one episode.
      var deliveryKey = $"{subscription.Id}:{trigger.Id}:{subscription.Version}:{action.Position}:{cameraId}";
      targets.Add(new RetainActionTarget(
        cameraId,
        new RetainRecordingCommand(
          eventId, timeout, raiseAlarm, trigger.OccurredAt, deliveryKey)));
    }
    return targets;
  }

  private static string RequireSourceCamera(EventFacts trigger) =>
    trigger.Prop("camera_id")
    ?? throw new InvalidOperationException(
      $"the event '{trigger.EventName}' carries no camera_id for '{Routing.SourceCamera}'");
}
