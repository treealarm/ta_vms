using System.Collections.Generic;

namespace VmsMap.Domain.Control
{
  /// <summary>
  /// What a control row can be asked to do, as opposed to whether it may be asked right now:
  /// <c>Configured</c> and <c>CanControl</c> are availability, this is the capability. One
  /// operator surface reads it and group control takes the intersection of it, so a new
  /// controllable kind joins both by declaring the capabilities it already has.
  /// </summary>
  public sealed record ControlCapabilities(
    /// <summary>The arming modes the object accepts; empty when it takes no part in arming.</summary>
    IReadOnlyList<string> ArmingModes,
    /// <summary>The row is a relay output, which is switched rather than guarded.</summary>
    bool RelayOutput)
  {
    /// <summary>The placeholder a row is built with before its settings are read.</summary>
    public static readonly ControlCapabilities None = new([], false);
  }
}
