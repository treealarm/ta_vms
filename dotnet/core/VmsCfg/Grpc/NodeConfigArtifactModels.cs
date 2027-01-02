using System.Text.Json;
using System.Text.Json.Serialization;
using VmsJournal;

namespace VmsCfg;

/// <summary>
/// The declarative configuration of one Node, built in a single consistent read of ta_cfg and
/// serialized as canonical UTF-8 JSON. Runtime facts (schedule_active, alarm override deadlines,
/// heartbeats) and other nodes' secrets never enter this payload. MediaMTX destinations carry
/// only the publish credentials this node needs.
/// </summary>
public sealed record NodeConfigArtifactContent
{
  [JsonPropertyName("schema_version")] public int SchemaVersion { get; init; }
  [JsonPropertyName("authority_id")] public string AuthorityId { get; init; } = string.Empty;
  [JsonPropertyName("membership_id")] public string MembershipId { get; init; } = string.Empty;
  [JsonPropertyName("server_id")] public string ServerId { get; init; } = string.Empty;
  [JsonPropertyName("generation")] public long Generation { get; init; }
  [JsonPropertyName("node")] public NodeConfigNode Node { get; init; } = new();
  [JsonPropertyName("devices")] public IReadOnlyList<NodeConfigDevice> Devices { get; init; } = [];
  [JsonPropertyName("device_configs")] public IReadOnlyList<NodeConfigDeviceConfig> DeviceConfigs { get; init; } = [];
  [JsonPropertyName("cameras")] public IReadOnlyList<NodeConfigCamera> Cameras { get; init; } = [];
  [JsonPropertyName("parts")] public IReadOnlyList<NodeConfigPart> Parts { get; init; } = [];
  [JsonPropertyName("recording_profiles")] public IReadOnlyList<NodeConfigRecordingProfile> RecordingProfiles { get; init; } = [];
  [JsonPropertyName("recording_schedules")] public IReadOnlyList<NodeConfigRecordingSchedule> RecordingSchedules { get; init; } = [];
  [JsonPropertyName("storages")] public IReadOnlyList<NodeConfigStorage> Storages { get; init; } = [];
  [JsonPropertyName("media_mtx_servers")] public IReadOnlyList<NodeConfigMediaMtxServer> MediaMtxServers { get; init; } = [];
  [JsonPropertyName("integration_manifests")] public IReadOnlyList<NodeConfigIntegrationManifest> IntegrationManifests { get; init; } = [];
  [JsonPropertyName("integration_instances")] public IReadOnlyList<NodeConfigIntegrationInstance> IntegrationInstances { get; init; } = [];
  /// The immutable executable map slice reference and bytes, or null when no map source is
  /// configured (before plan 47e connects the real VmsMap assembly).
  [JsonPropertyName("map_slice")] public NodeConfigMapSlice? MapSlice { get; init; }
  /// Local reactions compiled from subscriptions this Node can evaluate on its own (plan 47e §3.2).
  [JsonPropertyName("local_reactions")] public IReadOnlyList<LocalReaction> LocalReactions { get; init; } = [];
  // Active move barriers: the old Node must stop these cameras at the named revision and keep
  // them hidden until the operation switches or is cancelled by a newer declaration.
  [JsonPropertyName("assignment_stops")] public IReadOnlyList<NodeConfigAssignmentStop> AssignmentStops { get; init; } = [];
  // Durable revision fences for cameras that have left this Node's ownership. The Node never
  // forgets the highest revision, so a reissued old snapshot cannot revive an old assignment.
  [JsonPropertyName("assignment_fences")] public IReadOnlyList<NodeConfigAssignmentFence> AssignmentFences { get; init; } = [];
  // Durable history purge barriers for devices whose deleting purge lists this Node as an owner
  // of their intervals or queues. The Node writes its tombstone before removing local rows and
  // reports executor confirmations back over the link.
  [JsonPropertyName("device_purges")] public IReadOnlyList<NodeConfigDevicePurge> DevicePurges { get; init; } = [];
  // Site-owned local backup schedule and target for this Node (plan 47d §3). The Node verifies
  // the target locally and keeps the verification/executor state on its own side.
  [JsonPropertyName("backup_settings")] public NodeConfigBackupSettings BackupSettings { get; init; } = new();
}

