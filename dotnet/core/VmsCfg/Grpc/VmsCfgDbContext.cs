using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace VmsCfg;

public sealed class VmsCfgDbContext(DbContextOptions<VmsCfgDbContext> options) : DbContext(options)
{
  // Camera and storage ids are UUID columns; the gRPC contract and this service's own code carry
  // them as strings (a UUID formatted as text). The conversion lives here, at the one boundary
  // where the database type matters, so a malformed id fails on the way in rather than being
  // compared as text against a uuid column.
  private static readonly ValueConverter<string, Guid> UuidText =
    new(id => Guid.Parse(id), id => id.ToString());

  private static readonly ValueConverter<string?, Guid?> NullableUuidText =
    new(id => string.IsNullOrEmpty(id) ? null : Guid.Parse(id),
        id => id == null ? null : id.Value.ToString());

  public DbSet<DbCameraStream> CameraStreams { get; set; }
  public DbSet<DbRecordingProfile> RecordingProfiles { get; set; }
  public DbSet<DbOnvifAlarmFilter> OnvifAlarmFilters { get; set; }
  public DbSet<DbCameraState> CameraStates { get; set; }
  public DbSet<DbDeviceSettings> DeviceSettings { get; set; }
  public DbSet<DbAlarmDefinition> AlarmDefinitions { get; set; }
  public DbSet<DbStorage> Storages { get; set; }
  public DbSet<DbCameraStorage> CameraStorages { get; set; }
  public DbSet<DbAnalyticsWatch> AnalyticsWatches { get; set; }
  public DbSet<DbPtzCalibration> PtzCalibrations { get; set; }
  public DbSet<DbPtzTrackingPolicy> PtzTrackingPolicies { get; set; }
  public DbSet<DbPtzSlaveBinding> PtzSlaveBindings { get; set; }
  public DbSet<DbPtzSlaveBindingPoint> PtzSlaveBindingPoints { get; set; }
  public DbSet<DbRecordingSchedule> RecordingSchedules { get; set; }
  public DbSet<DbRecordingScheduleWindow> RecordingScheduleWindows { get; set; }
  public DbSet<DbCameraSchedule> CameraSchedules { get; set; }
  public DbSet<DbCameraSetup> CameraSetups { get; set; }
  public DbSet<DbOnvifEventSubscription> OnvifEventSubscriptions { get; set; }
  public DbSet<DbMediaServerNode> MediaServerNodes { get; set; }
  public DbSet<DbMediaMtxServer> MediaMtxServers { get; set; }
  public DbSet<DbLiveSession> LiveSessions { get; set; }
  public DbSet<DbDeployment> Deployments { get; set; }
  public DbSet<DbBackupSettings> BackupSettings { get; set; }
  public DbSet<DbBackupRun> BackupRuns { get; set; }
  public DbSet<DbMaintenanceState> MaintenanceStates { get; set; }
  public DbSet<DbEventSubscription> EventSubscriptions { get; set; }
  public DbSet<DbSubscriptionAction> SubscriptionActions { get; set; }
  public DbSet<DbIntegrationManifest> IntegrationManifests { get; set; }
  public DbSet<DbIntegrationInstance> IntegrationInstances { get; set; }
  public DbSet<DbIntegrationInstancePlacement> IntegrationInstancePlacements { get; set; }
  public DbSet<DbIntegrationObservation> IntegrationObservations { get; set; }
  public DbSet<DbDevice> Devices { get; set; }
  public DbSet<DbDeviceConfig> DeviceConfigs { get; set; }
  public DbSet<DbNodeConfigGeneration> NodeConfigGenerations { get; set; }
  public DbSet<DbLinkMembership> LinkMemberships { get; set; }
  public DbSet<DbNodeConfigArtifact> NodeConfigArtifacts { get; set; }
  public DbSet<DbNodeMapSliceReference> NodeMapSliceReferences { get; set; }
  public DbSet<DbNodeConfigCopy> NodeConfigCopies { get; set; }
  public DbSet<DbNodeConfigState> NodeConfigStates { get; set; }
  public DbSet<DbNodeConfigInvalidationJob> NodeConfigInvalidationJobs { get; set; }
  public DbSet<DbNodeConfigConsumer> NodeConfigConsumers { get; set; }
  public DbSet<DbNodeConfigReport> NodeConfigReports { get; set; }
  public DbSet<DbNodeConfigReportConsumer> NodeConfigReportConsumers { get; set; }
  public DbSet<DbCameraAssignmentInterval> CameraAssignmentIntervals { get; set; }
  public DbSet<DbCameraMoveOperation> CameraMoveOperations { get; set; }
  public DbSet<DbCameraMoveStopConfirmation> CameraMoveStopConfirmations { get; set; }
  public DbSet<DbNodeCameraAssignmentFence> NodeCameraAssignmentFences { get; set; }
  public DbSet<DbNodeCameraAssignmentStop> NodeCameraAssignmentStops { get; set; }
  public DbSet<DbNodeCameraAssignmentTail> NodeCameraAssignmentTails { get; set; }
  public DbSet<DbDevicePurgeBarrier> DevicePurgeBarriers { get; set; }
  public DbSet<DbDevicePurgeOwner> DevicePurgeOwners { get; set; }
  public DbSet<DbDevicePurgeCarrierDisposition> DevicePurgeCarrierDispositions { get; set; }
  public DbSet<DbNodeDevicePurgeTombstone> NodeDevicePurgeTombstones { get; set; }
  public DbSet<DbNodeDevicePurgeStop> NodeDevicePurgeStops { get; set; }
  public DbSet<DbNodeBackupSettings> NodeBackupSettings { get; set; }
  public DbSet<DbNodeBackupReport> NodeBackupReports { get; set; }
  public DbSet<DbNodeWriteAdmission> NodeWriteAdmissions { get; set; }
  public DbSet<DbNodeArmingPlanState> NodeArmingPlanStates { get; set; }
  public DbSet<DbNodeArmingSubject> NodeArmingSubjects { get; set; }
  public DbSet<DbNodeArmingTransition> NodeArmingTransitions { get; set; }
  public DbSet<DbNodeArmingExecution> NodeArmingExecutions { get; set; }
  public DbSet<DbNodeMapPart> NodeMapParts { get; set; }
  public DbSet<DbNodeLocalReactionState> NodeLocalReactionStates { get; set; }

  protected override void OnModelCreating(ModelBuilder modelBuilder)
  {
    modelBuilder.Entity<DbCameraStream>(e =>
    {
      e.ToTable("camera_stream");
      e.HasKey(x => new { x.CameraId, x.StreamName });
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.StreamName).HasColumnName("stream_name");
      e.Property(x => x.ProfileToken).HasColumnName("profile_token");
      e.Property(x => x.Path).HasColumnName("path");
      e.Property(x => x.WebRtc).HasColumnName("web_rtc");
      e.Property(x => x.RecordingProfileId).HasColumnName("recording_profile_id");
      e.Property(x => x.OverrideProfileId).HasColumnName("override_profile_id");
      e.Property(x => x.AlarmOverrideUntil).HasColumnName("alarm_override_until");
      e.Property(x => x.OverrideRevision).HasColumnName("override_revision");
      e.Property(x => x.Disabled).HasColumnName("disabled");
      e.Property(x => x.Recordable).HasColumnName("recordable");
      e.Property(x => x.DeclaredWidth).HasColumnName("declared_width");
      e.Property(x => x.DeclaredHeight).HasColumnName("declared_height");
      e.HasOne(x => x.RecordingProfile)
       .WithMany()
       .HasForeignKey(x => x.RecordingProfileId)
       .IsRequired(false);
    });

    modelBuilder.Entity<DbRecordingProfile>(e =>
    {
      e.ToTable("recording_profile");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id");
      e.Property(x => x.Name).HasColumnName("name");
      e.Property(x => x.Mode).HasColumnName("mode");
      e.Property(x => x.PreRecordSeconds).HasColumnName("pre_record_seconds");
      e.Property(x => x.PostRecordSeconds).HasColumnName("post_record_seconds");
      e.Property(x => x.SegmentSeconds).HasColumnName("segment_seconds");
      e.Property(x => x.IsOverridePreset).HasColumnName("is_override_preset");
      e.Property(x => x.IsBuiltin).HasColumnName("is_builtin");
    });

