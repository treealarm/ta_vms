namespace VmsJournal;

/// <summary>The contact words a digital input reports.</summary>
public static class SensorContacts
{
  public const string Open = "open";
  public const string Closed = "closed";
}

/// <summary>What a sensor rule says about one observation of a contact.</summary>
public enum SensorAlarmMove
{
  /// <summary>Nothing changes: no open alarm and nothing to clear, or the alarm already stands.</summary>
  None,

  /// <summary>Raise the alarm: the contact is in its trigger position on an armed input.</summary>
  Raise,

  /// <summary>Return the open alarm to normal: the condition has left.</summary>
  Clear,
}

/// <summary>What the open alarm row of one part looks like to the rule.</summary>
public enum OpenSensorAlarm
{
  None,
  Active,
  /// <summary>An open row whose condition had already returned or gone inactive.</summary>
  Inactive,
}

/// <summary>
/// The pure digital-input alarm rule shared by VmsMap's <c>SensorAlarmService</c> and the Node's
/// local rule handler: a contact equal to <c>trigger_on</c> on an input whose <c>alarm_enabled</c>
/// is set and whose effective arming is on raises; the condition leaving clears; an unknown
/// contact never clears an alarm, and disarming never raises or clears one.
/// </summary>
public static class SensorConditionRule
{
  /// <summary>What a raise triggered by arming an already-active contact records.</summary>
  public const string ArmedWithActiveCondition = "armed_with_active_condition";

  public static bool IsAlarmEnabled(bool alarmEnabled, string? triggerOn) =>
    alarmEnabled && !string.IsNullOrWhiteSpace(triggerOn);

  public static bool Triggers(string? contact, bool alarmEnabled, string? triggerOn) =>
    IsAlarmEnabled(alarmEnabled, triggerOn)
    && contact is not null
    && string.Equals(contact, triggerOn, StringComparison.Ordinal);

  public static SensorAlarmMove Decide(
    string? contact, bool alarmEnabled, string? triggerOn, bool armed, OpenSensorAlarm open)
  {
    var enabled = IsAlarmEnabled(alarmEnabled, triggerOn);
    if (!Triggers(contact, alarmEnabled, triggerOn))
    {
      if (open == OpenSensorAlarm.None)
        return SensorAlarmMove.None;
      // An unknown polarity must not clear an alarm: the device has not said which contact
      // means "touched", so the last known truth stands.
      if (contact is null && enabled)
        return SensorAlarmMove.None;
      return SensorAlarmMove.Clear;
    }

    if (open == OpenSensorAlarm.Active)
      return SensorAlarmMove.None;
    return armed ? SensorAlarmMove.Raise : SensorAlarmMove.None;
  }
}

/// <summary>The fire state codes a panel reports and the vocabulary the map shows.</summary>
public static class FirePanelStates
{
  public const string Norm = "NORM";
  public const string FireAlarm = "FIRE_ALARM";
  public const string FirePrealarm = "FIRE_PREALARM";
  public const string FireFault = "FIRE_FAULT";

  public static bool IsKnown(string? state) =>
    state is Norm or FireAlarm or FirePrealarm or FireFault;
}

/// <summary>The alarm row one fire state calls for.</summary>
public sealed record FireCondition(string Kind, string Trigger, bool Critical);

/// <summary>
/// The pure fire-panel rule shared by VmsMap's fire translator/alarm store, BACnet's transition
/// derivation and the Node's local handler: the panel's latch is what holds a fire condition, a
/// zone reported quiet returns it, an unknown state or a vanished zone changes nothing, and a fire
/// alarm is never closed automatically by the map.
/// </summary>
public static class FirePanelRule
{
  public const string AlarmKind = "alarm";
  public const string PrealarmKind = "prealarm";
  public const string FaultKind = "fault";

  public const string AlarmTrigger = "fire_alarm";
  public const string PrealarmTrigger = "fire_prealarm";
  public const string FaultTrigger = "fire_fault";

  /// <summary>The condition a known state calls for, or null for NORM and unknown values.</summary>
  public static FireCondition? ForState(string? state) => state switch
  {
    FirePanelStates.FireAlarm => new FireCondition(AlarmKind, AlarmTrigger, Critical: true),
    FirePanelStates.FirePrealarm => new FireCondition(PrealarmKind, PrealarmTrigger, Critical: false),
    FirePanelStates.FireFault => new FireCondition(FaultKind, FaultTrigger, Critical: false),
    _ => null,
  };

  /// <summary>
  /// Whether a reported state is an observation that may change an open fire condition. An
  /// unknown state and a zone missing from the manifest are not observations: the previous
  /// condition stands until the panel itself says NORM or another known state.
  /// </summary>
  public static bool Observes(string? state) => FirePanelStates.IsKnown(state);

  public static string DedupKey(string kind, Guid objectId) => $"fire:{kind}:{objectId}";

  public static string DedupKey(FireCondition condition, Guid objectId) =>
    DedupKey(condition.Kind, objectId);
}