public sealed record NodeConfigBackupSettings
{
  [JsonPropertyName("enabled")] public bool Enabled { get; init; }
  [JsonPropertyName("period_days")] public int PeriodDays { get; init; } = 7;
  [JsonPropertyName("target_path")] public string TargetPath { get; init; } = string.Empty;
}

public sealed record NodeConfigDevicePurge
{
  [JsonPropertyName("device_id")] public string DeviceId { get; init; } = string.Empty;
  [JsonPropertyName("kind")] public string Kind { get; init; } = string.Empty;
  [JsonPropertyName("server_id")] public string ServerId { get; init; } = string.Empty;
  [JsonPropertyName("device_generation")] public string DeviceGeneration { get; init; } = string.Empty;
  [JsonPropertyName("assignment_revision")] public ulong AssignmentRevision { get; init; }
  [JsonPropertyName("required_executors")] public IReadOnlyList<string> RequiredExecutors { get; init; } = [];
}

public sealed record NodeConfigAssignmentStop
{
  [JsonPropertyName("move_id")] public string MoveId { get; init; } = string.Empty;
  [JsonPropertyName("camera_id")] public string CameraId { get; init; } = string.Empty;
  [JsonPropertyName("assignment_revision")] public ulong AssignmentRevision { get; init; }
  [JsonPropertyName("required_executors")] public IReadOnlyList<string> RequiredExecutors { get; init; } = [];
}

public sealed record NodeConfigAssignmentFence
{
  [JsonPropertyName("camera_id")] public string CameraId { get; init; } = string.Empty;
  [JsonPropertyName("assignment_revision")] public ulong AssignmentRevision { get; init; }
}

public sealed record NodeConfigMapSlice
{
  [JsonPropertyName("revision")] public long Revision { get; init; }
  [JsonPropertyName("input_versions")] public IReadOnlyList<NodeConfigMapInputVersion> InputVersions { get; init; } = [];
  [JsonPropertyName("length")] public long Length { get; init; }
  [JsonPropertyName("sha256")] public string Sha256 { get; init; } = string.Empty;
  [JsonPropertyName("payload_base64")] public string PayloadBase64 { get; init; } = string.Empty;
}