    modelBuilder.Entity<DbOnvifAlarmFilter>(e =>
    {
      e.ToTable("onvif_alarm_filter");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id");
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.FilterText).HasColumnName("filter_text");
      e.Property(x => x.TimeoutSeconds).HasColumnName("timeout_seconds");
      e.Property(x => x.TextFilter).HasColumnName("text_filter");
    });

    modelBuilder.Entity<DbCameraState>(e =>
    {
      e.ToTable("camera_states");
      e.HasKey(x => x.CameraId);
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.Armed).HasColumnName("armed");
    });

    modelBuilder.Entity<DbDeviceSettings>(e =>
    {
      e.ToTable("device_settings");
      e.HasKey(x => new { x.CameraId, x.Kind, x.Token });
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.Kind).HasColumnName("kind");
      e.Property(x => x.Token).HasColumnName("token");
      e.Property(x => x.Name).HasColumnName("name");
    });

    modelBuilder.Entity<DbAlarmDefinition>(e =>
    {
      e.ToTable("alarm_definitions");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id");
      e.Property(x => x.Name).HasColumnName("name");
      e.Property(x => x.Severity).HasColumnName("severity");
      e.Property(x => x.AckPolicy).HasColumnName("ack_policy");
    });

    modelBuilder.Entity<DbStorage>(e =>
    {
      e.ToTable("storage");
      e.HasKey(x => x.StorageId);
      e.Property(x => x.StorageId).HasColumnName("storage_id").HasConversion(UuidText);
      e.Property(x => x.RootPath).HasColumnName("root_path");
      e.Property(x => x.ReservedBytes).HasColumnName("reserved_bytes");
      e.Property(x => x.Disabled).HasColumnName("disabled");
      e.Property(x => x.OwnerServerId).HasColumnName("owner_server_id");
      e.Property(x => x.LocalStorageId).HasColumnName("local_storage_id").HasConversion(UuidText);
    });

    modelBuilder.Entity<DbCameraStorage>(e =>
    {
      e.ToTable("camera_storage");
      e.HasKey(x => new { x.CameraId, x.StorageId });
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.StorageId).HasColumnName("storage_id").HasConversion(UuidText);
      e.Property(x => x.Priority).HasColumnName("priority");
    });

    modelBuilder.Entity<DbAnalyticsWatch>(e =>
    {
      e.ToTable("analytics_watch");
      e.HasKey(x => x.CameraId);
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.StreamName).HasColumnName("stream_name");
      e.Property(x => x.Enabled).HasColumnName("enabled");
      e.Property(x => x.Classes).HasColumnName("classes");
      e.Property(x => x.MinConfidence).HasColumnName("min_confidence");
      e.Property(x => x.SampleFps).HasColumnName("sample_fps");
      e.Property(x => x.AttachDebugCrops).HasColumnName("attach_debug_crops");
      e.Property(x => x.TimeoutSeconds).HasColumnName("timeout_seconds");
      e.Property(x => x.StoreEmbeddings).HasColumnName("store_embeddings");
    });

    modelBuilder.Entity<DbPtzCalibration>(e =>
    {
      e.ToTable("ptz_calibration");
      e.HasKey(x => x.CameraId);
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.PanDx).HasColumnName("pan_dx");
      e.Property(x => x.PanDy).HasColumnName("pan_dy");
      e.Property(x => x.TiltDx).HasColumnName("tilt_dx");
      e.Property(x => x.TiltDy).HasColumnName("tilt_dy");
      e.Property(x => x.Confidence).HasColumnName("confidence");
      e.Property(x => x.CalibratedAt).HasColumnName("calibrated_at");
      e.Property(x => x.Method).HasColumnName("method");
    });

    modelBuilder.Entity<DbPtzTrackingPolicy>(e =>
    {
      e.ToTable("ptz_tracking_policy");
      e.HasKey(x => x.CameraId);
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.Enabled).HasColumnName("enabled");
      e.Property(x => x.Kinds).HasColumnName("kinds");
      e.Property(x => x.Sources).HasColumnName("sources");
      e.Property(x => x.MasterCameraId).HasColumnName("master_camera_id").HasConversion(NullableUuidText);
    });

    modelBuilder.Entity<DbPtzSlaveBinding>(e =>
    {
      e.ToTable("ptz_slave_binding");
      e.HasKey(x => x.SlaveCameraId);
      e.Property(x => x.SlaveCameraId).HasColumnName("slave_camera_id").HasConversion(UuidText);
      e.Property(x => x.MasterCameraId).HasColumnName("master_camera_id").HasConversion(UuidText);
      e.Property(x => x.Method).HasColumnName("method");
      e.Property(x => x.CalibratedAt).HasColumnName("calibrated_at");
      e.HasMany(x => x.Points)
       .WithOne()
       .HasForeignKey(x => x.SlaveCameraId);
    });

    modelBuilder.Entity<DbPtzSlaveBindingPoint>(e =>
    {
      e.ToTable("ptz_slave_binding_point");
      e.HasKey(x => new { x.SlaveCameraId, x.Ordinal });
      e.Property(x => x.SlaveCameraId).HasColumnName("slave_camera_id").HasConversion(UuidText);
      e.Property(x => x.Ordinal).HasColumnName("ordinal");
      e.Property(x => x.MasterX).HasColumnName("master_x");
      e.Property(x => x.MasterY).HasColumnName("master_y");
      e.Property(x => x.Pan).HasColumnName("pan");
      e.Property(x => x.Tilt).HasColumnName("tilt");
      e.Property(x => x.PresetToken).HasColumnName("preset_token");
      e.Property(x => x.PresetName).HasColumnName("preset_name");
    });

    modelBuilder.Entity<DbRecordingSchedule>(e =>
    {
      e.ToTable("recording_schedule");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id");
      e.Property(x => x.Name).HasColumnName("name");
      e.Property(x => x.Timezone).HasColumnName("timezone");
      e.Property(x => x.LeadInSeconds).HasColumnName("lead_in_seconds");
      e.HasMany(x => x.Windows)
       .WithOne()
       .HasForeignKey(x => x.ScheduleId);
    });

    modelBuilder.Entity<DbRecordingScheduleWindow>(e =>
    {
      e.ToTable("recording_schedule_window");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id");
      e.Property(x => x.ScheduleId).HasColumnName("schedule_id");
      e.Property(x => x.Kind).HasColumnName("kind");
      e.Property(x => x.DayOfWeek).HasColumnName("day_of_week");
      e.Property(x => x.DateValue).HasColumnName("date_value");
      e.Property(x => x.StartSecond).HasColumnName("start_second");
      e.Property(x => x.EndSecond).HasColumnName("end_second");
    });

    modelBuilder.Entity<DbCameraSchedule>(e =>
    {
      e.ToTable("camera_schedule");
      e.HasKey(x => new { x.CameraId, x.ScheduleId });
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.ScheduleId).HasColumnName("schedule_id");
    });

    modelBuilder.Entity<DbCameraSetup>(e =>
    {
      e.ToTable("camera_setup");
      e.HasKey(x => x.CameraId);
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.CredUser).HasColumnName("cred_user");
      e.Property(x => x.CredPass).HasColumnName("cred_pass");
      e.Property(x => x.OnvifIp).HasColumnName("onvif_ip");
      e.Property(x => x.OnvifPort).HasColumnName("onvif_port");
      e.Property(x => x.OnvifXaddr).HasColumnName("onvif_xaddr");
      e.Property(x => x.MediaMtxServerId).HasColumnName("media_mtx_server_id").HasConversion(NullableUuidText);
      e.Property(x => x.Name).HasColumnName("name");
      e.Property(x => x.EdgeBackfillStream).HasColumnName("edge_backfill_stream");
      e.Property(x => x.RoiTranscode).HasColumnName("roi_transcode");
      e.Property(x => x.RoiDelayHours).HasColumnName("roi_delay_hours");
      e.Property(x => x.RoiMinCoverage).HasColumnName("roi_min_coverage");
      e.Property(x => x.RoiMaxCoverage).HasColumnName("roi_max_coverage");
      e.Property(x => x.OnvifMetadataDisabled).HasColumnName("onvif_metadata_disabled");
      e.Property(x => x.HasTelemetry).HasColumnName("has_telemetry");
      e.Property(x => x.GeoFromDevice).HasColumnName("geo_from_device");
      e.Property(x => x.StoreTracks).HasColumnName("store_tracks");
      e.Property(x => x.AssignmentRevision).HasColumnName("assignment_revision");
    });

    modelBuilder.Entity<DbOnvifEventSubscription>(e =>
    {
      e.ToTable("onvif_event_subscription");
      e.HasKey(x => x.CameraId);
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.Subscribed).HasColumnName("subscribed");
      e.Property(x => x.PollTimeoutSeconds).HasColumnName("poll_timeout_seconds");
      e.Property(x => x.MessageLimit).HasColumnName("message_limit");
    });

    modelBuilder.Entity<DbMediaServerNode>(e =>
    {
      e.ToTable("media_server_node");
      e.HasKey(x => x.ServerId);
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.FsId).HasColumnName("fs_id");
      e.Property(x => x.OnvifId).HasColumnName("onvif_id");
      e.Property(x => x.LoggerId).HasColumnName("logger_id");
      e.Property(x => x.RoiId).HasColumnName("roi_id");
      e.Property(x => x.AnalyticsId).HasColumnName("analytics_id");
      e.Property(x => x.Name).HasColumnName("name");
      e.Property(x => x.Address).HasColumnName("address");
      e.Property(x => x.MediaMtx).HasColumnName("media_mtx");
      e.Property(x => x.Configured).HasColumnName("configured");
      e.Property(x => x.Active).HasColumnName("active");
      e.Property(x => x.EnrolledAt).HasColumnName("enrolled_at");
      e.Property(x => x.MediaMtxServerId).HasColumnName("media_mtx_server_id").HasConversion(NullableUuidText);
    });

    modelBuilder.Entity<DbMediaMtxServer>(e =>
    {
      e.ToTable("media_mtx_server");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id").HasConversion(UuidText);
      e.Property(x => x.Name).HasColumnName("name");
      e.Property(x => x.Host).HasColumnName("host");
      e.Property(x => x.WebrtcHost).HasColumnName("webrtc_host");
      e.Property(x => x.RtspPort).HasColumnName("rtsp_port");
      e.Property(x => x.WebrtcPort).HasColumnName("webrtc_port");
      e.Property(x => x.ApiPort).HasColumnName("api_port");
      e.Property(x => x.StunUrl).HasColumnName("stun_url");
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.PublishUser).HasColumnName("publish_user");
      e.Property(x => x.PublishPass).HasColumnName("publish_pass");
      e.Property(x => x.ReadUser).HasColumnName("read_user");
      e.Property(x => x.ReadPass).HasColumnName("read_pass");
      e.Property(x => x.TranscodeHevc).HasColumnName("transcode_hevc");
      e.Property(x => x.External).HasColumnName("external");
      e.Property(x => x.SharedAcrossSites).HasColumnName("shared_across_sites");
      e.Property(x => x.SitePrefix).HasColumnName("site_prefix");
    });

    modelBuilder.Entity<DbLiveSession>(e =>
    {
      e.ToTable("live_session");
      e.HasKey(x => x.SessionId);
      e.Property(x => x.SessionId).HasColumnName("session_id");
      e.Property(x => x.OwnerServerId).HasColumnName("owner_server_id");
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.StreamName).HasColumnName("stream_name");
      e.Property(x => x.Owner).HasColumnName("owner");
      e.Property(x => x.MediaMtxServerId).HasColumnName("media_mtx_server_id").HasConversion(UuidText);
      e.Property(x => x.PhysicalPath).HasColumnName("physical_path");
      e.Property(x => x.AssignmentRevision).HasColumnName("assignment_revision");
      e.Property(x => x.ServerOrigin).HasColumnName("server_origin");
      e.Property(x => x.LocationPath).HasColumnName("location_path");
      e.Property(x => x.State).HasColumnName("state");
      e.Property(x => x.CloseDetail).HasColumnName("close_detail");
      e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
      e.Property(x => x.CreatedAt).HasColumnName("created_at");
      e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
    });

    modelBuilder.Entity<DbDeployment>(e =>
    {
      e.ToTable("deployment");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id");
      e.Property(x => x.EnrollmentOpen).HasColumnName("enrollment_open");
      e.Property(x => x.SiteId).HasColumnName("site_id");
      e.Property(x => x.PairsImported).HasColumnName("pairs_imported");
    });

    modelBuilder.Entity<DbBackupSettings>(e =>
    {
      e.ToTable("backup_settings");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id");
      e.Property(x => x.Enabled).HasColumnName("enabled");
      e.Property(x => x.PeriodDays).HasColumnName("period_days");
      e.Property(x => x.TargetPath).HasColumnName("target_path");
      e.Property(x => x.TargetVerifiedAt).HasColumnName("target_verified_at");
      e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
      e.Property(x => x.ExecutorState).HasColumnName("executor_state");
      e.Property(x => x.ExecutorDetail).HasColumnName("executor_detail");
      e.Property(x => x.ExecutorCheckedAt).HasColumnName("executor_checked_at");
      e.Property(x => x.TargetState).HasColumnName("target_state");
      e.Property(x => x.TargetDetail).HasColumnName("target_detail");
      e.Property(x => x.TargetCheckedAt).HasColumnName("target_checked_at");
      e.Property(x => x.VerifiedPath).HasColumnName("verified_path");
    });

    modelBuilder.Entity<DbBackupRun>(e =>
    {
      e.ToTable("backup_runs");
      e.HasKey(x => x.PeriodKey);
      e.Property(x => x.PeriodKey).HasColumnName("period_key");
      e.Property(x => x.State).HasColumnName("state");
      e.Property(x => x.StartedAt).HasColumnName("started_at");
      e.Property(x => x.FinishedAt).HasColumnName("finished_at");
      e.Property(x => x.BundlePath).HasColumnName("bundle_path");
      e.Property(x => x.Error).HasColumnName("error");
      e.Property(x => x.AttemptId).HasColumnName("attempt_id");
      e.Property(x => x.BarrierConfirmed).HasColumnName("barrier_confirmed");
    });

    modelBuilder.Entity<DbMaintenanceState>(e =>
    {
      e.ToTable("maintenance_state");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id");
      e.Property(x => x.Active).HasColumnName("active");
      e.Property(x => x.Token).HasColumnName("token");
      e.Property(x => x.Reason).HasColumnName("reason");
      e.Property(x => x.StartedAt).HasColumnName("started_at");
      e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
      e.Property(x => x.Version).HasColumnName("version");
      e.Property(x => x.AttemptId).HasColumnName("attempt_id");
      e.Property(x => x.Phase).HasColumnName("phase");
      e.Property(x => x.ConfirmedAt).HasColumnName("confirmed_at");
      e.Property(x => x.ConfirmationLostAt).HasColumnName("confirmation_lost_at");
    });

    modelBuilder.Entity<DbEventSubscription>(e =>
    {
      e.ToTable("event_subscriptions");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id");
      e.Property(x => x.Name).HasColumnName("name");
      e.Property(x => x.Enabled).HasColumnName("enabled");
      e.Property(x => x.EventName).HasColumnName("event_name");
      e.Property(x => x.SourceFilter).HasColumnName("source_filter").HasColumnType("jsonb");
      e.Property(x => x.ArmedCondition).HasColumnName("armed_condition");
      e.Property(x => x.CooldownMs).HasColumnName("cooldown_ms");
      e.Property(x => x.Version).HasColumnName("version");
      e.HasMany(x => x.Actions)
       .WithOne()
       .HasForeignKey(x => x.SubscriptionId)
       .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<DbSubscriptionAction>(e =>
    {
      e.ToTable("subscription_actions");
      e.HasKey(x => new { x.SubscriptionId, x.Position });
      e.Property(x => x.SubscriptionId).HasColumnName("subscription_id");
      e.Property(x => x.Position).HasColumnName("position");
      e.Property(x => x.Kind).HasColumnName("kind");
      e.Property(x => x.Params).HasColumnName("params").HasColumnType("jsonb");
    });

    modelBuilder.Entity<DbIntegrationManifest>(e =>
    {
      e.ToTable("integration_manifest");
      e.HasKey(x => x.IntegrationId);
      e.Property(x => x.IntegrationId).HasColumnName("integration_id");
      e.Property(x => x.ApiVersion).HasColumnName("api_version");
      e.Property(x => x.Manifest).HasColumnName("manifest").HasColumnType("jsonb");
    });

    modelBuilder.Entity<DbIntegrationInstance>(e =>
    {
      e.ToTable("integration_instance");
      e.HasKey(x => new { x.IntegrationId, x.AppId });
      e.Property(x => x.IntegrationId).HasColumnName("integration_id");
      e.Property(x => x.AppId).HasColumnName("app_id");
      e.Property(x => x.DisplayName).HasColumnName("display_name");
      e.Property(x => x.Config).HasColumnName("config").HasColumnType("jsonb");
      e.Property(x => x.DesiredState).HasColumnName("desired_state");
      e.Property(x => x.ManagedBy).HasColumnName("managed_by");
      e.Property(x => x.Version).HasColumnName("version");
      e.Property(x => x.LastSeenAt).HasColumnName("last_seen_at");
    });

    modelBuilder.Entity<DbIntegrationInstancePlacement>(e =>
    {
      e.ToTable("integration_instance_placement");
      e.HasKey(x => x.AppId);
      e.Property(x => x.AppId).HasColumnName("app_id");
      e.Property(x => x.DeploymentNode).HasColumnName("deployment_node");
    });

    modelBuilder.Entity<DbIntegrationObservation>(e =>
    {
      e.ToTable("integration_observation");
      e.HasKey(x => new { x.ServerId, x.AppId });
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.IntegrationId).HasColumnName("integration_id");
      e.Property(x => x.AppId).HasColumnName("app_id");
      e.Property(x => x.ApiVersion).HasColumnName("api_version");
      e.Property(x => x.Version).HasColumnName("version");
      e.Property(x => x.Manifest).HasColumnName("manifest").HasColumnType("jsonb");
      e.Property(x => x.RegisteredAt).HasColumnName("registered_at");
      e.Property(x => x.LastSeenAt).HasColumnName("last_seen_at");
    });

    modelBuilder.Entity<DbNodeConfigGeneration>(e =>
    {
      e.ToTable("node_config_generation");
      e.HasKey(x => x.Sequence);
      e.Property(x => x.Sequence).HasColumnName("seq");
      e.Property(x => x.ServerId).HasColumnName("server_id");
    });

    modelBuilder.Entity<DbLinkMembership>(e =>
    {
      e.ToTable("link_membership");
      e.HasKey(x => new { x.AuthorityId, x.MemberId, x.MembershipId });
      e.Property(x => x.AuthorityId).HasColumnName("authority_id");
      e.Property(x => x.MemberId).HasColumnName("member_id");
      e.Property(x => x.MembershipId).HasColumnName("membership_id");
      e.Property(x => x.LinkId).HasColumnName("link_id");
      e.Property(x => x.Active).HasColumnName("active");
      e.Property(x => x.NextSessionNumber).HasColumnName("next_session_number");
      e.Property(x => x.AcceptedSessionNumber).HasColumnName("accepted_session_number");
      e.Property(x => x.LiveSessionNumber).HasColumnName("live_session_number");
      e.Property(x => x.RecipientPublicKey).HasColumnName("recipient_public_key");
    });

    modelBuilder.Entity<DbNodeConfigArtifact>(e =>
    {
      e.ToTable("node_config_artifact");
      e.HasKey(x => new { x.AuthorityId, x.MembershipId, x.ServerId, x.Generation });
      e.Property(x => x.AuthorityId).HasColumnName("authority_id");
      e.Property(x => x.MembershipId).HasColumnName("membership_id");
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.Generation).HasColumnName("generation");
      e.Property(x => x.SchemaVersion).HasColumnName("schema_version");
      e.Property(x => x.Length).HasColumnName("length");
      e.Property(x => x.Sha256).HasColumnName("sha256");
      e.Property(x => x.WrappedKey).HasColumnName("wrapped_key");
      e.Property(x => x.Nonce).HasColumnName("nonce");
      e.Property(x => x.Ciphertext).HasColumnName("ciphertext");
    });

    modelBuilder.Entity<DbNodeMapSliceReference>(e =>
    {
      e.ToTable("node_map_slice_reference");
      e.HasKey(x => x.ServerId);
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.Revision).HasColumnName("revision");
      e.Property(x => x.InputVersions).HasColumnName("input_versions").HasColumnType("jsonb");
    });

    modelBuilder.Entity<DbNodeConfigCopy>(e =>
    {
      e.ToTable("node_config_copy");
      e.HasKey(x => new { x.ServerId, x.Generation });
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.Generation).HasColumnName("generation");
      e.Property(x => x.AuthorityId).HasColumnName("authority_id");
      e.Property(x => x.MembershipId).HasColumnName("membership_id");
      e.Property(x => x.SchemaVersion).HasColumnName("schema_version");
      e.Property(x => x.Length).HasColumnName("length");
      e.Property(x => x.Sha256).HasColumnName("sha256");
      e.Property(x => x.WrappedKey).HasColumnName("wrapped_key");
      e.Property(x => x.Nonce).HasColumnName("nonce");
      e.Property(x => x.Ciphertext).HasColumnName("ciphertext");
    });

    modelBuilder.Entity<DbNodeConfigState>(e =>
    {
      e.ToTable("node_config_state");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id");
      e.Property(x => x.Status).HasColumnName("status");
      e.Property(x => x.Detail).HasColumnName("detail");
      e.Property(x => x.ActiveServerId).HasColumnName("active_server_id");
      e.Property(x => x.ActiveGeneration).HasColumnName("active_generation");
      e.Property(x => x.ActiveSha256).HasColumnName("active_sha256");
      e.Property(x => x.AppliedAt).HasColumnName("applied_at");
    });

    modelBuilder.Entity<DbNodeConfigInvalidationJob>(e =>
    {
      e.ToTable("node_config_invalidation_job");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id").UseIdentityByDefaultColumn();
      e.Property(x => x.Generation).HasColumnName("generation");
      e.Property(x => x.Kind).HasColumnName("kind");
      e.Property(x => x.Target).HasColumnName("target");
      e.Property(x => x.Payload).HasColumnName("payload").HasColumnType("jsonb");
      e.Property(x => x.Attempts).HasColumnName("attempts");
      e.Property(x => x.LastError).HasColumnName("last_error");
      e.Property(x => x.CreatedAt).HasColumnName("created_at");
      e.Property(x => x.CompletedAt).HasColumnName("completed_at");
    });

    modelBuilder.Entity<DbNodeConfigConsumer>(e =>
    {
      e.ToTable("node_config_consumer");
      e.HasKey(x => x.ConsumerId);
      e.Property(x => x.ConsumerId).HasColumnName("consumer_id");
      e.Property(x => x.Generation).HasColumnName("generation");
      e.Property(x => x.Error).HasColumnName("error");
      e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
    });

    modelBuilder.Entity<DbNodeConfigReport>(e =>
    {
      e.ToTable("node_config_report");
      e.HasKey(x => x.ServerId);
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.Status).HasColumnName("status");
      e.Property(x => x.Detail).HasColumnName("detail");
      e.Property(x => x.AppliedGeneration).HasColumnName("applied_generation");
      e.Property(x => x.ObservedAt).HasColumnName("observed_at");
      e.Property(x => x.AppliedAt).HasColumnName("applied_at");
    });

    modelBuilder.Entity<DbNodeConfigReportConsumer>(e =>
    {
      e.ToTable("node_config_report_consumer");
      e.HasKey(x => new { x.ServerId, x.ConsumerId });
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.ConsumerId).HasColumnName("consumer_id");
      e.Property(x => x.Generation).HasColumnName("generation");
      e.Property(x => x.Error).HasColumnName("error");
      e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
    });

    modelBuilder.Entity<DbNodeBackupSettings>(e =>
    {
      e.ToTable("node_backup_settings");
      e.HasKey(x => x.ServerId);
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.Enabled).HasColumnName("enabled");
      e.Property(x => x.PeriodDays).HasColumnName("period_days");
      e.Property(x => x.TargetPath).HasColumnName("target_path");
      e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
    });

    modelBuilder.Entity<DbNodeBackupReport>(e =>
    {
      e.ToTable("node_backup_report");
      e.HasKey(x => x.ServerId);
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.Enabled).HasColumnName("enabled");
      e.Property(x => x.PeriodDays).HasColumnName("period_days");
      e.Property(x => x.TargetPath).HasColumnName("target_path");
      e.Property(x => x.TargetVerifiedPath).HasColumnName("target_verified_path");
      e.Property(x => x.TargetVerifiedAt).HasColumnName("target_verified_at");
      e.Property(x => x.ExecutorState).HasColumnName("executor_state");
      e.Property(x => x.ExecutorDetail).HasColumnName("executor_detail");
      e.Property(x => x.TargetState).HasColumnName("target_state");
      e.Property(x => x.TargetDetail).HasColumnName("target_detail");
      e.Property(x => x.LastPeriodKey).HasColumnName("last_period_key");
      e.Property(x => x.LastRunState).HasColumnName("last_run_state");
      e.Property(x => x.LastRunAt).HasColumnName("last_run_at");
      e.Property(x => x.LastBundlePath).HasColumnName("last_bundle_path");
      e.Property(x => x.LastError).HasColumnName("last_error");
      e.Property(x => x.ObservedAt).HasColumnName("observed_at");
    });

    modelBuilder.Entity<DbNodeWriteAdmission>(e =>
    {
      e.ToTable("node_write_admission");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id");
      e.Property(x => x.State).HasColumnName("state");
      e.Property(x => x.Detail).HasColumnName("detail");
      e.Property(x => x.RestoreAttemptId).HasColumnName("restore_attempt_id");
      e.Property(x => x.BundleOwnerId).HasColumnName("bundle_owner_id");
      e.Property(x => x.BundlePeriodKey).HasColumnName("bundle_period_key");
      e.Property(x => x.ActiveGeneration).HasColumnName("active_generation");
      e.Property(x => x.ActiveSha256).HasColumnName("active_sha256");
      e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
    });

    modelBuilder.Entity<DbNodeArmingPlanState>(e =>
    {
      e.ToTable("node_arming_plan_state");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id");
      e.Property(x => x.Revision).HasColumnName("revision");
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.AppliedAt).HasColumnName("applied_at");
    });

    modelBuilder.Entity<DbNodeArmingSubject>(e =>
    {
      e.ToTable("node_arming_subject");
      e.HasKey(x => x.ObjectId);
      e.Property(x => x.ObjectId).HasColumnName("object_id");
      e.Property(x => x.SourceKind).HasColumnName("source_kind");
      e.Property(x => x.SourceId).HasColumnName("source_id");
      e.Property(x => x.PartKind).HasColumnName("part_kind");
      e.Property(x => x.PartToken).HasColumnName("part_token");
      e.Property(x => x.Armed).HasColumnName("armed");
      e.Property(x => x.Mode).HasColumnName("mode");
      e.Property(x => x.Source).HasColumnName("source");
      e.Property(x => x.SourceObjectId).HasColumnName("source_object_id");
      e.Property(x => x.Bypassed).HasColumnName("bypassed");
      e.Property(x => x.BypassUntil).HasColumnName("bypass_until");
      e.Property(x => x.PlanRevision).HasColumnName("plan_revision");
      e.Property(x => x.AlarmEnabled).HasColumnName("alarm_enabled");
      e.Property(x => x.TriggerOn).HasColumnName("trigger_on");
    });

    modelBuilder.Entity<DbNodeMapPart>(e =>
    {
      e.ToTable("node_map_part");
      e.HasKey(x => x.ObjectId);
      e.Property(x => x.ObjectId).HasColumnName("object_id");
      e.Property(x => x.SourceKind).HasColumnName("source_kind");
      e.Property(x => x.SourceId).HasColumnName("source_id");
      e.Property(x => x.PartKind).HasColumnName("part_kind");
      e.Property(x => x.PartToken).HasColumnName("part_token");
    });

    modelBuilder.Entity<DbNodeLocalReactionState>(e =>
    {
      e.ToTable("node_local_reaction_state");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id");
      e.Property(x => x.Reactions).HasColumnName("reactions").HasColumnType("jsonb");
      e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
    });

    modelBuilder.Entity<DbNodeArmingTransition>(e =>
    {
      e.ToTable("node_arming_transition");
      e.HasKey(x => new { x.ObjectId, x.At });
      e.Property(x => x.ObjectId).HasColumnName("object_id");
      e.Property(x => x.At).HasColumnName("at");
      e.Property(x => x.Armed).HasColumnName("armed");
      e.Property(x => x.Mode).HasColumnName("mode");
      e.Property(x => x.Source).HasColumnName("source");
      e.Property(x => x.SourceObjectId).HasColumnName("source_object_id");
      e.Property(x => x.Bypassed).HasColumnName("bypassed");
      e.Property(x => x.BypassUntil).HasColumnName("bypass_until");
      e.Property(x => x.ReasonObjectIds).HasColumnName("reason_object_ids").HasColumnType("text[]");
      e.Property(x => x.PlanRevision).HasColumnName("plan_revision");
      e.HasOne<DbNodeArmingSubject>()
       .WithMany()
       .HasForeignKey(x => x.ObjectId)
       .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<DbNodeArmingExecution>(e =>
    {
      e.ToTable("node_arming_execution");
      e.HasKey(x => x.ObjectId);
      e.Property(x => x.ObjectId).HasColumnName("object_id");
      e.Property(x => x.LastExecutedAt).HasColumnName("last_executed_at");
      e.Property(x => x.PlanRevision).HasColumnName("plan_revision");
      e.Property(x => x.ExecutedAt).HasColumnName("executed_at");
    });


    modelBuilder.Entity<DbCameraAssignmentInterval>(e =>
    {
      e.ToTable("camera_assignment_interval");
      e.HasKey(x => new { x.CameraId, x.FromRevision });
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.FsId).HasColumnName("fs_id");
      e.Property(x => x.FromRevision).HasColumnName("from_revision");
      e.Property(x => x.ToRevision).HasColumnName("to_revision");
      e.Property(x => x.StartedAt).HasColumnName("started_at");
      e.Property(x => x.EndedAt).HasColumnName("ended_at");
    });

    modelBuilder.Entity<DbCameraMoveOperation>(e =>
    {
      e.ToTable("camera_move_operation");
      e.HasKey(x => x.MoveId);
      e.Property(x => x.MoveId).HasColumnName("move_id");
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.FromServerId).HasColumnName("from_server_id");
      e.Property(x => x.ToServerId).HasColumnName("to_server_id");
      e.Property(x => x.AssignmentRevision).HasColumnName("assignment_revision");
      e.Property(x => x.TargetStorageIds).HasColumnName("target_storage_ids").HasColumnType("uuid[]");
      e.Property(x => x.RequiredExecutors).HasColumnName("required_executors").HasColumnType("text[]");
      e.Property(x => x.Phase).HasColumnName("phase");
      e.Property(x => x.Detail).HasColumnName("detail");
      e.Property(x => x.CreatedAt).HasColumnName("created_at");
      e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
      e.Property(x => x.CompletedAt).HasColumnName("completed_at");
      e.Property(x => x.CancelledAt).HasColumnName("cancelled_at");
    });

    modelBuilder.Entity<DbCameraMoveStopConfirmation>(e =>
    {
      e.ToTable("camera_move_stop_confirmation");
      e.HasKey(x => new { x.MoveId, x.ServerId, x.ExecutorId });
      e.Property(x => x.MoveId).HasColumnName("move_id");
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.ExecutorId).HasColumnName("executor_id");
      e.Property(x => x.AssignmentRevision).HasColumnName("assignment_revision");
      e.Property(x => x.Error).HasColumnName("error");
      e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
    });

    modelBuilder.Entity<DbNodeCameraAssignmentFence>(e =>
    {
      e.ToTable("node_camera_assignment_fence");
      e.HasKey(x => x.CameraId);
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.Revision).HasColumnName("revision");
      e.Property(x => x.StopMoveId).HasColumnName("stop_move_id");
      e.Property(x => x.StopRevision).HasColumnName("stop_revision");
      e.Property(x => x.RequiredExecutors).HasColumnName("required_executors").HasColumnType("text[]");
      e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
    });

    modelBuilder.Entity<DbNodeCameraAssignmentStop>(e =>
    {
      e.ToTable("node_camera_assignment_stop");
      e.HasKey(x => new { x.MoveId, x.ExecutorId });
      e.Property(x => x.MoveId).HasColumnName("move_id");
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.AssignmentRevision).HasColumnName("assignment_revision");
      e.Property(x => x.ExecutorId).HasColumnName("executor_id");
      e.Property(x => x.Error).HasColumnName("error");
      e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
    });

    modelBuilder.Entity<DbNodeCameraAssignmentTail>(e =>
    {
      e.ToTable("node_camera_assignment_tail");
      e.HasKey(x => new { x.CameraId, x.AssignmentRevision });
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.AssignmentRevision).HasColumnName("assignment_revision");
      e.Property(x => x.CreatedAt).HasColumnName("created_at");
    });

    modelBuilder.Entity<DbDevicePurgeBarrier>(e =>
    {
      e.ToTable("device_purge_barrier");
      e.HasKey(x => x.DeviceId);
      e.Property(x => x.DeviceId).HasColumnName("device_id");
      e.Property(x => x.Kind).HasColumnName("kind");
      e.Property(x => x.DeviceGeneration).HasColumnName("device_generation");
      e.Property(x => x.CreatedAt).HasColumnName("created_at");
    });

    modelBuilder.Entity<DbDevicePurgeOwner>(e =>
    {
      e.ToTable("device_purge_owner");
      e.HasKey(x => new { x.DeviceId, x.ServerId, x.ExecutorId });
      e.Property(x => x.DeviceId).HasColumnName("device_id");
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.ExecutorId).HasColumnName("executor_id");
      e.Property(x => x.AssignmentRevision).HasColumnName("assignment_revision");
      e.Property(x => x.ConfirmedAt).HasColumnName("confirmed_at");
      e.Property(x => x.Error).HasColumnName("error");
      e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
      e.HasOne<DbDevicePurgeBarrier>()
       .WithMany()
       .HasForeignKey(x => x.DeviceId)
       .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<DbDevicePurgeCarrierDisposition>(e =>
    {
      e.ToTable("device_purge_carrier_disposition");
      e.HasKey(x => new { x.DeviceId, x.ServerId });
      e.Property(x => x.DeviceId).HasColumnName("device_id");
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.Disposition).HasColumnName("disposition");
      e.Property(x => x.ConfirmedBy).HasColumnName("confirmed_by");
      e.Property(x => x.ConfirmedAt).HasColumnName("confirmed_at");
      e.HasOne<DbDevicePurgeBarrier>()
       .WithMany()
       .HasForeignKey(x => x.DeviceId)
       .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<DbNodeDevicePurgeTombstone>(e =>
    {
      e.ToTable("node_device_purge_tombstone");
      e.HasKey(x => x.DeviceId);
      e.Property(x => x.DeviceId).HasColumnName("device_id").HasConversion(UuidText);
      e.Property(x => x.Kind).HasColumnName("kind");
      e.Property(x => x.DeviceGeneration).HasColumnName("device_generation");
      e.Property(x => x.AssignmentRevision).HasColumnName("assignment_revision");
      e.Property(x => x.RequiredExecutors).HasColumnName("required_executors").HasColumnType("text[]");
      e.Property(x => x.CreatedAt).HasColumnName("created_at");
      e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
    });

    modelBuilder.Entity<DbNodeDevicePurgeStop>(e =>
    {
      e.ToTable("node_device_purge_stop");
      e.HasKey(x => new { x.DeviceId, x.ExecutorId });
      e.Property(x => x.DeviceId).HasColumnName("device_id").HasConversion(UuidText);
      e.Property(x => x.ExecutorId).HasColumnName("executor_id");
      e.Property(x => x.Error).HasColumnName("error");
      e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
      e.HasOne<DbNodeDevicePurgeTombstone>()
       .WithMany()
       .HasForeignKey(x => x.DeviceId)
       .OnDelete(DeleteBehavior.Cascade);
    });

    modelBuilder.Entity<DbDevice>(e =>
    {
      e.ToTable("device");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id").HasConversion(UuidText);
      e.Property(x => x.Kind).HasColumnName("kind");
      e.Property(x => x.Integration).HasColumnName("integration");
      e.Property(x => x.Name).HasColumnName("name");
      e.Property(x => x.Enabled).HasColumnName("enabled");
      e.Property(x => x.Generation).HasColumnName("generation");
      e.Property(x => x.ConfigRevision).HasColumnName("config_revision");
      e.Property(x => x.CreatedAt).HasColumnName("created_at");
      e.Property(x => x.InstanceAppId).HasColumnName("instance_app_id");
      e.Property(x => x.Status).HasColumnName("status");
      e.Property(x => x.TrashedAt).HasColumnName("trashed_at");
    });

    modelBuilder.Entity<DbDeviceConfig>(e =>
    {
      e.ToTable("device_config");
      e.HasKey(x => x.DeviceId);
      e.Property(x => x.DeviceId).HasColumnName("device_id").HasConversion(UuidText);
      e.Property(x => x.SchemaVersion).HasColumnName("schema_version");
      e.Property(x => x.Config).HasColumnName("config").HasColumnType("jsonb");
    });
  }
}

