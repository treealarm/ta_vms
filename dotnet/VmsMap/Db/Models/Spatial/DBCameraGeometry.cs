using System;

namespace VmsMap.Db
{
  // How a camera is drawn: its height and the view cone. A row of its own because the geometry is
  // the camera's, while `device_placement` is the device's: another kind has a place and no cone.
  // The position itself is the replica's point in `geo_objects`, not a column here.
  public record DBCameraGeometry
  {
    public Guid object_id { get; set; }
    public double height_m { get; set; }
    // Compass bearing: 0 = north, clockwise.
    public double heading_deg { get; set; }
    public double hfov_deg { get; set; }
    public double range_m { get; set; }
  }
}