public sealed record NodeConfigMapInputVersion
{
  [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
  [JsonPropertyName("version")] public string Version { get; init; } = string.Empty;
}

public sealed record NodeConfigNode
{
  [JsonPropertyName("server_id")] public string ServerId { get; init; } = string.Empty;
  [JsonPropertyName("fs_id")] public string FsId { get; init; } = string.Empty;
  [JsonPropertyName("onvif_id")] public string OnvifId { get; init; } = string.Empty;
  [JsonPropertyName("logger_id")] public string LoggerId { get; init; } = string.Empty;
  [JsonPropertyName("roi_id")] public string RoiId { get; init; } = string.Empty;
  [JsonPropertyName("analytics_id")] public string AnalyticsId { get; init; } = string.Empty;
  [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
  [JsonPropertyName("address")] public string Address { get; init; } = string.Empty;
  [JsonPropertyName("media_mtx")] public bool MediaMtx { get; init; }
  [JsonPropertyName("media_mtx_server_id")] public string? MediaMtxServerId { get; init; }
}

public sealed record NodeConfigDevice
{
  [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
  [JsonPropertyName("kind")] public string Kind { get; init; } = string.Empty;
  [JsonPropertyName("integration")] public string Integration { get; init; } = string.Empty;
  [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
  [JsonPropertyName("enabled")] public bool Enabled { get; init; }
  [JsonPropertyName("generation")] public Guid Generation { get; init; }
  [JsonPropertyName("config_revision")] public long ConfigRevision { get; init; }
  [JsonPropertyName("instance_app_id")] public string? InstanceAppId { get; init; }
}

public sealed record NodeConfigDeviceConfig
{
  [JsonPropertyName("device_id")] public string DeviceId { get; init; } = string.Empty;
  [JsonPropertyName("schema_version")] public int SchemaVersion { get; init; }
  [JsonPropertyName("config")] public JsonElement Config { get; init; }
}

public sealed record NodeConfigCamera
{
  [JsonPropertyName("camera_id")] public string CameraId { get; init; } = string.Empty;
  [JsonPropertyName("server_id")] public string ServerId { get; init; } = string.Empty;
  [JsonPropertyName("assignment_revision")] public ulong AssignmentRevision { get; init; }
  [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
  [JsonPropertyName("cred_user")] public string? CredUser { get; init; }
  [JsonPropertyName("cred_pass")] public string? CredPass { get; init; }
  [JsonPropertyName("onvif_ip")] public string? OnvifIp { get; init; }
  [JsonPropertyName("onvif_port")] public int? OnvifPort { get; init; }
  [JsonPropertyName("onvif_xaddr")] public string? OnvifXaddr { get; init; }
  [JsonPropertyName("media_mtx_server_id")] public string? MediaMtxServerId { get; init; }
  [JsonPropertyName("effective_media_mtx_server_id")] public string? EffectiveMediaMtxServerId { get; init; }
  [JsonPropertyName("edge_backfill_stream")] public string EdgeBackfillStream { get; init; } = string.Empty;
  [JsonPropertyName("roi_transcode")] public bool RoiTranscode { get; init; }
  [JsonPropertyName("roi_delay_hours")] public double RoiDelayHours { get; init; }
  [JsonPropertyName("roi_min_coverage")] public double RoiMinCoverage { get; init; }
  [JsonPropertyName("roi_max_coverage")] public double RoiMaxCoverage { get; init; }
  [JsonPropertyName("onvif_metadata_disabled")] public bool OnvifMetadataDisabled { get; init; }
  [JsonPropertyName("has_telemetry")] public bool HasTelemetry { get; init; }
  [JsonPropertyName("geo_from_device")] public bool GeoFromDevice { get; init; }
  [JsonPropertyName("store_tracks")] public bool StoreTracks { get; init; }
  [JsonPropertyName("armed")] public bool Armed { get; init; }
  [JsonPropertyName("streams")] public IReadOnlyList<NodeConfigCameraStream> Streams { get; init; } = [];
  [JsonPropertyName("onvif_filters")] public IReadOnlyList<NodeConfigOnvifFilter> OnvifFilters { get; init; } = [];
  [JsonPropertyName("onvif_subscription")] public NodeConfigOnvifSubscription? OnvifSubscription { get; init; }
  [JsonPropertyName("schedule_ids")] public IReadOnlyList<string> ScheduleIds { get; init; } = [];
  [JsonPropertyName("storage_assignments")] public IReadOnlyList<NodeConfigCameraStorage> StorageAssignments { get; init; } = [];
  [JsonPropertyName("watch")] public NodeConfigAnalyticsWatch? Watch { get; init; }
  [JsonPropertyName("ptz_calibration")] public NodeConfigPtzCalibration? PtzCalibration { get; init; }
  [JsonPropertyName("ptz_tracking_policy")] public NodeConfigPtzTrackingPolicy? PtzTrackingPolicy { get; init; }
  [JsonPropertyName("ptz_slave_binding")] public NodeConfigPtzSlaveBinding? PtzSlaveBinding { get; init; }
}

public sealed record NodeConfigCameraStream
{
  [JsonPropertyName("stream_name")] public string StreamName { get; init; } = string.Empty;
  [JsonPropertyName("profile_token")] public string ProfileToken { get; init; } = string.Empty;
  [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
  [JsonPropertyName("web_rtc")] public bool WebRtc { get; init; }
  [JsonPropertyName("recording_profile_id")] public string? RecordingProfileId { get; init; }
  /// Manual override only; the alarm override deadline is local runtime state and is never
  /// serialized.
  [JsonPropertyName("override_profile_id")] public string? OverrideProfileId { get; init; }
  [JsonPropertyName("override_revision")] public ulong OverrideRevision { get; init; }
  [JsonPropertyName("disabled")] public bool? Disabled { get; init; }
  [JsonPropertyName("recordable")] public bool Recordable { get; init; }
  [JsonPropertyName("declared_width")] public int DeclaredWidth { get; init; }
  [JsonPropertyName("declared_height")] public int DeclaredHeight { get; init; }
}

public sealed record NodeConfigOnvifFilter
{
  [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
  [JsonPropertyName("filter_text")] public string FilterText { get; init; } = string.Empty;
  [JsonPropertyName("timeout_seconds")] public int TimeoutSeconds { get; init; }
  [JsonPropertyName("text_filter")] public string TextFilter { get; init; } = string.Empty;
}

public sealed record NodeConfigOnvifSubscription
{
  [JsonPropertyName("subscribed")] public bool Subscribed { get; init; }
  [JsonPropertyName("poll_timeout_seconds")] public int PollTimeoutSeconds { get; init; }
  [JsonPropertyName("message_limit")] public int MessageLimit { get; init; }
}

public sealed record NodeConfigCameraStorage
{
  [JsonPropertyName("storage_id")] public string StorageId { get; init; } = string.Empty;
  [JsonPropertyName("priority")] public int Priority { get; init; }
}

public sealed record NodeConfigAnalyticsWatch
{
  [JsonPropertyName("camera_id")] public string CameraId { get; init; } = string.Empty;
  [JsonPropertyName("stream_name")] public string StreamName { get; init; } = string.Empty;
  [JsonPropertyName("enabled")] public bool Enabled { get; init; }
  [JsonPropertyName("classes")] public string Classes { get; init; } = string.Empty;
  [JsonPropertyName("min_confidence")] public float MinConfidence { get; init; }
  [JsonPropertyName("sample_fps")] public int SampleFps { get; init; }
  [JsonPropertyName("attach_debug_crops")] public bool AttachDebugCrops { get; init; }
  [JsonPropertyName("timeout_seconds")] public int TimeoutSeconds { get; init; }
  [JsonPropertyName("store_embeddings")] public bool StoreEmbeddings { get; init; }
}

public sealed record NodeConfigPtzCalibration
{
  [JsonPropertyName("camera_id")] public string CameraId { get; init; } = string.Empty;
  [JsonPropertyName("pan_dx")] public float PanDx { get; init; }
  [JsonPropertyName("pan_dy")] public float PanDy { get; init; }
  [JsonPropertyName("tilt_dx")] public float TiltDx { get; init; }
  [JsonPropertyName("tilt_dy")] public float TiltDy { get; init; }
  [JsonPropertyName("confidence")] public float Confidence { get; init; }
  [JsonPropertyName("calibrated_at")] public DateTime CalibratedAt { get; init; }
  [JsonPropertyName("method")] public string Method { get; init; } = string.Empty;
}

public sealed record NodeConfigPtzTrackingPolicy
{
  [JsonPropertyName("camera_id")] public string CameraId { get; init; } = string.Empty;
  [JsonPropertyName("enabled")] public bool Enabled { get; init; }
  [JsonPropertyName("kinds")] public string Kinds { get; init; } = string.Empty;
  [JsonPropertyName("sources")] public string Sources { get; init; } = string.Empty;
  [JsonPropertyName("master_camera_id")] public string? MasterCameraId { get; init; }
}

public sealed record NodeConfigPtzSlaveBinding
{
  [JsonPropertyName("slave_camera_id")] public string SlaveCameraId { get; init; } = string.Empty;
  [JsonPropertyName("master_camera_id")] public string MasterCameraId { get; init; } = string.Empty;
  [JsonPropertyName("method")] public string Method { get; init; } = string.Empty;
  [JsonPropertyName("calibrated_at")] public DateTime CalibratedAt { get; init; }
  [JsonPropertyName("points")] public IReadOnlyList<NodeConfigPtzSlaveBindingPoint> Points { get; init; } = [];
}

public sealed record NodeConfigPtzSlaveBindingPoint
{
  [JsonPropertyName("ordinal")] public int Ordinal { get; init; }
  [JsonPropertyName("master_x")] public float MasterX { get; init; }
  [JsonPropertyName("master_y")] public float MasterY { get; init; }
  [JsonPropertyName("pan")] public float? Pan { get; init; }
  [JsonPropertyName("tilt")] public float? Tilt { get; init; }
  [JsonPropertyName("preset_token")] public string? PresetToken { get; init; }
  [JsonPropertyName("preset_name")] public string? PresetName { get; init; }
}

public sealed record NodeConfigPart
{
  [JsonPropertyName("camera_id")] public string CameraId { get; init; } = string.Empty;
  [JsonPropertyName("kind")] public string Kind { get; init; } = string.Empty;
  [JsonPropertyName("token")] public string Token { get; init; } = string.Empty;
  [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
}

public sealed record NodeConfigRecordingProfile
{
  [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
  [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
  [JsonPropertyName("mode")] public string Mode { get; init; } = string.Empty;
  [JsonPropertyName("pre_record_seconds")] public int PreRecordSeconds { get; init; }
  [JsonPropertyName("post_record_seconds")] public int PostRecordSeconds { get; init; }
  [JsonPropertyName("segment_seconds")] public int SegmentSeconds { get; init; }
  [JsonPropertyName("is_override_preset")] public bool IsOverridePreset { get; init; }
  [JsonPropertyName("is_builtin")] public bool IsBuiltin { get; init; }
}

public sealed record NodeConfigRecordingSchedule
{
  [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
  [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
  [JsonPropertyName("timezone")] public string Timezone { get; init; } = string.Empty;
  [JsonPropertyName("lead_in_seconds")] public int LeadInSeconds { get; init; }
  [JsonPropertyName("windows")] public IReadOnlyList<NodeConfigRecordingScheduleWindow> Windows { get; init; } = [];
}

public sealed record NodeConfigRecordingScheduleWindow
{
  [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
  [JsonPropertyName("kind")] public string Kind { get; init; } = string.Empty;
  [JsonPropertyName("day_of_week")] public short? DayOfWeek { get; init; }
  [JsonPropertyName("date")] public string? Date { get; init; }
  [JsonPropertyName("start_second")] public int StartSecond { get; init; }
  [JsonPropertyName("end_second")] public int EndSecond { get; init; }
}

public sealed record NodeConfigStorage
{
  [JsonPropertyName("storage_id")] public string StorageId { get; init; } = string.Empty;
  [JsonPropertyName("local_storage_id")] public string LocalStorageId { get; init; } = string.Empty;
  [JsonPropertyName("owner_server_id")] public string OwnerServerId { get; init; } = string.Empty;
  [JsonPropertyName("root_path")] public string RootPath { get; init; } = string.Empty;
  [JsonPropertyName("reserved_bytes")] public long ReservedBytes { get; init; }
  [JsonPropertyName("disabled")] public bool Disabled { get; init; }
}

public sealed record NodeConfigMediaMtxServer
{
  [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
  [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
  [JsonPropertyName("host")] public string Host { get; init; } = string.Empty;
  [JsonPropertyName("webrtc_host")] public string WebrtcHost { get; init; } = string.Empty;
  [JsonPropertyName("rtsp_port")] public int RtspPort { get; init; }
  [JsonPropertyName("webrtc_port")] public int WebrtcPort { get; init; }
  [JsonPropertyName("api_port")] public int ApiPort { get; init; }
  [JsonPropertyName("stun_url")] public string StunUrl { get; init; } = string.Empty;
  [JsonPropertyName("server_id")] public string? ServerId { get; init; }
  [JsonPropertyName("publish_user")] public string PublishUser { get; init; } = string.Empty;
  [JsonPropertyName("publish_pass")] public string PublishPass { get; init; } = string.Empty;
  // Read credentials stay on the Node that executes WHEP: the Site web never reads them and the
  // artifact is addressee-encrypted for exactly this Node. They are needed to open and close the
  // owner-side session on the assigned MediaMTX (plan 47g §4).
  [JsonPropertyName("read_user")] public string ReadUser { get; init; } = string.Empty;
  [JsonPropertyName("read_pass")] public string ReadPass { get; init; } = string.Empty;
  [JsonPropertyName("transcode_hevc")] public bool TranscodeHevc { get; init; }
  [JsonPropertyName("external")] public bool External { get; init; }
  [JsonPropertyName("shared_across_sites")] public bool SharedAcrossSites { get; init; }
  [JsonPropertyName("site_prefix")] public string SitePrefix { get; init; } = string.Empty;
}

public sealed record NodeConfigIntegrationManifest
{
  [JsonPropertyName("integration_id")] public string IntegrationId { get; init; } = string.Empty;
  [JsonPropertyName("api_version")] public int ApiVersion { get; init; }
  [JsonPropertyName("manifest")] public JsonElement Manifest { get; init; }
}

public sealed record NodeConfigIntegrationInstance
{
  [JsonPropertyName("integration_id")] public string IntegrationId { get; init; } = string.Empty;
  [JsonPropertyName("app_id")] public string AppId { get; init; } = string.Empty;
  [JsonPropertyName("display_name")] public string DisplayName { get; init; } = string.Empty;
  [JsonPropertyName("config")] public JsonElement? Config { get; init; }
  [JsonPropertyName("desired_state")] public string DesiredState { get; init; } = string.Empty;
  [JsonPropertyName("managed_by")] public string ManagedBy { get; init; } = string.Empty;
}
