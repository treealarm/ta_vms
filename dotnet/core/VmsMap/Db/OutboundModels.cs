using System;

namespace VmsMap.Db
{
  /// <summary>One complete fact accepted from the outbound journal, awaiting or finished projection.</summary>
  public sealed class DBAcceptedFact
  {
    public string origin { get; set; } = "";
    public string fact_kind { get; set; } = "";
    public Guid fact_uuid { get; set; }
    public long fact_revision { get; set; }
    public byte[] payload { get; set; } = [];
    public string payload_sha256 { get; set; } = "";
    public long first_seq { get; set; }
    public long last_seq { get; set; }
    public string stream_membership_id { get; set; } = "";
    public string stream_producer { get; set; } = "";
    public string stream_receiver { get; set; } = "";
    public string stream_partition { get; set; } = "";
    public DateTime occurred_at { get; set; }
    public long source_session_number { get; set; }
    public long delivery_session_number { get; set; }
    public long assignment_revision { get; set; }
    public long config_generation { get; set; }
    public DateTime received_at { get; set; }
    public DateTime? processed_at { get; set; }
    public string processing_result { get; set; } = "";
    public string processing_error { get; set; } = "";
  }

  /// <summary>Accepted retention revision per episode (the map's journal copy).</summary>
  public sealed class DBRetentionEpisode
  {
    public Guid event_uuid { get; set; }
    public string event_id { get; set; } = "";
    public Guid camera_id { get; set; }
    public string? stream_name { get; set; }
    public DateTime alarm_start_ts { get; set; }
    public DateTime alarm_end_ts { get; set; }
    public DateTime expected_end_ts { get; set; }
    public string? object_id { get; set; }
    public string? trigger { get; set; }
    public bool raise_alarm { get; set; } = true;
    public long revision { get; set; }
    public string origin { get; set; } = "";
    public string payload_sha256 { get; set; } = "";
    public DateTime source_occurred_at { get; set; }
    public long source_session_number { get; set; }
    public long assignment_revision { get; set; }
    public DateTime updated_at { get; set; }
  }

  /// <summary>Accepted source outage revision per interval.</summary>
  public sealed class DBSourceOutage
  {
    public Guid outage_uid { get; set; }
    public Guid camera_id { get; set; }
    public string stream_name { get; set; } = "";
    public DateTime started_ts { get; set; }
    public DateTime? ended_ts { get; set; }
    public string cause { get; set; } = "";
    public string state { get; set; } = "";
    public long filled_ms { get; set; }
    public int attempts { get; set; }
    public string message { get; set; } = "";
    public long revision { get; set; }
    public string origin { get; set; } = "";
    public string payload_sha256 { get; set; } = "";
    public DateTime source_occurred_at { get; set; }
    public long source_session_number { get; set; }
    public long assignment_revision { get; set; }
    public DateTime updated_at { get; set; }
  }

  /// <summary>Final deletion marker cutting late facts off.</summary>
  public class DBJournalTombstone
  {
    public string target_kind { get; set; } = "";
    public Guid target_uuid { get; set; }
    public string result { get; set; } = "";
    public string origin { get; set; } = "";
    public long source_sequence { get; set; }
    public DateTime recorded_at { get; set; }
  }

  /// <summary>An alarm sweep that found no accepted revision for its episode.</summary>
  public sealed class DBRetentionSweepUnknown
  {
    public Guid event_uuid { get; set; }
    public Guid object_id { get; set; }
    public DateTime last_checked_at { get; set; }
  }
}
