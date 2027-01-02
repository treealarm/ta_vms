using System.Text.Json;
using Vms.Cfg;
using VmsJournal;

namespace VmsCfg;

/// <summary>
/// Where a subscription can run, shown as an explicit availability mark in the admin GUI (plan
/// 47e §3.3). A subscription is local only when its event, conditions and every action are
/// computable on a Node and its targets stay on that same node; everything else — a relay or map
/// action, a cross-node selection, an unassigned camera, analytics confidence or a map-bound
/// selector — remains Site-only with the reason spelled out.
/// </summary>
public static class EventSubscriptionAvailability
{
  public const string Local = LocalReactionScopes.Local;
  public const string SiteOnly = LocalReactionScopes.SiteOnly;

  public sealed record Result(string Scope, string Detail);

  public static Result Evaluate(
    EventSubscription subscription, IReadOnlyDictionary<string, string> cameraServers,
    bool localExecutionAllowed = true)
  {
    // Legacy layouts have no Node local rule handler: the Site is the only executor there.
    if (!localExecutionAllowed)
      return new(SiteOnly, "legacy_deployment");
    if (subscription.Actions.Count == 0)
      return new(SiteOnly, "no_actions");
    if (subscription.Actions.Any(action =>
          !string.Equals(action.Kind, EventSubscriptionRules.RetainRecording, StringComparison.Ordinal)))
      return new(SiteOnly, "non_local_action");

    if (subscription.EventName is not (LocalReactionEvents.Sensor or LocalReactionEvents.DeviceState))
      return new(SiteOnly, "event_not_local");

    LocalReactionSelector selector;
    try
    {
      selector = SubscriptionJson.ParseSelector(subscription.SourceFilter);
    }
    catch (JsonException)
    {
      return new(SiteOnly, "invalid_selector");
    }
    if (selector.MinConfidence is not null)
      return new(SiteOnly, "requires_analytics");

    var explicitTargets = new List<string>();
    var usesSourceCamera = false;
    foreach (var action in subscription.Actions)
    {
      JsonElement parameters;
      try
      {
        parameters = SubscriptionJson.ParseObject(action.Params);
      }
      catch (JsonException)
      {
        return new(SiteOnly, "invalid_parameters");
      }
      if (parameters.ValueKind != JsonValueKind.Object ||
          !parameters.TryGetProperty("cameras", out var cameras) ||
          cameras.ValueKind != JsonValueKind.Array)
        return new(SiteOnly, "non_local_action");
      foreach (var item in cameras.EnumerateArray())
      {
        var camera = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        if (string.IsNullOrEmpty(camera))
          return new(SiteOnly, "non_local_action");
        if (string.Equals(camera, EventSubscriptionRules.SourceCamera, StringComparison.Ordinal))
        {
          if (subscription.EventName != LocalReactionEvents.Sensor)
            return new(SiteOnly, "panel_has_no_camera");
          usesSourceCamera = true;
        }
        else
        {
          explicitTargets.Add(camera);
        }
      }
    }

    if (subscription.EventName == LocalReactionEvents.Sensor)
    {
      if (selector.Kinds.Any(kind =>
            !string.Equals(kind, LocalReactionCompiler.DigitalInputPartKind, StringComparison.Ordinal)))
        return new(SiteOnly, "not_locally_matchable");
      if (selector.Props.Keys.Any(key => !LocalReactionCompiler.SensorEventProps.Contains(key)))
        return new(SiteOnly, "not_locally_matchable");
    }
    else
    {
      if (!string.Equals(subscription.ArmedCondition, EventSubscriptionRules.Any, StringComparison.Ordinal))
        return new(SiteOnly, "requires_map");
      if (selector.Kinds.Count > 0 || selector.CameraIds.Count > 0)
        return new(SiteOnly, "not_locally_matchable");
      if (selector.Props.Keys.Any(key => !LocalReactionCompiler.DeviceStateEventProps.Contains(key)))
        return new(SiteOnly, "not_locally_matchable");
      var scopedToPanel = selector.ObjectIds.Count > 0 ||
        (selector.Props.TryGetValue("source_kind", out var sourceKind) &&
         string.Equals(sourceKind, LocalReactionCompiler.FirePanelSourceKind, StringComparison.Ordinal));
      if (!scopedToPanel)
        return new(SiteOnly, "requires_map");
    }

    var nodes = new SortedSet<string>(StringComparer.Ordinal);
    foreach (var camera in explicitTargets.Concat(selector.CameraIds))
    {
      if (!cameraServers.TryGetValue(camera, out var server) || string.IsNullOrWhiteSpace(server))
        return new(SiteOnly, "camera_unassigned");
      nodes.Add(server);
    }
    if (nodes.Count > 1)
      return new(SiteOnly, "cross_node");

    if (selector.CameraIds.Count > 0)
      return new(Local, $"node:{nodes.First()}");

    if (subscription.EventName == LocalReactionEvents.DeviceState)
    {
      // Panel zones have no camera binding; the target cameras name the node whose slice must
      // carry the panel's zones.
      return explicitTargets.Count > 0 && nodes.Count == 1
        ? new(Local, $"node:{nodes.First()}")
        : new(SiteOnly, "requires_map");
    }

    if (explicitTargets.Count > 0)
    {
      // Without a camera-bound selector the trigger might come from another node, whose handler
      // has no target camera; the node compiler refuses the foreign camera on every node.
      return selector.ObjectIds.Count > 0
        ? new(SiteOnly, "requires_map")
        : new(SiteOnly, "cross_node");
    }

    if (usesSourceCamera)
    {
      return selector.ObjectIds.Count > 0
        ? new(SiteOnly, "requires_map")
        : new(Local, "any_node");
    }

    return new(SiteOnly, "non_local_action");
  }
}
