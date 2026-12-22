using System;

namespace VmsMap.Db
{
  /// <summary>One map node that belongs to a device's history, kept after that node is removed.</summary>
  public sealed class DBDeviceHistorySubject
  {
    public string source_kind { get; set; } = null!;
    public Guid source_id { get; set; }
    public Guid object_id { get; set; }
  }
}
