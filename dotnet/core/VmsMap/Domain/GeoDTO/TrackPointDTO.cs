
using System;
using System.Collections.Generic;

namespace VmsMap.Domain
{
  public class TrackPointDTO
  {
    public string? id { get; set; }
    // Write-only: the VmsCfg camera id a producer knows. AddTracks resolves it to the camera's
    // node, which becomes the owner; a read never fills it.
    public string? camera_id { get; set; }
    public GeoObjectDTO? figure { get; set; }
    public DateTime? timestamp { get; set; }
    public List<ObjExtraPropertyDTO>? extra_props { get; set; }
  }
}
