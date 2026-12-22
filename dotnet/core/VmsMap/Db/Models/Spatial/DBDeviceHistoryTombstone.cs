using System;

namespace VmsMap.Db
{
  /// <summary>
  /// One map node of a device whose history has been purged. Keeps the history barrier closed
  /// after the purge-progress marker (device_history_subject) is gone: a late write for this
  /// object id must not recreate history for a device that no longer exists. A live device_node
  /// row still wins, so a restored or newly created device with the same id is writable again.
  /// </summary>
  public sealed class DBDeviceHistoryTombstone
  {
    public string source_kind { get; set; } = null!;
    public Guid source_id { get; set; }
    public Guid object_id { get; set; }
  }
}
