using System;

namespace VmsMap.Db
{
  // One feature a device reports about itself. A feature is a capability ("telemetry", "ptz"), not
  // a state: the declared set belongs to the catalog, the current one to the latest snapshot.
  public record DBDeviceFeature
  {
    public Guid node_id { get; set; }
    public string feature { get; set; } = null!;
  }
}
