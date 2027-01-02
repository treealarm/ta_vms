using System.Globalization;
using VmsJournal;

namespace VmsBacnet;

/// <summary>
/// The fire state codes the manifest declares and the mapping from a zone's BACnet
/// <c>Present_Value</c>. The bench profile is quiet=0, preAlarm=1, alarm=2, fault=3; any other
/// Life Safety value is reported as no state at all, which the map shows as UNKNOWN rather than
/// guessing a condition from a value it does not know.
/// </summary>
public static class FireStates
{
  public const string Norm = FirePanelStates.Norm;
  public const string FireAlarm = FirePanelStates.FireAlarm;
  public const string FirePrealarm = FirePanelStates.FirePrealarm;
  public const string FireFault = FirePanelStates.FireFault;

  public static string? Of(object? presentValue)
  {
    if (presentValue is null)
      return null;

    uint value;
    try
    {
      value = Convert.ToUInt32(presentValue, CultureInfo.InvariantCulture);
    }
    catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
    {
      return null;
    }

    return value switch
    {
      0 => Norm,
      1 => FirePrealarm,
      2 => FireAlarm,
      3 => FireFault,
      _ => null,
    };
  }

  public static bool IsKnown(string? state) => FirePanelStates.IsKnown(state);
}
