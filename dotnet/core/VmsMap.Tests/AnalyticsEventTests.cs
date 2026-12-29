using System;
using System.Linq;
using Dapr.Client;
using Dapr.Messaging.PublishSubscribe;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsLog;
using VmsMap.Adapter;
using VmsMap.Clients;
using VmsMap.Domain;

namespace VmsMap.Tests;

// A detection becomes one journal row, named by its external detection uid. The id is what makes
// the publisher's at-least-once delivery harmless, and the props are what a subscription can
// filter on without a device_node.
public class AnalyticsEventTests
{
  private const string CameraId = "0e9d6f4a-3c1b-4a5f-9e2d-1b7c8a6f5e4d";

  // The fixtures these tests share.
  private const string DetectionKind = "person";
  private const string ReidObjectId = "obj-7";
  private const string ReidObjectIdProp = "reid_object_id";
  private const string ConfidenceProp = "confidence";
  private const string ConfidenceText = "0.87";
  private const string DetectionUidProp = "detection_uid";
  private static readonly Guid DetectionUid = Guid.Parse("2f1c8d2a-7e4b-4b3f-9a51-5d6a7c8e9f01");
  private static readonly Guid OtherDetectionUid = Guid.Parse("2f1c8d2a-7e4b-4b3f-9a51-5d6a7c8e9f02");

  private static AnalyticsEventMessage Message(Guid? detectionUid = null, string? objectId = ReidObjectId) =>
    new(detectionUid ?? DetectionUid, CameraId, DetectionKind, 0.87f, objectId,
      new DateTimeOffset(2026, 11, 6, 12, 0, 0, TimeSpan.Zero));

  private sealed class FakePubSub() : DaprPublishSubscribeClient(null!, new HttpClient())
  {
    public int Subscriptions { get; private set; }

    public override Task<IAsyncDisposable> SubscribeAsync(
      string pubSubName, string topicName, DaprSubscriptionOptions options,
      TopicMessageHandler messageHandler, CancellationToken cancellationToken = default)
    {
      Subscriptions++;
      throw new NotSupportedException("a disabled subscriber must not subscribe");
    }
  }

  [Fact]
  public async Task DisabledSiteProfileDoesNotSubscribeToAnalyticsEvents()
  {
    var pubSub = new FakePubSub();
    using var services = new ServiceCollection().BuildServiceProvider();
    var gate = new AnalyticsSubscriptionGate(
      new CfgService.CfgServiceClient(DaprInvocation.CreateInvoker("vmscfg")),
      new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build(),
      "statestore",
      NullLogger<AnalyticsSubscriptionGate>.Instance);
    var subscriber = new AnalyticsEventSubscriber(
      pubSub,
      services.GetRequiredService<IServiceScopeFactory>(),
      gate,
      NullLogger<AnalyticsEventSubscriber>.Instance,
      AnalyticsAvailability.UnavailableSite);

    await subscriber.StartAsync(default);

    Assert.False(subscriber.IsSubscribed);
    await subscriber.StopAsync(default);
    subscriber.Dispose();
  }

  [Fact]
  public void TheEventIdIsTheDetectionsUid()
  {
    Assert.Equal(EventIds.ForAnalytics(DetectionUid), EventIds.ForAnalytics(DetectionUid));
    Assert.NotEqual(EventIds.ForAnalytics(DetectionUid), EventIds.ForAnalytics(OtherDetectionUid));
    Assert.True(Guid.TryParse(EventIds.ForAnalytics(DetectionUid), out _));
  }

  [Fact]
  public void TheEventIsAddressedToTheCameraNode()
  {
    var evt = AnalyticsEventSubscriber.ToEvent(CameraObjectId.For(CameraId), Message());

    Assert.Equal(CameraObjectId.For(CameraId), evt.object_id);
    Assert.Equal("analytics", evt.event_name);
    Assert.Equal(DetectionKind, evt.param0);
    Assert.Equal(EventIds.ForAnalytics(DetectionUid), evt.id);
    Assert.Equal(new DateTime(2026, 11, 6, 12, 0, 0, DateTimeKind.Utc), evt.timestamp);
  }

  [Fact]
  public void ThePropsCarryWhatASelectorCanFilterOn()
  {
    var props = AnalyticsEventSubscriber.ToEvent(CameraObjectId.For(CameraId), Message())
      .extra_props!
      .ToDictionary(p => p.prop_name!, p => p.str_val);

    Assert.Equal(CameraId, props["camera_id"]);
    Assert.Equal(DetectionKind, props["kind"]);
    Assert.Equal(ConfidenceText, props[ConfidenceProp]);
    Assert.Equal(ReidObjectId, props[ReidObjectIdProp]);
    Assert.Equal(DetectionUid.ToString("D"), props[DetectionUidProp]);
  }

  [Fact]
  public void AnUnresolvedObjectCarriesNoReidProp()
  {
    var props = AnalyticsEventSubscriber.ToEvent(CameraObjectId.For(CameraId), Message(objectId: null))
      .extra_props!
      .Select(p => p.prop_name)
      .ToList();

    Assert.DoesNotContain(ReidObjectIdProp, props);
  }

  [Fact]
  public void ConfidenceIsNotWrittenInTheHostsCulture()
  {
    var original = System.Globalization.CultureInfo.CurrentCulture;
    try
    {
      System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");

      var props = AnalyticsEventSubscriber.ToEvent(CameraObjectId.For(CameraId), Message())
        .extra_props!
        .ToDictionary(p => p.prop_name!, p => p.str_val);

      // The router parses this with the invariant culture; a comma here would be an event no
      // threshold selector ever matches.
      Assert.Equal(ConfidenceText, props[ConfidenceProp]);
    }
    finally
    {
      System.Globalization.CultureInfo.CurrentCulture = original;
    }
  }
}