public sealed class DbCameraStream
{
  public string CameraId { get; set; } = string.Empty;
  public string StreamName { get; set; } = string.Empty;
  public string ProfileToken { get; set; } = string.Empty;
  public string Path { get; set; } = string.Empty;
  public bool WebRtc { get; set; }
  public Guid? RecordingProfileId { get; set; }
  public Guid? OverrideProfileId { get; set; }
  public DateTime? AlarmOverrideUntil { get; set; }
  public long OverrideRevision { get; set; }
  public bool? Disabled { get; set; }
  public bool Recordable { get; set; } = true;
  public int DeclaredWidth { get; set; }
  public int DeclaredHeight { get; set; }
  public DbRecordingProfile? RecordingProfile { get; set; }
}

public sealed class DbRecordingProfile
{
  public Guid Id { get; set; }
  public string Name { get; set; } = string.Empty;
  public string Mode { get; set; } = string.Empty;
  public int PreRecordSeconds { get; set; }
  public int PostRecordSeconds { get; set; }
  public int SegmentSeconds { get; set; } = 60;
  public bool IsOverridePreset { get; set; }
  public bool IsBuiltin { get; set; }
}

public sealed class DbOnvifAlarmFilter
{
  public Guid Id { get; set; }
  public string CameraId { get; set; } = string.Empty;
  public string FilterText { get; set; } = string.Empty;
  public int TimeoutSeconds { get; set; }
  public string TextFilter { get; set; } = string.Empty;
}

