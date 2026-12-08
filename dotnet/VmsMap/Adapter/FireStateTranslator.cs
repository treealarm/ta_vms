using VmsMap.Domain;

namespace VmsMap.Adapter
{
  /// <summary>
  /// Turns a zone's <c>Present_Value</c> into the map's fire dictionary. The profile is the one the
  /// bench simulator exposes: quiet=0, preAlarm=1, alarm=2, fault=3. Other BACnet Life Safety
  /// states are future work; an unknown value changes nothing rather than guessing.
  /// </summary>
  internal sealed class FireStateTranslator
  {
    public const string Norm = "NORM";
    public const string FireAlarm = "FIRE_ALARM";
    public const string FirePrealarm = "FIRE_PREALARM";
    public const string FireFault = "FIRE_FAULT";
    /// <summary>VMS lost the panel; not a panel-reported fault and not a fire alarm.</summary>
    public const string PanelOffline = "FIRE_PANEL_OFFLINE";
    public const string EventName = "fire";

    public DeviceStateChange? Translate(string? presentValue)
    {
      var state = presentValue?.Trim().ToLowerInvariant() switch
      {
        "0" or "quiet" => Norm,
        "1" or "prealarm" or "pre-alarm" => FirePrealarm,
        "2" or "alarm" => FireAlarm,
        "3" or "fault" => FireFault,
        _ => null,
      };

      if (state is null)
        return null;

      // The value is the profile's own; the journal event names the zone's state, and the object
      // the event stands on already says which zone it is.
      return new DeviceStateChange(
        state,
        EventName,
        state,
        [new ObjExtraPropertyDTO { prop_name = "state", str_val = state }]);
    }
  }
}
