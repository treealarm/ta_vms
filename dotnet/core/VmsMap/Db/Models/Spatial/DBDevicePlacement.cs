using System;

namespace VmsMap.Db
{
  // Where a device is drawn. The position is the node's point in `geo_objects`; a device may be
  // drawn in several spaces, and exactly one placement -- the reference -- says where it really
  // stands. For a camera the reference is what aiming, calibration and master/slave go by; another
  // kind has a reference row because the schema allows one per device, while its rights and alarm
  // mirrors read every geographic replica.
  public record DBDevicePlacement
  {
    public Guid object_id { get; set; }
    // The device id in VmsCfg; not a foreign key, since devices live in another database.
    public string device_id { get; set; } = null!;
    public bool is_reference { get; set; }
  }
}
