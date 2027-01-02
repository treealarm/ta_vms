using VmsOnvif.Onvif;

namespace VmsOnvif.Tests;

/// <summary>
/// Plan 47e acceptance §3: an ONVIF event impulse (a momentary event with no boolean in Data)
/// counts as active, while an explicit false is a clearing edge; malformed XML is still an
/// impulse rather than a lost event.
/// </summary>
public class OnvifEventPayloadTests
{
  private const string TtNamespace = "http://www.onvif.org/ver10/schema";
  private const string MotionBoolTrue =
    "<tt:Message xmlns:tt=\"http://www.onvif.org/ver10/schema\">"
    + "<tt:Source><tt:SimpleItem Name=\"VideoSourceConfigurationToken\" Value=\"video_main\" /></tt:Source>"
    + "<tt:Data><tt:SimpleItem Name=\"IsMotion\" Value=\"true\" /></tt:Data>"
    + "</tt:Message>";
  private const string MotionBoolFalse =
    "<tt:Message xmlns:tt=\"http://www.onvif.org/ver10/schema\">"
    + "<tt:Source><tt:SimpleItem Name=\"VideoSourceConfigurationToken\" Value=\"video_main\" /></tt:Source>"
    + "<tt:Data><tt:SimpleItem Name=\"IsMotion\" Value=\"false\" /></tt:Data>"
    + "</tt:Message>";
  private const string MomentaryImpulse =
    "<tt:Message xmlns:tt=\"http://www.onvif.org/ver10/schema\">"
    + "<tt:Source><tt:SimpleItem Name=\"VideoSourceConfigurationToken\" Value=\"video_main\" /></tt:Source>"
    + "<tt:Data />"
    + "</tt:Message>";

  [Fact]
  public void AMomentaryEventWithoutABooleanIsAnActiveImpulse()
  {
    var payload = OnvifEventPayload.Parse(MomentaryImpulse);

    Assert.True(payload.Active);
    Assert.Equal("VideoSourceConfigurationToken=video_main", payload.SourceKey);
  }

  [Fact]
  public void AnExplicitFalseIsAClearingEdge()
  {
    Assert.True(OnvifEventPayload.Parse(MotionBoolTrue).Active);
    Assert.False(OnvifEventPayload.Parse(MotionBoolFalse).Active);
  }

  [Fact]
  public void MalformedOrEmptyPayloadIsAnImpulse()
  {
    Assert.True(OnvifEventPayload.Parse(null).Active);
    Assert.True(OnvifEventPayload.Parse("<not-xml").Active);
    Assert.True(OnvifEventPayload.Parse($"<tt:Message xmlns:tt=\"{TtNamespace}\" />").Active);
  }
}
