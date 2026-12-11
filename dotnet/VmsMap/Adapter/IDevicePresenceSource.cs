namespace VmsMap.Adapter
{
  /// <summary>
  /// Presence is kind-specific: a camera is judged from its video and a reachability probe, a
  /// manifest-driven device from the age of its last snapshot. The source says which kinds it
  /// decides, so the generic sweep never second-guesses a kind that has a source of its own.
  /// </summary>
  internal interface IDevicePresenceSource
  {
    bool Handles(string kind);
  }
}