public sealed class DbCameraState
{
  public string CameraId { get; set; } = string.Empty;
  public bool Armed { get; set; }
}

public sealed class DbDeviceSettings
{
  public string CameraId { get; set; } = string.Empty;
  public string Kind { get; set; } = string.Empty;
  public string Token { get; set; } = string.Empty;
  public string Name { get; set; } = string.Empty;
}

public sealed class DbAlarmDefinition
{
  public Guid Id { get; set; }
  public string Name { get; set; } = string.Empty;
  public string Severity { get; set; } = "warning";
  public string AckPolicy { get; set; } = "required";
}

public sealed class DbStorage
{
  public string StorageId { get; set; } = string.Empty;
  public string RootPath { get; set; } = string.Empty;
  public long ReservedBytes { get; set; }
  public bool Disabled { get; set; }
  public string OwnerServerId { get; set; } = string.Empty;
  public string LocalStorageId { get; set; } = string.Empty;
}

public sealed class DbNodeConfigGeneration
{
  public long Sequence { get; set; }
  public string ServerId { get; set; } = string.Empty;
}

public sealed class DbLinkMembership
{
  public string AuthorityId { get; set; } = string.Empty;
  public string MemberId { get; set; } = string.Empty;
  public string MembershipId { get; set; } = string.Empty;
  public string LinkId { get; set; } = string.Empty;
  public bool Active { get; set; } = true;
  public long NextSessionNumber { get; set; } = 1;
  public long AcceptedSessionNumber { get; set; }
  public long LiveSessionNumber { get; set; }
  public string RecipientPublicKey { get; set; } = string.Empty;
}

