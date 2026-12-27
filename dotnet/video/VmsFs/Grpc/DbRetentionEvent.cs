using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace VmsFs;

/// <summary>One retention episode row, read by the listing and group-completion queries.</summary>
[Table("retention_events")]
public sealed class DbRetentionEvent
{
  [Key]
  [Column("event_uuid")]
  public Guid EventUuid { get; set; }

  [Column("event_id")]
  public string EventId { get; set; } = "";

  [Column("camera_id")]
  public Guid CameraId { get; set; }

  [Column("stream_name")]
  public string? StreamName { get; set; }

  [Column("alarm_start_ts")]
  public DateTime AlarmStartTs { get; set; }

  [Column("alarm_end_ts")]
  public DateTime AlarmEndTs { get; set; }

  [Column("object_id")]
  public string? ObjectId { get; set; }

  [Column("trigger")]
  public string? Trigger { get; set; }

  [Column("raise_alarm")]
  public bool RaiseAlarm { get; set; } = true;

  [Column("pre_record_seconds")]
  public int PreRecordSeconds { get; set; }

  [Column("post_record_seconds")]
  public int PostRecordSeconds { get; set; }
}
