using Vms.Cfg;

namespace VmsCfg.Tests;

public class EventSubscriptionAvailabilityTests
{
  private const string CameraA = "camera-a";
  private const string CameraB = "camera-b";
  private const string CameraC = "camera-c";
  private const string ZoneObjectId = "11111111-1111-1111-1111-111111111111";
  private const string NodeOne = "node-1";
  private const string NodeTwo = "node-2";

  [Fact]
  public void LocalFollowsCameraAssignmentAndIsRechecked()
  {
    var subscription = SensorSubscription(
      selector: "{\"camera_ids\":[\"" + CameraA + "\"]}",
      cameras: [CameraA]);

    var first = Evaluate(subscription, new Dictionary<string, string> { [CameraA] = NodeOne });
    Assert.Equal(EventSubscriptionAvailability.Local, first.Scope);
    Assert.Equal($"node:{NodeOne}", first.Detail);

    // A move of the camera to another node changes the mark without touching the subscription.
    var moved = Evaluate(subscription, new Dictionary<string, string> { [CameraA] = NodeTwo });
    Assert.Equal(EventSubscriptionAvailability.Local, moved.Scope);
    Assert.Equal($"node:{NodeTwo}", moved.Detail);

    var unassigned = Evaluate(subscription, new Dictionary<string, string>());
    Assert.Equal(EventSubscriptionAvailability.SiteOnly, unassigned.Scope);
    Assert.Equal("camera_unassigned", unassigned.Detail);
  }

  [Fact]
  public void CrossNodeOrForeignTargetStaysSiteOnly()
  {
    var subscription = SensorSubscription(
      selector: "{\"camera_ids\":[\"" + CameraA + "\"]}",
      cameras: [CameraB]);

    var crossNode = Evaluate(subscription, new Dictionary<string, string>
    {
      [CameraA] = NodeOne,
      [CameraB] = NodeTwo,
    });
    Assert.Equal(EventSubscriptionAvailability.SiteOnly, crossNode.Scope);
    Assert.Equal("cross_node", crossNode.Detail);

    var foreignUnassigned = SensorSubscription(
      selector: "{\"camera_ids\":[\"" + CameraA + "\"]}",
      cameras: [CameraC]);
    var missing = Evaluate(foreignUnassigned, new Dictionary<string, string> { [CameraA] = NodeOne });
    Assert.Equal(EventSubscriptionAvailability.SiteOnly, missing.Scope);
    Assert.Equal("camera_unassigned", missing.Detail);
  }

  [Fact]
  public void NonLocalActionsAndSelectorsStaySiteOnly()
  {
    var servers = new Dictionary<string, string> { [CameraA] = NodeOne };

    var relay = SensorSubscription(selector: "{}", cameras: [CameraA]);
    relay.Actions[0] = new SubscriptionAction
    {
      Position = 0,
      Kind = EventSubscriptionRules.SetRelay,
      Params = "{\"camera_id\":\"" + CameraA + "\",\"token\":\"lamp\",\"active\":true}",
    };
    Assert.Equal("non_local_action", Evaluate(relay, servers).Detail);

    var emit = SensorSubscription(selector: "{}", cameras: [CameraA]);
    emit.Actions[0] = new SubscriptionAction
    {
      Position = 0,
      Kind = EventSubscriptionRules.EmitEvent,
      Params = "{\"object_id\":\"source\",\"event_name\":\"sensor\"}",
    };
    Assert.Equal("non_local_action", Evaluate(emit, servers).Detail);

    var analytics = SensorSubscription(
      selector: "{\"camera_ids\":[\"" + CameraA + "\"],\"props\":{\"min_confidence\":0.8}}",
      cameras: [CameraA]);
    Assert.Equal("requires_analytics", Evaluate(analytics, servers).Detail);

    var relayKind = SensorSubscription(
      selector: "{\"camera_ids\":[\"" + CameraA + "\"],\"kinds\":[\"relay\"]}",
      cameras: [CameraA]);
    Assert.Equal("not_locally_matchable", Evaluate(relayKind, servers).Detail);

    var unknownProp = SensorSubscription(
      selector: "{\"camera_ids\":[\"" + CameraA + "\"],\"props\":{\"confidence\":\"0.9\"}}",
      cameras: [CameraA]);
    Assert.Equal("not_locally_matchable", Evaluate(unknownProp, servers).Detail);

    var armedPanel = DeviceStateSubscription(armedCondition: "armed");
    Assert.Equal("requires_map", Evaluate(armedPanel, servers).Detail);

    var unscopedPanel = DeviceStateSubscription(selector: "{}");
    Assert.Equal("requires_map", Evaluate(unscopedPanel, servers).Detail);
  }