public sealed class DbNodeConfigArtifact
{
  public string AuthorityId { get; set; } = string.Empty;
  public string MembershipId { get; set; } = string.Empty;
  public string ServerId { get; set; } = string.Empty;
  public long Generation { get; set; }
  public int SchemaVersion { get; set; }
  public long Length { get; set; }
  public string Sha256 { get; set; } = string.Empty;
  public byte[] WrappedKey { get; set; } = [];
  public byte[] Nonce { get; set; } = [];
  public byte[] Ciphertext { get; set; } = [];
}

public sealed class DbNodeMapSliceReference
{
  public string ServerId { get; set; } = string.Empty;
  public long Revision { get; set; }
  public string InputVersions { get; set; } = "[]";
}

public sealed class DbNodeConfigCopy
{
  public string ServerId { get; set; } = string.Empty;
  public long Generation { get; set; }
  public string AuthorityId { get; set; } = string.Empty;
  public string MembershipId { get; set; } = string.Empty;
  public int SchemaVersion { get; set; }
  public long Length { get; set; }
  public string Sha256 { get; set; } = string.Empty;
  public byte[] WrappedKey { get; set; } = [];
  public byte[] Nonce { get; set; } = [];
  public byte[] Ciphertext { get; set; } = [];
}

public static class NodeConfigApplyStatuses
{
  public const string Unprovisioned = "unprovisioned";
  public const string Applied = "applied";
  public const string Corrupt = "corrupt";
}

