using System;

namespace VmsMap.Db
{
  // The registry from a real device or one of its parts to the tree node that stands for it. The
  // node id is a one-way MD5 of the key, so this is the only way back; `source_id` is the device's
  // id in the owning service (a camera id today).
  //
  // A device as a whole is the row with part_kind='device' and an empty token; its parts are rows
  // of their own, so a fire panel's zones and relays can join the same registry later.
  public record DBDeviceNode
  {
    public Guid object_id { get; set; }
    public string source_kind { get; set; } = null!;
    public string source_id { get; set; } = null!;
    public string part_kind { get; set; } = null!;
    public string part_token { get; set; } = "";

    // Whether the device still declares the part, and whether the device answered the last sweep.
    // A network timeout is not a part disappearing, and only a successful answer may set present
    // false.
    public bool present { get; set; } = true;
    public bool reachable { get; set; } = true;

    // The (epoch, seq) cursor that makes device events monotonic. Times are not comparable across
    // machines; the publishing process's identity and its own counter are.
    public Guid? last_epoch { get; set; }
    public long last_seq { get; set; }
    public DateTime? last_observed_at { get; set; }

    // When this row appeared. A node that has never been observed is anchored to this instead of
    // reading as lost on the sweep's first pass.
    public DateTime created_at { get; set; } = DateTime.UtcNow;

    // The incarnation of the device this node belongs to, as the catalog knows it. Null until the
    // first message that carries one stamps it; a message carrying a different one belongs to a
    // recreated device and must not continue this node's cursor or its states.
    public Guid? generation { get; set; }
  }
}
