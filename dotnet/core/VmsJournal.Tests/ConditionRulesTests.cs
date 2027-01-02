using Xunit;

namespace VmsJournal.Tests;

public class ConditionRulesTests
{
  private const string Trigger = "closed";
  private const string Unknown = "UNKNOWN";

  [Fact]
  public void AnUnknownContactNeverClearsAnEnabledAlarm()
  {
    Assert.Equal(
      SensorAlarmMove.None,
      SensorConditionRule.Decide(
        contact: null, alarmEnabled: true, triggerOn: Trigger, armed: true, OpenSensorAlarm.Active));

    Assert.Equal(
      SensorAlarmMove.Clear,
      SensorConditionRule.Decide(
        contact: SensorContacts.Open, alarmEnabled: true, triggerOn: Trigger, armed: true,
        OpenSensorAlarm.Active));
  }

  [Fact]
  public void ATriggeredContactRaisesOnlyWhileArmedAndAnAlreadyActiveAlarmNeedsNothing()
  {
    Assert.Equal(
      SensorAlarmMove.None,
      SensorConditionRule.Decide(
        contact: Trigger, alarmEnabled: true, triggerOn: Trigger, armed: false,
        OpenSensorAlarm.None));

    Assert.Equal(
      SensorAlarmMove.Raise,
      SensorConditionRule.Decide(
        contact: Trigger, alarmEnabled: true, triggerOn: Trigger, armed: true,
        OpenSensorAlarm.None));

    Assert.Equal(
      SensorAlarmMove.Raise,
      SensorConditionRule.Decide(
        contact: Trigger, alarmEnabled: true, triggerOn: Trigger, armed: true,
        OpenSensorAlarm.Inactive));

    Assert.Equal(
      SensorAlarmMove.None,
      SensorConditionRule.Decide(
        contact: Trigger, alarmEnabled: true, triggerOn: Trigger, armed: true,
        OpenSensorAlarm.Active));
  }

  [Fact]
  public void DisarmingDoesNotClearAndDisabledAlarmDoesNotKeep()
  {
    Assert.Equal(
      SensorAlarmMove.None,
      SensorConditionRule.Decide(
        contact: Trigger, alarmEnabled: true, triggerOn: Trigger, armed: false,
        OpenSensorAlarm.Active));

    Assert.Equal(
      SensorAlarmMove.Clear,
      SensorConditionRule.Decide(
        contact: Trigger, alarmEnabled: false, triggerOn: Trigger, armed: true,
        OpenSensorAlarm.Active));
  }

  [Fact]
  public void FireStatesMapToTheirConditionsAndUnknownKeepsTheLatch()
  {
    Assert.True(FirePanelRule.Observes(FirePanelStates.Norm));
    Assert.False(FirePanelRule.Observes(Unknown));
    Assert.False(FirePanelRule.Observes(null));

    var alarm = FirePanelRule.ForState(FirePanelStates.FireAlarm);
    Assert.NotNull(alarm);
    Assert.Equal(FirePanelRule.AlarmKind, alarm!.Kind);
    Assert.Equal(FirePanelRule.AlarmTrigger, alarm.Trigger);
    Assert.True(alarm.Critical);

    var prealarm = FirePanelRule.ForState(FirePanelStates.FirePrealarm);
    Assert.Equal(FirePanelRule.PrealarmKind, prealarm!.Kind);
    Assert.False(prealarm.Critical);

    Assert.Null(FirePanelRule.ForState(FirePanelStates.Norm));
    Assert.Null(FirePanelRule.ForState(Unknown));
  }
}