public sealed class DbNodeConfigState
{
  public int Id { get; set; } = 1;
  public string Status { get; set; } = NodeConfigApplyStatuses.Unprovisioned;
  public string Detail { get; set; } = string.Empty;
  public string? ActiveServerId { get; set; }
  public long? ActiveGeneration { get; set; }
  public string? ActiveSha256 { get; set; }
  public DateTime? AppliedAt { get; set; }
}

public sealed class DbNodeConfigInvalidationJob
{
  public long Id { get; set; }
  public long Generation { get; set; }
  public string Kind { get; set; } = NodeConfigInvalidationKinds.VersionKey;
  public string Target { get; set; } = string.Empty;
  public string Payload { get; set; } = "{}";
  public int Attempts { get; set; }
  public string LastError { get; set; } = string.Empty;
  public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
  public DateTime? CompletedAt { get; set; }
}

public sealed class DbNodeConfigConsumer
{
  public string ConsumerId { get; set; } = string.Empty;
  public long Generation { get; set; }
  public string Error { get; set; } = string.Empty;
  public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class DbNodeConfigReport
{
  public string ServerId { get; set; } = string.Empty;
  public string Status { get; set; } = NodeConfigApplyStatuses.Unprovisioned;
  public string Detail { get; set; } = string.Empty;
  public long AppliedGeneration { get; set; }
  public DateTime ObservedAt { get; set; } = DateTime.UtcNow;
  public DateTime? AppliedAt { get; set; }
}

public sealed class DbNodeBackupSettings
{
  public string ServerId { get; set; } = string.Empty;
  public bool Enabled { get; set; }
  public int PeriodDays { get; set; } = 7;
  public string TargetPath { get; set; } = string.Empty;
  public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class DbNodeBackupReport
{
  public string ServerId { get; set; } = string.Empty;
  public bool Enabled { get; set; }
  public int PeriodDays { get; set; } = 7;
  public string TargetPath { get; set; } = string.Empty;
  public string TargetVerifiedPath { get; set; } = string.Empty;
  public DateTime? TargetVerifiedAt { get; set; }
  public string ExecutorState { get; set; } = BackupStates.ExecutorUnknown;
  public string ExecutorDetail { get; set; } = string.Empty;
  public string TargetState { get; set; } = BackupStates.TargetNotConfigured;
  public string TargetDetail { get; set; } = string.Empty;
  public string LastPeriodKey { get; set; } = string.Empty;
  public string LastRunState { get; set; } = string.Empty;
  public DateTime? LastRunAt { get; set; }
  public string LastBundlePath { get; set; } = string.Empty;
  public string LastError { get; set; } = string.Empty;
  public DateTime ObservedAt { get; set; } = DateTime.UtcNow;
}

public sealed class DbNodeWriteAdmission
{
  public int Id { get; set; } = 1;
  public string State { get; set; } = "admitted";
  public string Detail { get; set; } = string.Empty;
  public string RestoreAttemptId { get; set; } = string.Empty;
  public string BundleOwnerId { get; set; } = string.Empty;
  public string BundlePeriodKey { get; set; } = string.Empty;
  public long? ActiveGeneration { get; set; }
  public string ActiveSha256 { get; set; } = string.Empty;
  public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class DbNodeArmingPlanState
{
  public int Id { get; set; } = 1;
  public long Revision { get; set; }
  public string ServerId { get; set; } = string.Empty;
  public DateTime AppliedAt { get; set; } = DateTime.UtcNow;
}

public sealed class DbNodeArmingSubject
{
  public string ObjectId { get; set; } = string.Empty;
  public string SourceKind { get; set; } = string.Empty;
  public string SourceId { get; set; } = string.Empty;
  public string PartKind { get; set; } = string.Empty;
  public string PartToken { get; set; } = string.Empty;
  public bool Armed { get; set; }
  public string Mode { get; set; } = "inherit";
  public string Source { get; set; } = "none";
  public string SourceObjectId { get; set; } = string.Empty;
  public bool Bypassed { get; set; }
  public DateTime? BypassUntil { get; set; }
  public long PlanRevision { get; set; }
  public bool AlarmEnabled { get; set; }
  public string? TriggerOn { get; set; }
}

public sealed class DbNodeMapPart
{
  public string ObjectId { get; set; } = string.Empty;
  public string SourceKind { get; set; } = string.Empty;
  public string SourceId { get; set; } = string.Empty;
  public string PartKind { get; set; } = string.Empty;
  public string PartToken { get; set; } = string.Empty;
}

public sealed class DbNodeLocalReactionState
{
  public int Id { get; set; } = 1;
  public string Reactions { get; set; } = "[]";
  public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class DbNodeArmingTransition
{
  public string ObjectId { get; set; } = string.Empty;
  public DateTime At { get; set; }
  public bool Armed { get; set; }
  public string Mode { get; set; } = "inherit";
  public string Source { get; set; } = "none";
  public string SourceObjectId { get; set; } = string.Empty;
  public bool Bypassed { get; set; }
  public DateTime? BypassUntil { get; set; }
  public string[] ReasonObjectIds { get; set; } = [];
  public long PlanRevision { get; set; }
}

public sealed class DbNodeArmingExecution
{
  public string ObjectId { get; set; } = string.Empty;
  public DateTime LastExecutedAt { get; set; }
  public long PlanRevision { get; set; }
  public DateTime ExecutedAt { get; set; } = DateTime.UtcNow;
}

public sealed class DbNodeConfigReportConsumer
{
  public string ServerId { get; set; } = string.Empty;
  public string ConsumerId { get; set; } = string.Empty;
  public long Generation { get; set; }
  public string Error { get; set; } = string.Empty;
  public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class DbCameraStorage
{
  public string CameraId { get; set; } = string.Empty;
  public string StorageId { get; set; } = string.Empty;
  public int Priority { get; set; }
}

public sealed class DbAnalyticsWatch
{
  public string CameraId { get; set; } = string.Empty;
  public string StreamName { get; set; } = string.Empty;
  public bool Enabled { get; set; }
  public string Classes { get; set; } = "person";
  public float MinConfidence { get; set; } = 0.5f;
  public int SampleFps { get; set; } = 1;
  public bool AttachDebugCrops { get; set; }
  /// Seconds of recording kept after the last detection before the event closes.
  public int TimeoutSeconds { get; set; } = 10;
  /// Persist this camera's detection embeddings for forensic search.
  public bool StoreEmbeddings { get; set; }
}

public sealed class DbPtzCalibration
{
  public string CameraId { get; set; } = string.Empty;
  public float PanDx { get; set; }
  public float PanDy { get; set; }
  public float TiltDx { get; set; }
  public float TiltDy { get; set; }
  public float Confidence { get; set; }
  public DateTime CalibratedAt { get; set; } = DateTime.UtcNow;
  public string Method { get; set; } = "auto";
}

/// <summary>Whether a camera follows objects on its own, and which ones.</summary>
/// <remarks>
/// Both lists are stored as comma-separated text rather than as Postgres arrays, following
/// <see cref="DbAnalyticsWatch.Classes"/>: they are short, they are read whole or not at all, and
/// nothing queries inside them.
/// </remarks>
public sealed class DbPtzTrackingPolicy
{
  public string CameraId { get; set; } = string.Empty;
  public bool Enabled { get; set; }
  /// Priority order; empty means any object will do.
  public string Kinds { get; set; } = string.Empty;
  public string Sources { get; set; } = "cv,onvif";
  /// Whose detections to follow. Null means this camera's own.
  public string? MasterCameraId { get; set; }
}

/// <summary>The hand-marked survey that lets a slave be aimed at a master's objects.</summary>
public sealed class DbPtzSlaveBinding
{
  public string SlaveCameraId { get; set; } = string.Empty;
  public string MasterCameraId { get; set; } = string.Empty;
  /// "absolute" | "presets" | "geo".
  public string Method { get; set; } = "absolute";
  public DateTime CalibratedAt { get; set; } = DateTime.UtcNow;
  public List<DbPtzSlaveBindingPoint> Points { get; set; } = [];
}

/// <summary>One marked correspondence between a spot in the master's frame and the slave's aim.</summary>
public sealed class DbPtzSlaveBindingPoint
{
  public string SlaveCameraId { get; set; } = string.Empty;
  /// Position in the survey. Carries no meaning beyond keeping the operator's list order stable.
  public int Ordinal { get; set; }
  public float MasterX { get; set; }
  public float MasterY { get; set; }
  /// Null when the camera would not tell us where it was pointing.
  public float? Pan { get; set; }
  public float? Tilt { get; set; }
  public string? PresetToken { get; set; }
  public string? PresetName { get; set; }
}

public sealed class DbRecordingSchedule
{
  public Guid Id { get; set; }
  public string Name { get; set; } = string.Empty;
  public string Timezone { get; set; } = "UTC";
  public int LeadInSeconds { get; set; } = 5;
  public List<DbRecordingScheduleWindow> Windows { get; set; } = [];
}

public sealed class DbRecordingScheduleWindow
{
  public Guid Id { get; set; }
  public Guid ScheduleId { get; set; }
  /// "weekly" | "date".
  public string Kind { get; set; } = "weekly";
  /// 0=Sunday..6=Saturday for "weekly", null for "date".
  public short? DayOfWeek { get; set; }
  /// Set for "date" windows only.
  public DateOnly? DateValue { get; set; }
  /// Seconds from local midnight (0..86400). EndSecond is exclusive; EndSecond <= StartSecond
  /// wraps past midnight.
  public int StartSecond { get; set; }
  public int EndSecond { get; set; }
}

public sealed class DbCameraSchedule
{
  public string CameraId { get; set; } = string.Empty;
  public Guid ScheduleId { get; set; }
}

public sealed class DbCameraSetup
{
  public string CameraId { get; set; } = string.Empty;
  public string ServerId { get; set; } = string.Empty;
  public string? CredUser { get; set; }
  public string? CredPass { get; set; }
  public string? OnvifIp { get; set; }
  public int? OnvifPort { get; set; }
  public string? OnvifXaddr { get; set; }
  public string? MediaMtxServerId { get; set; }
  public string Name { get; set; } = string.Empty;
  public string EdgeBackfillStream { get; set; } = string.Empty;
  public bool RoiTranscode { get; set; }
  public double RoiDelayHours { get; set; }
  public double RoiMinCoverage { get; set; }
  public double RoiMaxCoverage { get; set; } = 1;
  /// Drop the object boxes this camera puts in its own RTSP metadata track, before they are parsed.
  public bool OnvifMetadataDisabled { get; set; }
  public bool HasTelemetry { get; set; }
  public bool GeoFromDevice { get; set; }
  public bool StoreTracks { get; set; } = true;
  public long AssignmentRevision { get; set; } = 1;
}

/// Whether VmsOnvif keeps a pull-point subscription open for this camera, and how it polls.
/// A camera with no row here is not managed for ONVIF events at all.
public sealed class DbOnvifEventSubscription
{
  public string CameraId { get; set; } = string.Empty;
  public bool Subscribed { get; set; }
  public int PollTimeoutSeconds { get; set; }
  public int MessageLimit { get; set; }
}

// The device registry: identity, lifecycle and the explicit assignment to an integration instance.
// The camera's own detail stays in camera_setup; a manifest-driven kind keeps its values in
// device_config.
public sealed class DbDevice
{
  public string Id { get; set; } = string.Empty;
  public string Kind { get; set; } = string.Empty;
  public string Integration { get; set; } = string.Empty;
  public string Name { get; set; } = string.Empty;
  public bool Enabled { get; set; } = true;
  public Guid Generation { get; set; }
  public long ConfigRevision { get; set; } = 1;
  public DateTime CreatedAt { get; set; }
  public string? InstanceAppId { get; set; }
  public string Status { get; set; } = DeviceStatuses.Active;
  public DateTime? TrashedAt { get; set; }
}

public static class DeviceStatuses
{
  public const string Active = "active";
  public const string Trashed = "trashed";
  public const string Deleting = "deleting";
}

public sealed class DbDeviceConfig
{
  public string DeviceId { get; set; } = string.Empty;
  public int SchemaVersion { get; set; } = 1;
  public string Config { get; set; } = "{}";
}

public sealed class DbMediaServerNode
{
  public string ServerId { get; set; } = string.Empty;
  public string FsId { get; set; } = string.Empty;
  public string OnvifId { get; set; } = string.Empty;
  public string LoggerId { get; set; } = string.Empty;
  public string RoiId { get; set; } = string.Empty;
  public string AnalyticsId { get; set; } = string.Empty;
  public string Name { get; set; } = string.Empty;
  public string Address { get; set; } = string.Empty;
  public bool MediaMtx { get; set; }
  public bool Configured { get; set; }
  public bool Active { get; set; } = true;
  public DateTime EnrolledAt { get; set; }
  public string? MediaMtxServerId { get; set; }
}

public sealed class DbMediaMtxServer
{
  public string Id { get; set; } = string.Empty;
  public string Name { get; set; } = string.Empty;
  public string Host { get; set; } = string.Empty;
  public string WebrtcHost { get; set; } = string.Empty;
  public int RtspPort { get; set; } = 8554;
  public int WebrtcPort { get; set; } = 8889;
  public int ApiPort { get; set; } = 9997;
  public string StunUrl { get; set; } = string.Empty;
  public string? ServerId { get; set; }
  public string PublishUser { get; set; } = string.Empty;
  public string PublishPass { get; set; } = string.Empty;
  public string ReadUser { get; set; } = string.Empty;
  public string ReadPass { get; set; } = string.Empty;
  public bool TranscodeHevc { get; set; }
  public bool External { get; set; }
  public bool SharedAcrossSites { get; set; }
  public string SitePrefix { get; set; } = string.Empty;
}

public sealed class DbLiveSession
{
  public string SessionId { get; set; } = string.Empty;
  public string OwnerServerId { get; set; } = string.Empty;
  public string CameraId { get; set; } = string.Empty;
  public string StreamName { get; set; } = string.Empty;
  public string Owner { get; set; } = string.Empty;
  public string MediaMtxServerId { get; set; } = string.Empty;
  public string PhysicalPath { get; set; } = string.Empty;
  public long AssignmentRevision { get; set; }
  public string ServerOrigin { get; set; } = string.Empty;
  public string LocationPath { get; set; } = string.Empty;
  public string State { get; set; } = "pending";
  public string CloseDetail { get; set; } = string.Empty;
  public DateTime ExpiresAt { get; set; }
  public DateTime CreatedAt { get; set; }
  public DateTime UpdatedAt { get; set; }
}

public sealed class DbDeployment
{
  public int Id { get; set; }
  public bool EnrollmentOpen { get; set; }
  public Guid SiteId { get; set; }
  public bool PairsImported { get; set; }
}

public sealed class DbBackupSettings
{
  public int Id { get; set; }
  public bool Enabled { get; set; }
  public int PeriodDays { get; set; } = 7;
  public string TargetPath { get; set; } = string.Empty;
  public DateTime? TargetVerifiedAt { get; set; }
  public DateTime UpdatedAt { get; set; }
  public string ExecutorState { get; set; } = BackupStates.ExecutorUnknown;
  public string ExecutorDetail { get; set; } = string.Empty;
  public DateTime? ExecutorCheckedAt { get; set; }
  public string TargetState { get; set; } = BackupStates.TargetNotConfigured;
  public string TargetDetail { get; set; } = string.Empty;
  public DateTime? TargetCheckedAt { get; set; }
  public string VerifiedPath { get; set; } = string.Empty;
}

public sealed class DbBackupRun
{
  public const string Running = "running";
  public const string Succeeded = "succeeded";
  public const string Failed = "failed";