  [Fact]
  public void OwnCameraAndPanelRulesAreLocalAndLegacyStaysSiteOnly()
  {
    var servers = new Dictionary<string, string> { [CameraA] = NodeOne };

    var ownSource = SensorSubscription(selector: "{}", cameras: [EventSubscriptionRules.SourceCamera]);
    var anyNode = Evaluate(ownSource, servers);
    Assert.Equal(EventSubscriptionAvailability.Local, anyNode.Scope);
    Assert.Equal("any_node", anyNode.Detail);

    var mapScoped = SensorSubscription(
      selector: "{\"object_ids\":[\"" + ZoneObjectId + "\"]}",
      cameras: [EventSubscriptionRules.SourceCamera]);
    Assert.Equal("requires_map", Evaluate(mapScoped, servers).Detail);

    var panel = DeviceStateSubscription(selector: "{\"object_ids\":[\"" + ZoneObjectId + "\"]}");
    var panelLocal = Evaluate(panel, servers);
    Assert.Equal(EventSubscriptionAvailability.Local, panelLocal.Scope);
    Assert.Equal($"node:{NodeOne}", panelLocal.Detail);

    var panelSourceCamera = DeviceStateSubscription(
      selector: "{\"object_ids\":[\"" + ZoneObjectId + "\"]}",
      cameras: [EventSubscriptionRules.SourceCamera]);
    Assert.Equal("panel_has_no_camera", Evaluate(panelSourceCamera, servers).Detail);

    var legacy = EventSubscriptionAvailability.Evaluate(ownSource, servers, localExecutionAllowed: false);
    Assert.Equal(EventSubscriptionAvailability.SiteOnly, legacy.Scope);
    Assert.Equal("legacy_deployment", legacy.Detail);
  }

  private static EventSubscriptionAvailability.Result Evaluate(
    EventSubscription subscription, IReadOnlyDictionary<string, string> servers) =>
    EventSubscriptionAvailability.Evaluate(subscription, servers);

  private static EventSubscription SensorSubscription(
    string selector, IReadOnlyList<string> cameras, string armedCondition = "any")
  {
    var subscription = new EventSubscription
    {
      Id = "22222222-2222-2222-2222-222222222222",
      Name = "sensor-retain",
      Enabled = true,
      EventName = "sensor",
      SourceFilter = selector,
      ArmedCondition = armedCondition,
      CooldownMs = 1000,
    };
    subscription.Actions.Add(RetainAction(cameras));
    return subscription;
  }

  private static EventSubscription DeviceStateSubscription(
    string selector = "{\"object_ids\":[\"" + ZoneObjectId + "\"]}",
    string armedCondition = "any",
    IReadOnlyList<string>? cameras = null)
  {
    var subscription = new EventSubscription
    {
      Id = "33333333-3333-3333-3333-333333333333",
      Name = "panel-retain",
      Enabled = true,
      EventName = "device_state",
      SourceFilter = selector,
      ArmedCondition = armedCondition,
      CooldownMs = 1000,
    };
    subscription.Actions.Add(RetainAction(cameras ?? [CameraA]));
    return subscription;
  }

  private static SubscriptionAction RetainAction(IReadOnlyList<string> cameras) => new()
  {
    Position = 0,
    Kind = EventSubscriptionRules.RetainRecording,
    Params = "{\"cameras\":[" + string.Join(",", cameras.Select(c => $"\"{c}\""))
      + "],\"timeout_seconds\":30}",
  };
}
