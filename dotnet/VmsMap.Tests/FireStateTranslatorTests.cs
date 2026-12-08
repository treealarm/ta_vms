using VmsMap.Adapter;
using Xunit;

namespace VmsMap.Tests;

// The bench profile's Present_Value to the map's fire dictionary. Unknown values must not guess:
// a state the translator does not know changes nothing.
public class FireStateTranslatorTests
{
  private const string Quiet = "quiet";
  private const string PreAlarm = "preAlarm";
  private const string PreAlarmWire = "pre-alarm";
  private const string Alarm = "alarm";
  private const string Fault = "fault";
  private const string Unknown = "supervisory";
  private const string StateProperty = "state";

  private readonly FireStateTranslator _translator = new();

  [Theory]
  [InlineData("0", FireStateTranslator.Norm)]
  [InlineData(Quiet, FireStateTranslator.Norm)]
  [InlineData("1", FireStateTranslator.FirePrealarm)]
  [InlineData(PreAlarm, FireStateTranslator.FirePrealarm)]
  [InlineData(PreAlarmWire, FireStateTranslator.FirePrealarm)]
  [InlineData("2", FireStateTranslator.FireAlarm)]
  [InlineData(Alarm, FireStateTranslator.FireAlarm)]
  [InlineData("3", FireStateTranslator.FireFault)]
  [InlineData(Fault, FireStateTranslator.FireFault)]
  public void MapsTheBenchProfile(string presentValue, string expected)
  {
    var change = _translator.Translate(presentValue);

    Assert.NotNull(change);
    Assert.Equal(expected, change!.State);
    Assert.Equal(FireStateTranslator.EventName, change.EventName);
    Assert.Equal(expected, change.Param0);
    Assert.Equal(expected, change.ExtraProps.Single(p => p.prop_name == StateProperty).str_val);
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData(Unknown)]
  [InlineData("4")]
  public void AnUnknownOrMissingValueChangesNothing(string? presentValue)
  {
    Assert.Null(_translator.Translate(presentValue));
  }
}