  public string PeriodKey { get; set; } = string.Empty;
  public string State { get; set; } = Running;
  public DateTime StartedAt { get; set; }
  public DateTime? FinishedAt { get; set; }
  public string BundlePath { get; set; } = string.Empty;
  public string Error { get; set; } = string.Empty;
  public Guid AttemptId { get; set; }
  public bool BarrierConfirmed { get; set; }
}

public sealed class DbMaintenanceState
{
  public int Id { get; set; }
  public bool Active { get; set; }
  public Guid? Token { get; set; }
  public string Reason { get; set; } = string.Empty;
  public DateTime? StartedAt { get; set; }
  public DateTime? ExpiresAt { get; set; }
  public long Version { get; set; }
  public Guid? AttemptId { get; set; }
  public string Phase { get; set; } = "released";
  public DateTime? ConfirmedAt { get; set; }
  public DateTime? ConfirmationLostAt { get; set; }
}

/// <summary>One configured reaction to the journal; its actions are rows of
/// <see cref="DbSubscriptionAction"/>.</summary>
public sealed class DbEventSubscription
{
  public Guid Id { get; set; }
  public string Name { get; set; } = string.Empty;
  public bool Enabled { get; set; } = true;
  public string EventName { get; set; } = string.Empty;
  /// JSON selector; see the table's comment in the baseline migration.
  public string SourceFilter { get; set; } = "{}";
  public string ArmedCondition { get; set; } = EventSubscriptionRules.Any;
  public int CooldownMs { get; set; }
  public int Version { get; set; } = 1;
  public List<DbSubscriptionAction> Actions { get; set; } = [];
}

/// <summary>One action, in run order. <see cref="Params"/> is per-kind JSON, validated on save.</summary>
public sealed class DbSubscriptionAction
{
  public Guid SubscriptionId { get; set; }
  public int Position { get; set; }
  public string Kind { get; set; } = string.Empty;
  public string Params { get; set; } = "{}";
}

/// <summary>One integration's canonical manifest; instances reference this row.</summary>
public sealed class DbIntegrationManifest
{
  public string IntegrationId { get; set; } = string.Empty;
  public int ApiVersion { get; set; }
  public string Manifest { get; set; } = "{}";
}

/// <summary>One instance, identified by its Dapr address; replicas share the row.</summary>
/// <remarks>
/// A row is either a definition (managed_by = defined, written by an administrator) or a fact
/// (registered, written by the adapter's registration; builtin, projected from a media server
/// node). Version and last_seen_at are facts only: a definition has neither until it runs.
/// </remarks>
public sealed class DbIntegrationInstance
{
  public const string ManagedRegistered = "registered";
  public const string ManagedDefined = "defined";
  public const string ManagedBuiltin = "builtin";

  public const string DesiredRunning = "running";
  public const string DesiredStopped = "stopped";

  public string IntegrationId { get; set; } = string.Empty;
  public string AppId { get; set; } = string.Empty;
  public string DisplayName { get; set; } = string.Empty;
  /// Normalised adapter configuration; NULL means the manifest's defaults.
  public string? Config { get; set; }
  public string DesiredState { get; set; } = DesiredRunning;
  public string ManagedBy { get; set; } = ManagedRegistered;
  public string? Version { get; set; }
  public DateTime? LastSeenAt { get; set; }
}

/// <summary>The machine that applies an instance; no row means no machine does.</summary>
public sealed class DbIntegrationInstancePlacement
{
  public string AppId { get; set; } = string.Empty;
  public string DeploymentNode { get; set; } = string.Empty;
}

/// <summary>One Node's observed adapter registration and heartbeat (not a declaration).</summary>
public sealed class DbIntegrationObservation
{
  public string ServerId { get; set; } = string.Empty;
  public string IntegrationId { get; set; } = string.Empty;
  public string AppId { get; set; } = string.Empty;
  public int ApiVersion { get; set; }
  public string Version { get; set; } = string.Empty;
  public string Manifest { get; set; } = "{}";
  public DateTime RegisteredAt { get; set; }
  public DateTime LastSeenAt { get; set; }
}

public sealed class DbCameraAssignmentInterval
{
  public string CameraId { get; set; } = string.Empty;
  public string ServerId { get; set; } = string.Empty;
  public string FsId { get; set; } = string.Empty;
  public long FromRevision { get; set; }
  public long? ToRevision { get; set; }
  public DateTime StartedAt { get; set; }
  public DateTime? EndedAt { get; set; }
}

public sealed class DbCameraMoveOperation
{
  public Guid MoveId { get; set; }
  public string CameraId { get; set; } = string.Empty;
  public string FromServerId { get; set; } = string.Empty;
  public string ToServerId { get; set; } = string.Empty;
  public long AssignmentRevision { get; set; }
  public Guid[] TargetStorageIds { get; set; } = [];
  public string[] RequiredExecutors { get; set; } = [];
  public string Phase { get; set; } = "preparing";
  public string Detail { get; set; } = string.Empty;
  public DateTime CreatedAt { get; set; }
  public DateTime UpdatedAt { get; set; }
  public DateTime? CompletedAt { get; set; }
  public DateTime? CancelledAt { get; set; }
}

public sealed class DbCameraMoveStopConfirmation
{
  public Guid MoveId { get; set; }
  public string ServerId { get; set; } = string.Empty;
  public string ExecutorId { get; set; } = string.Empty;
  public long AssignmentRevision { get; set; }
  public string Error { get; set; } = string.Empty;
  public DateTime UpdatedAt { get; set; }
}

public sealed class DbNodeCameraAssignmentFence
{
  public string CameraId { get; set; } = string.Empty;
  public long Revision { get; set; }
  public Guid? StopMoveId { get; set; }
  public long? StopRevision { get; set; }
  public string[] RequiredExecutors { get; set; } = [];
  public DateTime UpdatedAt { get; set; }
}

public sealed class DbNodeCameraAssignmentStop
{
  public Guid MoveId { get; set; }
  public string CameraId { get; set; } = string.Empty;
  public long AssignmentRevision { get; set; }
  public string ExecutorId { get; set; } = string.Empty;
  public string Error { get; set; } = string.Empty;
  public DateTime UpdatedAt { get; set; }
}

public sealed class DbNodeCameraAssignmentTail
{
  public string CameraId { get; set; } = string.Empty;
  public long AssignmentRevision { get; set; }
  public DateTime CreatedAt { get; set; }
}

public sealed class DbDevicePurgeBarrier
{
  public Guid DeviceId { get; set; }
  public string Kind { get; set; } = string.Empty;
  public Guid DeviceGeneration { get; set; }
  public DateTime CreatedAt { get; set; }
}

public sealed class DbDevicePurgeOwner
{
  public Guid DeviceId { get; set; }
  public string ServerId { get; set; } = string.Empty;
  public string ExecutorId { get; set; } = string.Empty;
  public long AssignmentRevision { get; set; }
  public DateTime? ConfirmedAt { get; set; }
  public string Error { get; set; } = string.Empty;
  public DateTime UpdatedAt { get; set; }
}

public sealed class DbDevicePurgeCarrierDisposition
{
  public Guid DeviceId { get; set; }
  public string ServerId { get; set; } = string.Empty;
  public string Disposition { get; set; } = string.Empty;
  public string ConfirmedBy { get; set; } = string.Empty;
  public DateTime ConfirmedAt { get; set; }
}

public sealed class DbNodeDevicePurgeTombstone
{
  public string DeviceId { get; set; } = string.Empty;
  public string Kind { get; set; } = string.Empty;
  public Guid DeviceGeneration { get; set; }
  public long AssignmentRevision { get; set; }
  public string[] RequiredExecutors { get; set; } = [];
  public DateTime CreatedAt { get; set; }
  public DateTime UpdatedAt { get; set; }
}

public sealed class DbNodeDevicePurgeStop
{
  public string DeviceId { get; set; } = string.Empty;
  public string ExecutorId { get; set; } = string.Empty;
  public string Error { get; set; } = string.Empty;
  public DateTime UpdatedAt { get; set; }
}
