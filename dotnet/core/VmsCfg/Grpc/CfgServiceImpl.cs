using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Npgsql;
using Vms.Cfg;

namespace VmsCfg
{
  public partial class CfgServiceImpl(
    CameraStorage storage,
    NodeRegistry nodes,
    CameraDeviceSettingsStorage deviceStorage,
    AlarmDefinitionStorage alarmDefinitions,
    EventSubscriptionStorage eventSubscriptions,
    ScheduleDb scheduleDb,
    ScheduleCache scheduleCache,
    DaprClient daprClient,
    VmsCfgBusSettings busSettings,
    IDeviceConfigNotifier deviceConfigNotifier,
    IRuntimeConfigNotifier runtimeConfigNotifier,
    CameraConfigService cameraConfig,
    VmsCfg.Demo.DemoInstaller demoInstaller,
    DeviceSettingsNotifier deviceSettingsNotifier,
    IntegrationRegistry integrations,
    DeviceLifecycleService devices,
    ILogger<CfgServiceImpl> logger,
    SiteBackupService? backup = null,
    MediaServerStatusReader? statusReader = null,
    LinkMembershipStorage? linkMembership = null,
    NodeConfigGenerationStorage? nodeGenerations = null,
    NodeConfigArtifactService? artifacts = null,
    DeploymentProfile? profile = null,
    NodeConfigConsumerStorage? nodeConsumers = null,
    NodeConfigReportStorage? nodeReports = null,
    NodeConfigApplyService? nodeApply = null,
    NodeCameraAssignmentService? nodeAssignments = null,
    CameraMoveService? cameraMoves = null,
    DevicePurgeBarrierService? devicePurges = null,
    NodeDevicePurgeService? nodeDevicePurges = null,
    NodeBackupService? nodeBackup = null,
    NodeLocalApplyCaller? localApplyCaller = null,
    LiveSessionStorage? liveSessions = null,
    NodeStateStorage? nodeState = null,
    NodeArmingPlanService? armingPlan = null,
    NodeRuleContextService? ruleContext = null) : CfgService.CfgServiceBase
  {
    private readonly MediaServerStatusReader _statusReader =
      statusReader ?? new MediaServerStatusReader(daprClient, busSettings, logger);
    private readonly LinkMembershipStorage? _linkMembership = linkMembership;
    private readonly NodeConfigGenerationStorage? _nodeGenerations = nodeGenerations;
    private readonly NodeConfigArtifactService? _artifacts = artifacts;
    private readonly DeploymentProfile? _profile = profile;
    private readonly NodeConfigConsumerStorage? _nodeConsumers = nodeConsumers;
    private readonly NodeConfigReportStorage? _nodeReports = nodeReports;
    private readonly NodeConfigApplyService? _nodeApply = nodeApply;
    private readonly NodeCameraAssignmentService? _nodeAssignments = nodeAssignments;
    private readonly CameraMoveService? _cameraMoves = cameraMoves;
    private readonly DevicePurgeBarrierService? _devicePurges = devicePurges;
    private readonly NodeDevicePurgeService? _nodeDevicePurges = nodeDevicePurges;
    private readonly NodeBackupService? _nodeBackup = nodeBackup;
    private readonly NodeLocalApplyCaller? _localApplyCaller = localApplyCaller;
    private readonly LiveSessionStorage? _liveSessions = liveSessions;
    private readonly NodeStateStorage? _nodeState = nodeState;
    private readonly NodeArmingPlanService? _armingPlan = armingPlan;
    private readonly NodeRuleContextService? _ruleContext = ruleContext;
    private const string CameraStateChangedTopic       = "camera-state-changed";
    // The alarm definitions have travelled on this topic since M2.4c; M2.4d makes it mean the
    // subscriptions too. A replicable VmsMap reads the shared subscriptions-version key instead of
    // trusting this message, which reaches one replica; VmsSingleton is one instance and can.
    private const string EventSubscriptionsChangedTopic = "event-subscriptions-changed";
    private const string SubscriptionsVersionKey        = "subscriptions-version";
    private const string AnalyticsWatchChangedTopic    = "analytics-watch-changed";
    // Wakes the ticker in VmsSingleton after a schedule edit. It has its own app id, hence its own
    // subscription, so a topic reaches it — unlike VmsCfg's own replicas, which share one consumer
    // group and use version keys instead. Without it a new window opening in seconds would wait for
    // the ticker's next poll.
    private const string RecordingScheduleChangedTopic = "recording-schedule-changed";

    // The truth for a replicable VmsMap: the pub/sub event reaches one replica, the shared key is
    // read by all of them. The value is meaningless — only "different from last time" matters.

    // Investigation boards are operator-created and never expire on their own, so the number one
    // person can accumulate is capped. Walls are unaffected — they are admin-managed.
    private const int MaxInvestigationBoardsPerOwner = 8;



    /// <summary>
    /// Declarative camera configuration changed: announces it on device-config-changed. The
    /// storage write has already moved the affected cameras' config_revision in its own
    /// transaction, so a lost announcement is still recovered by the periodic resync.
    /// </summary>
    private async Task AnnounceCameraConfigAsync(
      IReadOnlyList<string> cameraIds,
      IReadOnlyDictionary<string, string>? oldServerIdsByCamera,
      CancellationToken ct)
    {
      try
      {
        await deviceConfigNotifier.NotifyCameraConfigAsync(cameraIds, oldServerIdsByCamera, ct);
      }
      catch (Exception ex)
      {
        // The write is committed; a failed announcement is recovered by the version key and the
        // subscribers' periodic resync.
        logger.LogWarning(
          ex, "Announcing camera configuration failed for [{CameraIds}]",
          string.Join(", ", cameraIds));
      }
    }

    private Task AnnounceCameraConfigAsync(string cameraId, CancellationToken ct) =>
      string.IsNullOrWhiteSpace(cameraId)
        ? Task.CompletedTask
        : AnnounceCameraConfigAsync([cameraId], null, ct);

    private void NotifyCameraStateChanged(string cameraId)
    {
      _ = Task.Run(async () =>
      {
        try
        {
          await daprClient.PublishEventAsync(busSettings.PubSubName, CameraStateChangedTopic, cameraId);
        }
        catch (Exception ex)
        {
          logger.LogWarning(ex, "Camera state invalidation publish failed for '{CameraId}'", cameraId);
        }
      });
    }

    private void NotifyAnalyticsWatchChanged(string watchId)
    {
      _ = Task.Run(async () =>
      {
        try
        {
          await daprClient.PublishEventAsync(busSettings.PubSubName, AnalyticsWatchChangedTopic, watchId);
        }
        catch (Exception ex)
        {
          logger.LogWarning(ex, "Analytics watch change notification failed for '{WatchId}'", watchId);
        }
      });
    }

    /// Tells the other VmsCfg replicas that their schedule snapshot is stale. Awaited, like the
    /// permission version: schedule edits are rare admin actions, and a lost bump leaves a replica
    /// answering with the old windows until its TTL runs out.
    private async Task BumpScheduleVersionAsync(CancellationToken ct)
    {
      try
      {
        await daprClient.SaveStateAsync(
          busSettings.StateStoreName, ScheduleCache.VersionKey, Guid.NewGuid().ToString("N"), cancellationToken: ct);
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Bumping the schedule version failed — other replicas will reload by TTL");
      }
    }

    private void NotifyRecordingScheduleChanged()
    {
      _ = Task.Run(async () =>
      {
        try
        {
          await daprClient.PublishEventAsync(busSettings.PubSubName, RecordingScheduleChangedTopic, string.Empty);
        }
        catch (Exception ex)
        {
          logger.LogWarning(ex, "Recording schedule change notification failed");
        }
      });
    }

    /// Tells everyone downstream that these cameras' effective runtime state may have changed:
    /// a schedule window boundary, or an alarm override starting or expiring. Awaits the
    /// camera-runtime-changed event and reports failure, so the schedule ticker can retry a
    /// boundary instead of losing it.
    internal async Task<bool> NotifyCameraRuntimeChangedAsync(
      IReadOnlyList<string> cameraIds, CancellationToken ct)
    {
      if (cameraIds.Count == 0)
        return true;

      try
      {
        // The decision version read after this event must be newer than the one applied before
        // it; schedule boundaries do not touch camera_stream rows, so bump the counter here.
        await storage.BumpRuntimeCountersAsync(cameraIds, ct);
        return await runtimeConfigNotifier.NotifyCamerasAsync(cameraIds, ct);
      }
      catch (Exception ex)
      {
        logger.LogWarning(
          ex, "Announcing a camera runtime change failed for [{CameraIds}]",
          string.Join(", ", cameraIds));
        return false;
      }
    }

    /// Everything the schedule ticker in VmsSingleton needs, resolved here against the wall clock.
    /// The evaluator and the schedule cache stay in this service — the ticker only spots transitions
    /// and announces them, so it carries no copy of the rules.
    public override async Task<RecordingScheduleStateResponse> GetRecordingScheduleState(
      Google.Protobuf.WellKnownTypes.Empty request,
      ServerCallContext context)
    {
      var ct = context.CancellationToken;
      await scheduleCache.ReloadAsync(ct);

      var now = DateTime.UtcNow;
      var response = new RecordingScheduleStateResponse();

      foreach (var (cameraId, _) in await scheduleDb.ListCamerasWithSchedulesAsync(ct))
      {
        response.ScheduledCameraIds.Add(cameraId);
        if (scheduleCache.IsCameraActive(cameraId, now))
          response.ActiveCameraIds.Add(cameraId);
      }

      var next = scheduleCache.NextTransitionUtc(now);
      if (next is not null)
        response.NextTransition = Timestamp.FromDateTime(DateTime.SpecifyKind(next.Value, DateTimeKind.Utc));

      return response;
    }

    public override async Task<OperationStatus> NotifyCameraRuntimeChanged(
      NotifyCameraRuntimeChangedRequest request,
      ServerCallContext context)
    {
      var ok = await NotifyCameraRuntimeChangedAsync(request.CameraIds, context.CancellationToken);
      return new OperationStatus { Success = ok, Message = ok ? string.Empty : "publish failed" };
    }

    /// Clears the overrides whose window has elapsed. Driven from VmsSingleton: the sweep is
    /// periodic global work and does not belong in a replicated service, while the SQL does belong
    /// here, over VmsCfg's own table. ClearAlarmOverrideAsync is a compare-and-swap on
    /// alarm_override_until, so only the caller that actually cleared a row hears about it — this
    /// stays correct even if two sweeps ever overlap.
    ///
    /// Announcing is left to the caller, which batches: every notification makes a media server
    /// re-read its whole configuration, and a steady stream of alarms would otherwise reload it on
    /// every tick.
    public override async Task<ExpireAlarmOverridesResponse> ExpireAlarmOverrides(
      Empty request,
      ServerCallContext context)
    {
      var response = new ExpireAlarmOverridesResponse();
      foreach (var (cameraId, streamName) in await storage.ListAlarmOverrideStreamsAsync(context.CancellationToken))
      {
        if (!await storage.ClearAlarmOverrideAsync(cameraId, streamName, context.CancellationToken))
          continue;

        logger.LogInformation(
          "Alarm recording expired for camera '{CameraId}' stream='{StreamName}'", cameraId, streamName);
        response.Expired.Add(new ExpiredAlarmOverride { CameraId = cameraId, StreamName = streamName });
      }

      // Also answer with cameras cleared by an earlier sweep whose runtime announcement was never
      // acknowledged: VmsSingleton keeps its retry queue only in memory, and its restart must not
      // lose an expiry that the database has already applied. Each entry carries the generation
      // the caller must send back with its acknowledgement.
      foreach (var pending in await storage.ListPendingAlarmOverrideNotificationsAsync(
        context.CancellationToken))
      {
        response.Pending.Add(new PendingAlarmOverride
        {
          CameraId = pending.CameraId,
          Generation = (ulong)pending.Generation,
        });
      }
      return response;
    }

    public override async Task<OperationStatus> AcknowledgeAlarmOverrideExpiry(
      AcknowledgeAlarmOverrideExpiryRequest request,
      ServerCallContext context)
    {
      var pending = request.Pending
        .Select(p => new PendingAlarmOverrideNotification(p.CameraId, (long)p.Generation))
        .ToList();
      await storage.AcknowledgeAlarmOverrideNotificationsAsync(pending, context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    public override async Task<ListMediaServersResponse> ListMediaServers(
      ListMediaServersRequest request,
      ServerCallContext context)
    {
      var response = new ListMediaServersResponse();
      foreach (var node in await nodes.ListActiveAsync(context.CancellationToken))
      {
        var serverId = node.ServerId;
        // A missing key or an unreadable state store answers "unknown", never "offline": the
        // registry must not invent a heartbeat state it did not measure.
        var status = await _statusReader.ReadAsync(serverId, context.CancellationToken);
        response.Servers.Add(new MediaServerNode
        {
          ServerId = serverId, FsId = node.FsId, OnvifId = node.OnvifId, LoggerId = node.LoggerId, RoiId = node.RoiId,
          AnalyticsId = node.AnalyticsId, Status = status,
          MediaMtxServerId = node.MediaMtxServerId ?? string.Empty,
        });
      }
      return response;
    }

    public override Task<Deployment> GetDeployment(Empty request, ServerCallContext context) =>
      nodes.GetDeploymentAsync(context.CancellationToken);

    public override async Task<OperationStatus> SetEnrollmentOpen(SetEnrollmentOpenRequest request, ServerCallContext context)
    {
      await nodes.SetEnrollmentOpenAsync(request.Open, context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    public override async Task<ListNodesResponse> ListNodes(Empty request, ServerCallContext context)
    {
      var records = await nodes.ListAsync(context.CancellationToken);
      var ids = records.Select(n => n.ServerId).ToList();
      var generations = _nodeGenerations is null
        ? new Dictionary<string, ulong>(StringComparer.Ordinal)
        : await _nodeGenerations.GetGenerationsAsync(ids, context.CancellationToken);
      var reports = _nodeReports is null
        ? new Dictionary<string, NodeConfigSiteReport>(StringComparer.Ordinal)
        : await _nodeReports.GetAsync(ids, context.CancellationToken);
      var response = new ListNodesResponse();
      foreach (var record in records)
      {
        var node = ToProto(record);
        node.ConfigAuthorityGeneration = generations.TryGetValue(record.ServerId, out var generation) ? generation : 0UL;
        if (reports.TryGetValue(record.ServerId, out var report))
        {
          node.ConfigStatus = report.Status;
          node.ConfigDetail = report.Detail;
          node.ConfigAppliedGeneration = report.AppliedGeneration;
          if (report.AppliedAt is { } appliedAt)
            node.ConfigAppliedAt = Timestamp.FromDateTime(
              DateTime.SpecifyKind(appliedAt, DateTimeKind.Utc));
          foreach (var consumer in report.Consumers)
            node.ConfigConsumers.Add(ToProto(consumer));
        }
        var runtime = _nodeState is null
          ? null
          : await _nodeState.ReadLatestProjectionByKindAsync(
            VmsJournal.StateKinds.RuntimeDecision, record.ServerId, context.CancellationToken);
        if (runtime is not null && runtime.Payload.Length > 0)
          FillRuntimeObservation(node, runtime.Payload);
        response.Nodes.Add(node);
      }
      return response;
    }

    private static void FillRuntimeObservation(DeploymentNode node, byte[] payload)
    {
      try
      {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.TryGetProperty("activation_reason", out var reason)
            && reason.ValueKind == JsonValueKind.String)
          node.RuntimeActivationReason = reason.GetString() ?? string.Empty;
        if (root.TryGetProperty("effective_mode", out var mode)
            && mode.ValueKind == JsonValueKind.String)
          node.RuntimeEffectiveMode = mode.GetString() ?? string.Empty;
        if (root.TryGetProperty("activated_at", out var activated)
            && activated.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(
              activated.GetString(), CultureInfo.InvariantCulture,
              DateTimeStyles.RoundtripKind, out var at))
        {
          node.RuntimeActivatedAt = Timestamp.FromDateTime(at.UtcDateTime);
        }
      }
      catch (JsonException)
      {
      }
    }

    public override async Task<EnrollNodeResponse> EnrollNode(EnrollNodeRequest request, ServerCallContext context)
    {
      var (node, package) = await nodes.EnrollAsync(
        request.Name.Trim(), request.Address.Trim(), request.MediaMtx, request.Administrator, context.CancellationToken);
      // The node's onvif instance is a projection of the node: the tree shows it, and its cameras
      // are assigned to it, from the moment the node exists.
      await integrations.SyncOnvifInstancesAsync(context.CancellationToken);
      // Every node's services learn the new one through ListMediaServers: web_srv polls it, and the
      // node's own services read it when they start, which is after this.
      await deviceConfigNotifier.NotifyAsync(
        string.Empty, string.Empty, [], [], context.CancellationToken);
      // A node enrolled again from a new address took its MediaMTX with it.
      return new EnrollNodeResponse { Node = ToProto(node), Package = Google.Protobuf.ByteString.CopyFrom(package) };
    }

    public override async Task<OperationStatus> SetNodeMediaMtxServer(
      SetNodeMediaMtxServerRequest request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.ServerId))
        return new OperationStatus { Success = false, Message = "server_id must not be empty" };
      var affected = await nodes.SetMediaMtxServerAsync(
        request.ServerId.Trim(), request.MediaMtxServerId, context.CancellationToken);
      if (affected.Count > 0)
        await cameraConfig.AnnounceCameraConfigAsync(affected, null, context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    public override async Task<OperationStatus> RemoveNode(RemoveNodeRequest request, ServerCallContext context)
    {
      await nodes.RemoveAsync(request.ServerId, context.CancellationToken);
      // The node is gone (and had no cameras); its builtin instance goes with it.
      await integrations.SyncOnvifInstancesAsync(context.CancellationToken);
      await deviceConfigNotifier.NotifyAsync(
        string.Empty, string.Empty, [], [], context.CancellationToken);
      // Its MediaMTX went with it, and a camera elsewhere may have been assigned that one.
      return new OperationStatus { Success = true };
    }

    public override async Task<IssueAppTokenResponse> IssueAppToken(
      IssueAppTokenRequest request, ServerCallContext context)
    {
      var token = await nodes.IssueAppTokenAsync(request.AppId, context.CancellationToken);
      return new IssueAppTokenResponse { Token = token };
    }

    private SiteBackupService Backup => backup ?? throw new RpcException(new Status(
      StatusCode.Unavailable, "backup service is not configured in this process"));

    public override Task<BackupSettingsState> GetBackupSettings(
      Empty request, ServerCallContext context) =>
      Backup.GetSettingsAsync(context.CancellationToken);

    public override Task<BackupSettingsState> UpdateBackupSettings(
      UpdateBackupSettingsRequest request, ServerCallContext context) =>
      Backup.UpdateSettingsAsync(request.Enabled, request.PeriodDays, request.TargetPath, context.CancellationToken);

    public override Task<BackupStatus> GetBackupStatus(
      Empty request, ServerCallContext context) =>
      Backup.GetStatusAsync(context.CancellationToken);

    public override Task<BeginBackupPeriodResponse> BeginBackupPeriod(
      BeginBackupPeriodRequest request, ServerCallContext context) =>
      Backup.BeginPeriodAsync(request.PeriodKey, request.AttemptId, context.CancellationToken);

    public override Task<OperationStatus> CompleteBackupPeriod(
      CompleteBackupPeriodRequest request, ServerCallContext context) =>
      Backup.CompletePeriodAsync(
        request.PeriodKey, request.AttemptId, request.Success, request.BundlePath, request.Error,
        context.CancellationToken);

    public override Task<MaintenanceState> BeginMaintenance(
      BeginMaintenanceRequest request, ServerCallContext context) =>
      Backup.BeginMaintenanceAsync(
        request.TimeoutSeconds, request.Reason, request.AttemptId, context.CancellationToken);

    public override Task<OperationStatus> EndMaintenance(
      EndMaintenanceRequest request, ServerCallContext context) =>
      Backup.EndMaintenanceAsync(request.Token, request.Version, context.CancellationToken);

    public override Task<MaintenanceState> GetMaintenance(
      Empty request, ServerCallContext context) =>
      Backup.GetMaintenanceAsync(context.CancellationToken);

    public override Task<OperationStatus> ReportBackupExecutor(
      BackupExecutorReport request, ServerCallContext context) =>
      Backup.ReportExecutorAsync(request, context.CancellationToken);

    private NodeBackupService NodeBackup => _nodeBackup ?? throw new RpcException(new Status(
      StatusCode.Unavailable, "node backup service is not configured in this process"));

    public override Task<NodeBackupSettingsState> GetNodeBackupSettings(
      NodeBackupSettingsRequest request, ServerCallContext context)
    {
      if (_profile is { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node backup settings are owned by the Site's VmsCfg"));
      return NodeBackup.GetSettingsAsync(request.ServerId, context.CancellationToken);
    }

    public override Task<NodeBackupSettingsState> UpdateNodeBackupSettings(
      UpdateNodeBackupSettingsRequest request, ServerCallContext context)
    {
      if (_profile is { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node backup settings are owned by the Site's VmsCfg"));
      return NodeBackup.UpdateSettingsAsync(
        request.ServerId, request.Enabled, request.PeriodDays, request.TargetPath,
        context.CancellationToken);
    }

    public override Task<OperationStatus> ReportNodeBackupStatus(
      ReportNodeBackupStatusRequest request, ServerCallContext context)
    {
      if (_profile is { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node backup observations are recorded on the Site"));
      return NodeBackup.ReportStatusAsync(request.ServerId, request.State, context.CancellationToken);
    }

    public override Task<OperationStatus> CompleteNodeBackupPeriod(
      CompleteBackupPeriodRequest request, ServerCallContext context)
    {
      if (_profile is { NodeProfile: false })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node backup period completion is accepted only by a Node's local VmsCfg"));
      return Backup.CompleteNodePeriodAsync(
        request.PeriodKey, request.AttemptId, request.Success, request.BundlePath, request.Error,
        context.CancellationToken);
    }

    public override Task<NodeWriteAdmissionState> GetNodeWriteAdmission(
      Empty request, ServerCallContext context) =>
      NodeBackup.GetWriteAdmissionAsync(context.CancellationToken);

    private static DeploymentNode ToProto(DbMediaServerNode n) => new()
    {
      ServerId = n.ServerId, Name = n.Name, Address = n.Address, MediaMtx = n.MediaMtx, Configured = n.Configured,
      Active = n.Active, AnalyticsId = n.AnalyticsId,
      MediaMtxServerId = n.MediaMtxServerId ?? string.Empty,
      EnrolledAt = Timestamp.FromDateTime(DateTime.SpecifyKind(n.EnrolledAt, DateTimeKind.Utc)),
    };

    public override async Task<ListRecordingProfilesResponse> ListRecordingProfiles(
      ListRecordingProfilesRequest request,
      ServerCallContext context)
    {
      var response = new ListRecordingProfilesResponse();
      response.Profiles.AddRange(await storage.ListRecordingProfilesAsync(context.CancellationToken));
      return response;
    }

    public override async Task<OperationStatus> UpsertRecordingProfile(
      RecordingProfile request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.Name))
        return new OperationStatus { Success = false, Message = "name must not be empty" };

      var ct = context.CancellationToken;
      var outcome = await storage.UpsertRecordingProfileAsync(request, ct);
      logger.LogInformation("Recording profile '{Name}' upserted (id={Id}, mode={Mode})", request.Name, request.Id, request.Mode);
      // CameraSetup embeds the profile's parameters, so editing an existing profile changes the
      // configuration of every camera that uses it — as base or as an override. Creating a profile
      // has no users yet, and a no-op or a refused builtin edit changed nothing.
      if (outcome.Changed && outcome.AffectedCameraIds.Count > 0)
        await AnnounceCameraConfigAsync(outcome.AffectedCameraIds, null, ct);
      return new OperationStatus { Success = true };
    }

    public override async Task<OperationStatus> RemoveRecordingProfile(
      RecordingProfileRequest request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.Id))
        return new OperationStatus { Success = false, Message = "id must not be empty" };
      if (!Guid.TryParse(request.Id, out _))
        return new OperationStatus { Success = false, Message = "id must be a valid UUID" };

      var ct = context.CancellationToken;
      var (removed, affected) = await storage.RemoveRecordingProfileAsync(request.Id, ct);
      if (removed)
      {
        logger.LogInformation("Recording profile '{Id}' removed", request.Id);
        if (affected.Count > 0)
          await AnnounceCameraConfigAsync(affected, null, ct);
      }
      return new OperationStatus { Success = removed };
    }

    public override async Task<OperationStatus> SetStreamOverride(
      SetStreamOverrideRequest request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.CameraId) || string.IsNullOrWhiteSpace(request.StreamName))
        return new OperationStatus { Success = false, Message = "camera_id and stream_name are required" };

      if (string.IsNullOrWhiteSpace(request.ProfileId) || !Guid.TryParse(request.ProfileId, out _))
        return new OperationStatus { Success = false, Message = "profile_id must be a valid UUID" };

      var allowed = await storage.IsRecordingProfileAllowedAsync(
        request.CameraId, request.StreamName, request.ProfileId, context.CancellationToken);
      if (allowed is null)
        return new OperationStatus { Success = false, Message = "unknown stream or recording profile" };
      if (!allowed.Value)
        return new OperationStatus
        {
          Success = false,
          Message = "stream is not available for recording; enable that first",
        };

      await storage.SetStreamOverrideAsync(request.CameraId, request.StreamName, request.ProfileId, context.CancellationToken);
      logger.LogInformation("Stream override set: camera='{CameraId}' stream='{StreamName}' profile='{ProfileId}'", request.CameraId, request.StreamName, request.ProfileId);
      await AnnounceCameraConfigAsync(request.CameraId, context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    public override async Task<OperationStatus> ClearStreamOverride(
      ClearStreamOverrideRequest request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.CameraId) || string.IsNullOrWhiteSpace(request.StreamName))
        return new OperationStatus { Success = false, Message = "camera_id and stream_name are required" };

      await storage.ClearStreamOverrideAsync(request.CameraId, request.StreamName, context.CancellationToken);
      logger.LogInformation("Stream override cleared: camera='{CameraId}' stream='{StreamName}'", request.CameraId, request.StreamName);
      await AnnounceCameraConfigAsync(request.CameraId, context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    public override async Task<OperationStatus> SetStreamRecordingProfile(
      SetStreamRecordingProfileRequest request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.CameraId) || string.IsNullOrWhiteSpace(request.StreamName))
        return new OperationStatus { Success = false, Message = "camera_id and stream_name are required" };

      if (string.IsNullOrWhiteSpace(request.ProfileId) || !Guid.TryParse(request.ProfileId, out _))
        return new OperationStatus { Success = false, Message = "profile_id must be a valid UUID" };

      var allowed = await storage.IsRecordingProfileAllowedAsync(
        request.CameraId, request.StreamName, request.ProfileId, context.CancellationToken);
      if (allowed is null)
        return new OperationStatus { Success = false, Message = "unknown stream or recording profile" };
      if (!allowed.Value)
        return new OperationStatus
        {
          Success = false,
          Message = "stream is not available for recording; enable that first",
        };

      await storage.SetStreamRecordingProfileAsync(request.CameraId, request.StreamName, request.ProfileId, context.CancellationToken);
      logger.LogInformation("Stream recording profile set: camera='{CameraId}' stream='{StreamName}' profile='{ProfileId}'", request.CameraId, request.StreamName, request.ProfileId);
      await AnnounceCameraConfigAsync(request.CameraId, context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    public override async Task<SetCameraContinuousRecordingResponse> SetCameraContinuousRecording(
      SetCameraContinuousRecordingRequest request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.CameraId))
        return new SetCameraContinuousRecordingResponse { Success = false, Message = "camera_id is required" };

      var changed = await storage.SetCameraContinuousRecordingAsync(
        request.CameraId, request.On, context.CancellationToken);

      // Nothing moved: either every stream already held the target profile, or the camera has no
      // stream that may be recorded at all. Neither is an error, and neither is worth a cache drop.
      if (changed.Count == 0)
        return new SetCameraContinuousRecordingResponse { Success = true };

      logger.LogInformation(
        "Camera continuous recording {State}: camera='{CameraId}' streams=[{Streams}]",
        request.On ? "on" : "off", request.CameraId, string.Join(", ", changed));
      await AnnounceCameraConfigAsync(request.CameraId, context.CancellationToken);

      var response = new SetCameraContinuousRecordingResponse { Success = true };
      response.ChangedStreams.AddRange(changed);
      return response;
    }

    public override async Task<ListRecordingSchedulesResponse> ListRecordingSchedules(
      ListRecordingSchedulesRequest request,
      ServerCallContext context)
    {
      var response = new ListRecordingSchedulesResponse();
      response.Schedules.AddRange(await scheduleDb.ListSchedulesAsync(context.CancellationToken));
      return response;
    }

    public override async Task<OperationStatus> UpsertRecordingSchedule(
      RecordingSchedule request,
      ServerCallContext context)
    {
      var invalid = ValidateSchedule(request);
      if (invalid is not null)
        return new OperationStatus { Success = false, Message = invalid };

      var ct = context.CancellationToken;

      Guid id;
      IReadOnlyList<string> affected;
      try
      {
        (id, affected) = await scheduleDb.UpsertScheduleAsync(request, ct);
      }
      catch (Exception ex) when (IsUniqueViolation(ex))
      {
        return new OperationStatus
        {
          Success = false,
          Message = $"a recording schedule named '{request.Name}' already exists",
        };
      }

      logger.LogInformation(
        "Recording schedule '{Name}' upserted (id={Id}, tz={Timezone}, windows={Windows}, lead_in={LeadIn}s)",
        request.Name, id, request.Timezone, request.Windows.Count, request.LeadInSeconds);

      await scheduleCache.ReloadAsync(ct);
      await BumpScheduleVersionAsync(ct);
      NotifyRecordingScheduleChanged();
      // Editing a schedule changes which windows are open for every camera using it. The runtime
      // event is the fast path; ScheduleDb moved the camera revisions in the same transaction, so
      // the periodic resync recovers a lost event even after a VmsSingleton restart.
      _ = await NotifyCameraRuntimeChangedAsync(affected, ct);
      return new OperationStatus { Success = true };
    }

    /// Returns an error message, or null when the schedule is valid. Everything the evaluator would
    /// otherwise have to guess about is rejected here instead: a bad timezone would silently shift
    /// every window, and a zero-length window would read as a full 24 hours.
    private static string? ValidateSchedule(RecordingSchedule schedule)
    {
      if (string.IsNullOrWhiteSpace(schedule.Name))
        return "name must not be empty";

      if (string.IsNullOrWhiteSpace(schedule.Timezone))
        return "timezone must not be empty";

      if (!RecordingScheduleEvaluator.IsKnownTimeZone(schedule.Timezone))
        return $"unknown timezone '{schedule.Timezone}': expected an IANA id such as 'America/New_York'";

      if (schedule.LeadInSeconds > SecondsPerDay)
        return "lead_in_seconds must not exceed one day";

      foreach (var w in schedule.Windows)
      {
        if (w.StartSecond >= SecondsPerDay)
          return $"window start {w.StartSecond} is out of range (0..{SecondsPerDay - 1})";

        if (w.EndSecond > SecondsPerDay)
          return $"window end {w.EndSecond} is out of range (0..{SecondsPerDay})";

        // end < start is a window wrapping past midnight; end == start would be indistinguishable
        // from a full day, so it is rejected rather than guessed.
        if (w.EndSecond == w.StartSecond)
          return "window end must differ from its start";

        if (w.Kind == ScheduleWindowKind.ScheduleWindowDate)
        {
          if (!DateOnly.TryParse(w.Date, out _))
            return $"window date '{w.Date}' is not a valid YYYY-MM-DD date";
        }
        else if (w.DayOfWeek > 6)
        {
          return $"window day_of_week {w.DayOfWeek} is out of range (0=Sunday..6=Saturday)";
        }
      }

      return null;
    }

    private const uint SecondsPerDay = 24 * 60 * 60;

    /// Postgres unique-violation (23505) anywhere in the exception chain — EF wraps it in
    /// DbUpdateException.
    private static bool IsUniqueViolation(Exception ex) => HasSqlState(ex, "23505");

    /// Postgres foreign-key violation (23503).
    private static bool IsForeignKeyViolation(Exception ex) => HasSqlState(ex, "23503");

    private static bool HasSqlState(Exception? ex, string sqlState)
    {
      for (; ex is not null; ex = ex.InnerException)
      {
        if (ex is PostgresException pg && pg.SqlState == sqlState)
          return true;
      }
      return false;
    }

    public override async Task<OperationStatus> RemoveRecordingSchedule(
      RecordingScheduleRequest request,
      ServerCallContext context)
    {
      if (!Guid.TryParse(request.Id, out var id))
        return new OperationStatus { Success = false, Message = "id must be a valid UUID" };

      var ct = context.CancellationToken;
      var (removed, affected) = await scheduleDb.RemoveScheduleAsync(id, ct);
      if (!removed)
        return new OperationStatus { Success = false, Message = "schedule not found" };

      logger.LogInformation("Recording schedule '{Id}' removed", id);
      await scheduleCache.ReloadAsync(ct);
      await BumpScheduleVersionAsync(ct);
      NotifyRecordingScheduleChanged();
      // Best effort: the DB is the truth and the periodic re-evaluation announces the closed
      // window for cameras that lost their assignment. Their revisions moved in the same
      // transaction, so a camera removed from every schedule is still re-read by the periodic
      // resync after a restart.
      _ = await NotifyCameraRuntimeChangedAsync(affected, ct);
      return new OperationStatus { Success = true };
    }

    public override async Task<OperationStatus> SetCameraSchedules(
      SetCameraSchedulesRequest request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.CameraId))
        return new OperationStatus { Success = false, Message = "camera_id must not be empty" };

      foreach (var raw in request.ScheduleIds)
      {
        if (!Guid.TryParse(raw, out _))
          return new OperationStatus { Success = false, Message = $"schedule id '{raw}' is not a valid UUID" };
      }

      var ct = context.CancellationToken;
      try
      {
        await scheduleDb.SetCameraSchedulesAsync(request.CameraId, request.ScheduleIds, ct);
      }
      catch (Exception ex) when (IsForeignKeyViolation(ex))
      {
        // Either the camera or one of the schedules was removed between listing and assigning.
        return new OperationStatus
        {
          Success = false,
          Message = "camera or schedule no longer exists",
        };
      }

      logger.LogInformation(
        "Camera '{CameraId}' schedules set: [{ScheduleIds}]",
        request.CameraId, string.Join(", ", request.ScheduleIds));

      await scheduleCache.ReloadAsync(ct);
      await BumpScheduleVersionAsync(ct);
      NotifyRecordingScheduleChanged();
      // Assignment is declarative (device-config-changed), and the active window can flip at once
      // (camera-runtime-changed). Both are best effort; the periodic re-evaluation converges.
      await AnnounceCameraConfigAsync(request.CameraId, ct);
      _ = await NotifyCameraRuntimeChangedAsync([request.CameraId], ct);
      return new OperationStatus { Success = true };
    }

    public override async Task<ActivateAlarmOverrideResponse> ActivateAlarmOverride(
      ActivateAlarmOverrideRequest request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.CameraId) || request.Until is null)
        return new ActivateAlarmOverrideResponse { Activated = false };

      var streamName = request.HasStreamName && !string.IsNullOrWhiteSpace(request.StreamName)
        ? request.StreamName : null;
      var until = request.Until.ToDateTime().ToUniversalTime();

      var expectedOverrides = request.ExpectedOverrideRevisions.Count == 0
        ? null
        : request.ExpectedOverrideRevisions.ToDictionary(
          kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
      var outcome = await storage.ActivateAlarmOverrideAsync(
        request.CameraId, streamName, until, context.CancellationToken,
        request.ExpectedAssignmentRevision, expectedOverrides);

      if (outcome.Started)
      {
        logger.LogInformation("Alarm override activated: camera='{CameraId}' stream='{StreamName}' until={Until}", request.CameraId, streamName, until);
        // Runtime state, not declarative configuration: the override changes what records now.
        // Best effort, as before; expiry is announced with retry by VmsSingleton.
        _ = await NotifyCameraRuntimeChangedAsync([request.CameraId], context.CancellationToken);
      }
      else if (outcome.Extended)
      {
        // Deliberately quiet, and deliberately without any event: the stream is already
        // recording, so a change here would make every re-fire of a motion detector reload
        // every camera on the node for no visible effect. The new deadline matters only to
        // AlarmOverrideExpiryService, which reads the table directly.
        logger.LogDebug("Alarm override extended: camera='{CameraId}' stream='{StreamName}' until={Until}", request.CameraId, streamName, until);
      }

      // Reported as activated only on the transition — the caller (VmsFs) pushes camera state on
      // the strength of this, and re-pushing an unchanged state is exactly the storm above.
      return new ActivateAlarmOverrideResponse { Activated = outcome.Started };
    }

    public override async Task<ActiveAlarmOverridesResponse> GetActiveAlarmOverrides(
      Empty request,
      ServerCallContext context)
    {
      var response = new ActiveAlarmOverridesResponse();
      var utcNow = DateTime.UtcNow;
      foreach (var (cameraId, streamName, until) in
               await storage.ListActiveAlarmOverrideStreamsAsync(utcNow, context.CancellationToken))
      {
        var entry = new ActiveAlarmOverride
        {
          CameraId = cameraId,
          Until = Timestamp.FromDateTime(until),
        };
        if (!string.IsNullOrWhiteSpace(streamName))
          entry.StreamName = streamName;
        response.Overrides.Add(entry);
      }
      return response;
    }

    public override async Task<ListMediaMtxServersResponse> ListMediaMtxServers(
      ListMediaMtxServersRequest request,
      ServerCallContext context)
    {
      var response = new ListMediaMtxServersResponse();
      response.Servers.AddRange(await storage.ListMediaMtxServersAsync(context.CancellationToken));
      return response;
    }

    public override async Task<OperationStatus> UpsertMediaMtxServer(
      MediaMtxServer request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.Name))
        return new OperationStatus { Success = false, Message = "name must not be empty" };

      if (string.IsNullOrWhiteSpace(request.Host))
        return new OperationStatus { Success = false, Message = "host must not be empty" };

      IReadOnlyList<string> affected;
      try
      {
        affected = await storage.UpsertMediaMtxServerAsync(request, context.CancellationToken);
      }
      catch (InvalidOperationException ex)
      {
        return new OperationStatus { Success = false, Message = ex.Message };
      }
      logger.LogInformation(
        "MediaMTX server '{Name}' upserted (id={Id}, affected cameras={Count})",
        request.Name, request.Id, affected.Count);
      if (affected.Count > 0)
        await AnnounceCameraConfigAsync(affected, null, context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    public override async Task<OperationStatus> RemoveMediaMtxServer(
      MediaMtxServerRequest request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.Id))
        return new OperationStatus { Success = false, Message = "id must not be empty" };

      bool removed;
      try
      {
        removed = await storage.RemoveMediaMtxServerAsync(request.Id, context.CancellationToken);
      }
      catch (InvalidOperationException ex)
      {
        return new OperationStatus { Success = false, Message = ex.Message };
      }
      if (removed)
        logger.LogInformation("MediaMTX server '{Id}' removed", request.Id);
      return new OperationStatus { Success = removed, Message = removed ? string.Empty : "not found" };
    }

    public override async Task<GetCameraMediaMtxServerResponse> GetCameraMediaMtxServer(
      SourceRequest request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.SourceId))
        return new GetCameraMediaMtxServerResponse { Found = false };

      var server = await storage.ResolveMediaMtxServerAsync(request.SourceId, context.CancellationToken);
      return server is null
        ? new GetCameraMediaMtxServerResponse { Found = false }
        : new GetCameraMediaMtxServerResponse { Found = true, Server = server };
    }

    public override async Task<LiveSessionRecord> BeginLiveSession(
      BeginLiveSessionRequest request,
      ServerCallContext context)
    {
      var storage = RequireLiveSessions();
      try
      {
        return await storage.BeginAsync(request, context.CancellationToken);
      }
      catch (InvalidOperationException ex)
      {
        throw new RpcException(new Status(MapLiveSessionStatus(ex.Message), ex.Message));
      }
      catch (ArgumentException ex)
      {
        throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
      }
    }

    public override async Task<LiveSessionRecord> CompleteLiveSession(
      CompleteLiveSessionRequest request,
      ServerCallContext context)
    {
      var storage = RequireLiveSessions();
      try
      {
        return await storage.CompleteAsync(request, context.CancellationToken);
      }
      catch (InvalidOperationException ex)
      {
        throw new RpcException(new Status(MapLiveSessionStatus(ex.Message), ex.Message));
      }
    }

    public override async Task<RenewLiveSessionResponse> RenewLiveSession(
      RenewLiveSessionRequest request,
      ServerCallContext context)
    {
      var storage = RequireLiveSessions();
      try
      {
        return await storage.RenewAsync(request, context.CancellationToken);
      }
      catch (InvalidOperationException ex)
      {
        throw new RpcException(new Status(MapLiveSessionStatus(ex.Message), ex.Message));
      }
    }

    public override async Task<LiveSessionRecord> CloseLiveSession(
      CloseLiveSessionRequest request,
      ServerCallContext context)
    {
      var storage = RequireLiveSessions();
      try
      {
        return await storage.CloseAsync(request, context.CancellationToken);
      }
      catch (InvalidOperationException ex)
      {
        throw new RpcException(new Status(MapLiveSessionStatus(ex.Message), ex.Message));
      }
    }

    public override async Task<LiveSessionRecord> GetLiveSession(
      GetLiveSessionRequest request,
      ServerCallContext context)
    {
      var storage = RequireLiveSessions();
      return await storage.GetAsync(
        request.SessionId, request.OwnerServerId, context.CancellationToken);
    }

    public override async Task<ListLiveSessionsResponse> ListLiveSessions(
      ListLiveSessionsRequest request,
      ServerCallContext context)
    {
      var storage = RequireLiveSessions();
      return await storage.ListAsync(request, context.CancellationToken);
    }

    private LiveSessionStorage RequireLiveSessions() =>
      _liveSessions ?? throw new RpcException(new Status(
        StatusCode.Unavailable, "live session storage is not configured in this VmsCfg"));

    private static StatusCode MapLiveSessionStatus(string message)
    {
      if (message.Contains("camera not found", StringComparison.OrdinalIgnoreCase) ||
          message.Contains("stream not found", StringComparison.OrdinalIgnoreCase) ||
          message.Contains("camera is not owned", StringComparison.OrdinalIgnoreCase))
        return StatusCode.NotFound;
      if (message.Contains("must be", StringComparison.OrdinalIgnoreCase) ||
          message.Contains("empty", StringComparison.OrdinalIgnoreCase) ||
          message.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
          message.Contains("Location path", StringComparison.OrdinalIgnoreCase) ||
          message.Contains("close state", StringComparison.OrdinalIgnoreCase) ||
          message.Contains("cannot complete", StringComparison.OrdinalIgnoreCase))
        return StatusCode.InvalidArgument;
      return StatusCode.FailedPrecondition;
    }

    public override async Task<ListMonitorsResponse> ListMonitors(
      ListMonitorsRequest request,
      ServerCallContext context)
    {
      var response = new ListMonitorsResponse();
      response.Monitors.AddRange(await storage.ListMonitorsAsync(request.Owner, context.CancellationToken));
      return response;
    }

    public override async Task<MonitorSetup> UpsertMonitor(MonitorSetup request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.Name))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "name must not be empty"));

      if (string.IsNullOrWhiteSpace(request.Layout))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "layout must not be empty"));

      // Boards are created freely by operators, so the cap is enforced here rather than left to
      // the UI — only on creation, so an existing set of boards stays editable.
      if (request.Kind == CameraStorage.MonitorKindInvestigation && string.IsNullOrEmpty(request.MonitorId))
      {
        var existing = await storage.CountInvestigationBoardsAsync(request.Owner, context.CancellationToken);
        if (existing >= MaxInvestigationBoardsPerOwner)
          throw new RpcException(new Status(
            StatusCode.FailedPrecondition,
            $"investigation board limit reached ({MaxInvestigationBoardsPerOwner})"));
      }

      MonitorSetup? result;
      try
      {
        result = await storage.UpsertMonitorAsync(request, context.CancellationToken);
      }
      // ON CONFLICT resolves a clash on the id; a clash on (name, kind, owner) is a different row
      // entirely and surfaces as a unique violation. Reachable in ordinary use — two tabs both
      // auto-naming a new board pick "Investigation 1" from their own stale list — so it has to
      // come back as a stated reason, not as an unhandled 500.
      catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
      {
        throw new RpcException(new Status(StatusCode.AlreadyExists, $"a monitor named '{request.Name}' already exists"));
      }

      if (result is null)
        throw new RpcException(new Status(StatusCode.PermissionDenied, "monitor belongs to another user"));

      logger.LogInformation("Monitor '{Name}' upserted (id={Id}, layout={Layout}, kind={Kind})",
        result.Name, result.MonitorId, result.Layout, result.Kind);
      return result;
    }

    public override async Task<OperationStatus> RemoveMonitor(RemoveMonitorRequest request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.MonitorId))
        return new OperationStatus { Success = false, Message = "monitor_id must not be empty" };

      var removed = await storage.RemoveMonitorAsync(request.MonitorId, request.Owner, context.CancellationToken);
      if (removed)
        logger.LogInformation("Monitor '{Id}' removed", request.MonitorId);
      return new OperationStatus { Success = removed, Message = removed ? "ok" : "not found" };
    }

    public override async Task<OperationStatus> SetMonitorCameras(
      SetMonitorCamerasRequest request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.MonitorId))
        return new OperationStatus { Success = false, Message = "monitor_id must not be empty" };

      var ok = await storage.SetMonitorCamerasAsync(
        request.MonitorId, request.CameraIds, request.Owner, context.CancellationToken);
      if (!ok)
        return new OperationStatus { Success = false, Message = "monitor not found" };

      logger.LogInformation("Monitor '{MonitorId}' camera pool set ({Count} cameras)", request.MonitorId, request.CameraIds.Count);
      return new OperationStatus { Success = true };
    }

    public override async Task<OperationStatus> SetMonitorSlot(
      SetMonitorSlotRequest request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.MonitorId) || string.IsNullOrWhiteSpace(request.CameraId))
        return new OperationStatus { Success = false, Message = "monitor_id and camera_id must not be empty" };

      var ok = await storage.SetMonitorSlotAsync(
        request.MonitorId, request.SlotIndex, request.CameraId, request.Owner, context.CancellationToken);
      if (!ok)
        return new OperationStatus { Success = false, Message = "monitor not found" };

      logger.LogInformation("Monitor '{MonitorId}' slot {SlotIndex} set to camera '{CameraId}'", request.MonitorId, request.SlotIndex, request.CameraId);
      return new OperationStatus { Success = true };
    }

    public override async Task<OperationStatus> SetMonitorSlotStream(
      SetMonitorSlotStreamRequest request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.MonitorId) || !Guid.TryParse(request.MonitorId, out var monitorId))
        return new OperationStatus { Success = false, Message = "monitor_id must be a valid UUID" };

      // No ownership check: this writes only the caller's own row, and a wall is deliberately
      // visible to everyone who can see the monitor.
      await storage.SetMonitorSlotStreamAsync(
        request.Owner, monitorId, request.SlotIndex, request.StreamName, context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    public override async Task<OperationStatus> ClearMonitorSlot(
      ClearMonitorSlotRequest request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.MonitorId))
        return new OperationStatus { Success = false, Message = "monitor_id must not be empty" };

      // Deleting a cell that is already empty is not a failure — dragging the last camera out of a
      // slot and dragging it back is a perfectly ordinary thing to do.
      await storage.ClearMonitorSlotAsync(
        request.MonitorId, request.SlotIndex, request.Owner, context.CancellationToken);
      logger.LogInformation("Monitor '{MonitorId}' slot {SlotIndex} cleared", request.MonitorId, request.SlotIndex);
      return new OperationStatus { Success = true };
    }

    public override async Task<MonitorSetup> CopyMonitor(CopyMonitorRequest request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.MonitorId))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "monitor_id must not be empty"));

      var existing = await storage.CountInvestigationBoardsAsync(request.TargetOwner, context.CancellationToken);
      if (existing >= MaxInvestigationBoardsPerOwner)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition,
          $"recipient already has {MaxInvestigationBoardsPerOwner} investigation boards"));

      var copy = await storage.CopyMonitorAsync(
                   request.MonitorId, request.Owner, request.TargetOwner, context.CancellationToken)
                 ?? throw new RpcException(new Status(StatusCode.PermissionDenied, "monitor is not yours to share"));

      logger.LogInformation("Monitor '{Id}' copied to '{Target}' as '{Name}'",
        request.MonitorId, request.TargetOwner, copy.Name);
      return copy;
    }

    public override async Task<DemoMonitorReport> InstallDemo(
      InstallDemoRequest request, ServerCallContext context)
    {
      if (!string.Equals(request.DemoKey, VmsCfg.Demo.DemoMonitor.DemoKey, StringComparison.Ordinal))
        throw new RpcException(new Status(
          StatusCode.InvalidArgument, $"There is no demo world '{request.DemoKey}'"));
      if (DeploymentProfile.FromEnvironment() is { NodeProfile: true })
        throw new RpcException(new Status(StatusCode.FailedPrecondition,
          "demo seeding is disabled on a Node: its configuration comes from the applied Site slice"));
      if (DeploymentProfile.FromEnvironment() is { NewSiteProfile: true } &&
          string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OWN_SERVER_ID")))
        throw new RpcException(new Status(StatusCode.FailedPrecondition,
          "the demo world needs a local video node (OWN_SERVER_ID), which a Site-only installation does not have"));

      var installation = await demoInstaller.InstallAsync(context.CancellationToken);
      var plan = installation.Monitor;

      logger.LogInformation(
        "Demo installed: {Cameras} cameras, wall '{Name}' with {Placed} placed, {Skipped} skipped; " +
        "parts configured: {Parts}; reaction installed: {Rule}; slaves following: {Slaves}",
        installation.Cameras.Installed.Count, plan.Name, plan.Cameras.Count, plan.Skipped.Count,
        string.Join(", ", installation.Devices.Configured), installation.Routing.Installed,
        string.Join(", ", installation.Bindings.Bound));

      var report = new DemoMonitorReport { Installed = true };
      report.PlacedCameras.AddRange(plan.Cameras);
      // The cameras written, then the ones the world could not place: the wall's skipped list and
      // the cameras' own are the same names when the simulator is not there to be provisioned.
      report.SkippedCameras.AddRange(
        installation.Cameras.Skipped.Concat(plan.Skipped).Distinct(StringComparer.Ordinal));
      return report;
    }

    public override async Task<OperationStatus> RemoveDemo(
      InstallDemoRequest request, ServerCallContext context)
    {
      if (!string.Equals(request.DemoKey, VmsCfg.Demo.DemoMonitor.DemoKey, StringComparison.Ordinal))
        throw new RpcException(new Status(
          StatusCode.InvalidArgument, $"There is no demo world '{request.DemoKey}'"));

      var removed = await demoInstaller.RemoveAsync(context.CancellationToken);
      if (removed)
        logger.LogInformation("Demo world '{Key}' removed", VmsCfg.Demo.DemoMonitor.DemoKey);

      return new OperationStatus { Success = true, Message = removed ? "ok" : "not installed" };
    }

    public override async Task<ListOnvifAlarmFiltersResponse> ListOnvifAlarmFilters(
      ListOnvifAlarmFiltersRequest request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.CameraId))
        return new ListOnvifAlarmFiltersResponse();

      var filters = await storage.ListOnvifAlarmFiltersAsync(request.CameraId, context.CancellationToken);
      var response = new ListOnvifAlarmFiltersResponse();
      response.Filters.AddRange(filters);
      return response;
    }

    public override async Task<OnvifAlarmFilter> UpsertOnvifAlarmFilter(
      OnvifAlarmFilter request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.CameraId))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "camera_id is required"));
      if (string.IsNullOrWhiteSpace(request.FilterText))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "filter_text is required"));
      if (request.TimeoutSeconds <= 0)
        request.TimeoutSeconds = 30;

      var result = await storage.UpsertOnvifAlarmFilterAsync(request, context.CancellationToken);
      logger.LogInformation("ONVIF alarm filter '{Id}' upserted for camera '{CameraId}'", result.Id, result.CameraId);
      await AnnounceCameraConfigAsync(result.CameraId, context.CancellationToken);
      return result;
    }

    public override async Task<OperationStatus> RemoveOnvifAlarmFilter(
      OnvifAlarmFilterRequest request,
      ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.Id))
        return new OperationStatus { Success = false, Message = "id is required" };

      var (removed, cameraId) = await storage.RemoveOnvifAlarmFilterAsync(request.Id, context.CancellationToken);
      if (removed && cameraId is not null)
      {
        logger.LogInformation("ONVIF alarm filter '{Id}' removed (camera='{CameraId}')", request.Id, cameraId);
        await AnnounceCameraConfigAsync(cameraId, context.CancellationToken);
      }
      return new OperationStatus { Success = removed };
    }

    public override async Task<OperationStatus> SubscribeOnvifEvents(
      OnvifSubscriptionRequest request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.CameraId))
        return new OperationStatus { Success = false, Message = "camera_id is required" };
      await storage.SubscribeOnvifEventsAsync(request.CameraId, context.CancellationToken);
      logger.LogInformation("ONVIF event subscription enabled for camera '{CameraId}'", request.CameraId);
      await AnnounceCameraConfigAsync(request.CameraId, context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    public override async Task<OperationStatus> UnsubscribeOnvifEvents(
      OnvifSubscriptionRequest request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.CameraId))
        return new OperationStatus { Success = false, Message = "camera_id is required" };
      await storage.UnsubscribeOnvifEventsAsync(request.CameraId, context.CancellationToken);
      logger.LogInformation("ONVIF event subscription disabled for camera '{CameraId}'", request.CameraId);
      await AnnounceCameraConfigAsync(request.CameraId, context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    public override async Task<OnvifSubscriptionsResponse> ListOnvifSubscriptions(
      Google.Protobuf.WellKnownTypes.Empty request, ServerCallContext context)
    {
      var list = await storage.ListOnvifSubscriptionsAsync(context.CancellationToken);
      var response = new OnvifSubscriptionsResponse();
      response.Cameras.AddRange(list.Select(x => new OnvifCameraEntry
      {
        CameraId           = x.CameraId,
        Subscribed         = x.Subscribed,
        PollTimeoutSeconds = x.PollTimeoutSeconds,
        MessageLimit       = x.MessageLimit,
      }));
      return response;
    }

    public override async Task<OperationStatus> SetOnvifSubscribed(
      SetOnvifSubscribedRequest request, ServerCallContext context)
    {
      await storage.SetOnvifSubscribedAsync(request.CameraId, request.Subscribed, context.CancellationToken);
      logger.LogInformation("Camera '{CameraId}' ONVIF event subscription set to {Subscribed}", request.CameraId, request.Subscribed);
      await AnnounceCameraConfigAsync(request.CameraId, context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    public override async Task<OperationStatus> SetOnvifPollConfig(
      SetOnvifPollConfigRequest request, ServerCallContext context)
    {
      if (request.PollTimeoutSeconds <= 0 || request.MessageLimit <= 0)
        return new OperationStatus { Success = false, Message = "poll_timeout_seconds and message_limit must be positive" };

      await storage.SetOnvifPollConfigAsync(request.CameraId, request.PollTimeoutSeconds, request.MessageLimit, context.CancellationToken);
      logger.LogInformation("Camera '{CameraId}' ONVIF poll config set: timeout={Timeout}s limit={Limit}", request.CameraId, request.PollTimeoutSeconds, request.MessageLimit);
      await AnnounceCameraConfigAsync(request.CameraId, context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    public override async Task<GetCamStateResponse> GetCamState(
      GetCamStateRequest request, ServerCallContext context)
    {
      var armed = await storage.GetCameraArmedAsync(request.CameraId, context.CancellationToken);
      return new GetCamStateResponse { Armed = armed };
    }

    public override async Task<GetCamStatesResponse> GetCamStates(
      GetCamStatesRequest request, ServerCallContext context)
    {
      var states = await storage.GetCameraArmedManyAsync(
        request.CameraIds, context.CancellationToken);
      var response = new GetCamStatesResponse();
      response.States.AddRange(states.Select(kv => new CameraArmState
      {
        CameraId = kv.Key,
        Armed = kv.Value,
      }));
      return response;
    }

    public override async Task<NodeArmingPlanResponse> GetNodeArmingPlan(
      GetNodeArmingPlanRequest request, ServerCallContext context)
    {
      if (_armingPlan is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "the arming plan is not available in this process"));
      return await _armingPlan.GetPlanAsync(request.ServerId, context.CancellationToken);
    }

    public override async Task<GetNodeLocalReactionsResponse> GetNodeLocalReactions(
      GetNodeLocalReactionsRequest request, ServerCallContext context)
    {
      if (_ruleContext is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "the rule context is not available in this process"));
      var json = await _ruleContext.GetLocalReactionsJsonAsync(context.CancellationToken);
      return new GetNodeLocalReactionsResponse { ReactionsJson = json };
    }

    public override async Task<GetNodeMapPartsResponse> GetNodeMapParts(
      GetNodeMapPartsRequest request, ServerCallContext context)
    {
      if (_ruleContext is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "the rule context is not available in this process"));
      var parts = await _ruleContext.GetMapPartsAsync(context.CancellationToken);
      var response = new GetNodeMapPartsResponse();
      response.Parts.AddRange(parts.Select(p => new NodeMapPart
      {
        ObjectId = p.ObjectId,
        SourceKind = p.SourceKind,
        SourceId = p.SourceId,
        PartKind = p.PartKind,
        PartToken = p.PartToken,
      }));
      return response;
    }

    public override async Task<ApplyDueNodeArmingBoundariesResponse> ApplyDueNodeArmingBoundaries(
      ApplyDueNodeArmingBoundariesRequest request, ServerCallContext context)
    {
      if (_armingPlan is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "the arming plan is not available in this process"));
      if (request.PlanRevision == 0 || request.PlanRevision > long.MaxValue)
        throw new RpcException(new Status(StatusCode.InvalidArgument, "plan_revision is out of range"));
      var ct = context.CancellationToken;
      var result = await _armingPlan.ApplyDueAsync(request.PlanRevision, ct);
      if (result.Applied && result.Boundaries.Count > 0)
      {
        var changedCameras = result.Boundaries
          .Where(b => string.Equals(b.SourceKind, "camera", StringComparison.Ordinal) &&
                      string.Equals(b.PartKind, "device", StringComparison.Ordinal))
          .Select(b => b.SourceId)
          .Distinct(StringComparer.Ordinal)
          .ToList();
        if (changedCameras.Count > 0)
        {
          // The caches, watches and recording policy read the camera's effective flag from here;
          // the runtime announcement is the same path a schedule boundary takes.
          await NotifyCameraRuntimeChangedAsync(changedCameras, ct);
          foreach (var cameraId in changedCameras)
            NotifyCameraStateChanged(cameraId);
        }
      }
      return result;
    }

    // The map's derived write. It answers whether anything changed, and only a change is announced:
    // that is what ends the round "the map writes, the event arrives, the map looks again".
    public override async Task<SetCamArmedResponse> SetCamArmed(
      SetCamArmedRequest request, ServerCallContext context)
    {
      if (!Guid.TryParse(request.CameraId, out _))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "camera_id must be a UUID"));
      bool changed;
      try
      {
        changed = await storage.SetCameraEffectiveArmedAsync(
          request.CameraId, request.Armed, context.CancellationToken);
      }
      catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
      {
        throw new RpcException(new Status(StatusCode.NotFound, "no such camera"));
      }

      if (changed) NotifyCameraStateChanged(request.CameraId);
      return new SetCamArmedResponse { Changed = changed };
    }

    public override async Task<ListDeviceSettingsResponse> ListDeviceSettings(
      ListDeviceSettingsRequest request, ServerCallContext context)
    {
      var response = new ListDeviceSettingsResponse();
      response.Settings.AddRange(
        await deviceStorage.ListAsync(request.CameraId, context.CancellationToken));
      return response;
    }

    public override async Task<ListDeviceSettingsResponse> ListDeviceSettingsForCameras(
      ListDeviceSettingsForCamerasRequest request, ServerCallContext context)
    {
      var response = new ListDeviceSettingsResponse();
      response.Settings.AddRange(
        await deviceStorage.ListManyAsync(request.CameraIds, context.CancellationToken));
      return response;
    }

    // The name is the part's identity and stays here. Its arming mode and its contact rule are a
    // logical object's settings and live in VmsMap.
    public override async Task<OperationStatus> SetDeviceSettings(
      SetDeviceSettingsRequest request, ServerCallContext context)
    {
      if (request.Settings is null)
        return new OperationStatus { Success = false, Message = "settings must not be empty" };

      var error = DeviceSettingsRules.Validate(request.Settings);
      if (error is not null)
        return new OperationStatus { Success = false, Message = error };

      await deviceStorage.SetAsync(request.Settings, context.CancellationToken);
      logger.LogInformation(
        "Device settings for camera '{CameraId}' part {Kind}/{Token} upserted",
        request.Settings.CameraId, request.Settings.Kind, request.Settings.Token);

      // After the commit: a subscriber that reacts at once must not read the old row back.
      await NotifyDeviceSettingsChangedAsync(request.Settings.CameraId, context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    private Task NotifyDeviceSettingsChangedAsync(string cameraId, CancellationToken ct) =>
      deviceSettingsNotifier.NotifyAsync(cameraId, ct);

    public override async Task<ListAlarmDefinitionsResponse> ListAlarmDefinitions(
      ListAlarmDefinitionsRequest request, ServerCallContext context)
    {
      var response = new ListAlarmDefinitionsResponse();
      response.Definitions.AddRange(await alarmDefinitions.ListAsync(context.CancellationToken));
      return response;
    }

    public override async Task<ListEventSubscriptionsResponse> ListEventSubscriptions(
      ListEventSubscriptionsRequest request, ServerCallContext context)
    {
      var response = new ListEventSubscriptionsResponse();
      response.Subscriptions.AddRange(
        await eventSubscriptions.ListAsync(context.CancellationToken));
      return response;
    }

    public override async Task<OperationStatus> UpsertEventSubscription(
      UpsertEventSubscriptionRequest request, ServerCallContext context)
    {
      if (request.Subscription is null)
        return new OperationStatus { Success = false, Message = "subscription must not be empty" };

      var (saved, error) = await eventSubscriptions.UpsertAsync(
        request.Subscription, context.CancellationToken);
      if (saved is null)
        return new OperationStatus { Success = false, Message = error };

      logger.LogInformation(
        "Event subscription '{Id}' ({Name}) saved as version {Version}",
        saved.Id, saved.Name, saved.Version);

      // After the commit: a subscriber that reacts at once must not read the old rows back.
      await NotifyEventSubscriptionsChangedAsync(context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    public override async Task<OperationStatus> RemoveEventSubscription(
      RemoveEventSubscriptionRequest request, ServerCallContext context)
    {
      var (removed, error) = await eventSubscriptions.RemoveAsync(
        request.Id, context.CancellationToken);
      if (error is not null)
        return new OperationStatus { Success = false, Message = error };
      if (!removed)
        return new OperationStatus { Success = false, Message = "no such subscription" };

      logger.LogInformation("Event subscription '{Id}' removed", request.Id);
      await NotifyEventSubscriptionsChangedAsync(context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    private async Task NotifyEventSubscriptionsChangedAsync(CancellationToken ct)
    {
      // Two independent paths, so one failing does not take the other down with it: the key is what
      // every reader compares against, the message only makes the reload immediate.
      try
      {
        await daprClient.SaveStateAsync(
          busSettings.StateStoreName, SubscriptionsVersionKey, Guid.NewGuid().ToString("N"),
          cancellationToken: ct);
      }
      catch (Exception ex)
      {
        // The row is saved and the message still goes out; without the key its delivery is all a
        // reader has, and one that misses it waits for its own TTL.
        logger.LogWarning(ex,
          "Writing {Key} failed — readers depend on the message alone", SubscriptionsVersionKey);
      }

      try
      {
        await daprClient.PublishEventAsync(
          busSettings.PubSubName, EventSubscriptionsChangedTopic, string.Empty, ct);
      }
      catch (Exception ex)
      {
        // If the key was written, a lost message costs a reader no staleness at all.
        logger.LogWarning(ex,
          "event-subscriptions-changed publish failed — readers fall back to the version key");
      }
    }

    public override async Task<ListAnalyticsWatchesResponse> ListAnalyticsWatches(
      ListAnalyticsWatchesRequest request, ServerCallContext context)
    {
      var cameraId = request.HasCameraId ? request.CameraId : null;
      var serverId = request.HasServerId ? request.ServerId : null;
      var watches = await storage.ListAnalyticsWatchesAsync(cameraId, serverId, context.CancellationToken);
      var response = new ListAnalyticsWatchesResponse();
      response.Watches.AddRange(watches);
      return response;
    }

    public override async Task<OperationStatus> UpsertAnalyticsWatch(
      UpsertAnalyticsWatchRequest request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.Watch?.CameraId))
        return new OperationStatus { Success = false, Message = "camera_id must not be empty" };

      var result = await storage.UpsertAnalyticsWatchAsync(request.Watch, context.CancellationToken);
      logger.LogInformation("Analytics watch for camera '{CameraId}' upserted", result.CameraId);
      NotifyAnalyticsWatchChanged(result.CameraId);
      return new OperationStatus { Success = true };
    }

    public override async Task<OperationStatus> RemoveAnalyticsWatch(
      RemoveAnalyticsWatchRequest request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.CameraId))
        return new OperationStatus { Success = false, Message = "camera_id must not be empty" };

      var removed = await storage.RemoveAnalyticsWatchAsync(request.CameraId, context.CancellationToken);
      if (removed)
      {
        logger.LogInformation("Analytics watch for camera '{CameraId}' removed", request.CameraId);
        NotifyAnalyticsWatchChanged(request.CameraId);
      }
      return new OperationStatus { Success = removed };
    }

    public override async Task<CameraAnalyticsSourcesResponse> GetCameraAnalyticsSources(
      CameraAnalyticsSourcesRequest request, ServerCallContext context)
    {
      var sources = await storage.GetCameraAnalyticsSourcesAsync(request.CameraIds, context.CancellationToken);
      var response = new CameraAnalyticsSourcesResponse();
      response.Cameras.AddRange(sources);
      return response;
    }

    public override async Task<GetPtzCalibrationResponse> GetPtzCalibration(
      GetPtzCalibrationRequest request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.CameraId))
        return new GetPtzCalibrationResponse();

      var calibration = await storage.GetPtzCalibrationAsync(request.CameraId, context.CancellationToken);
      if (calibration is null)
        return new GetPtzCalibrationResponse();

      return new GetPtzCalibrationResponse { Found = true, Calibration = calibration };
    }

    public override async Task<OperationStatus> UpsertPtzCalibration(
      UpsertPtzCalibrationRequest request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.Calibration?.CameraId))
        return new OperationStatus { Success = false, Message = "camera_id must not be empty" };

      var result = await storage.UpsertPtzCalibrationAsync(request.Calibration, context.CancellationToken);
      logger.LogInformation("PTZ calibration for camera '{CameraId}' upserted", result.CameraId);
      await AnnounceCameraConfigAsync(result.CameraId, context.CancellationToken);
      return new OperationStatus { Success = true };
    }

    public override async Task<OperationStatus> RemovePtzCalibration(
      RemovePtzCalibrationRequest request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.CameraId))
        return new OperationStatus { Success = false, Message = "camera_id must not be empty" };

      var removed = await storage.RemovePtzCalibrationAsync(request.CameraId, context.CancellationToken);
      if (removed)
      {
        logger.LogInformation("PTZ calibration for camera '{CameraId}' removed", request.CameraId);
        await AnnounceCameraConfigAsync(request.CameraId, context.CancellationToken);
      }
      return new OperationStatus { Success = removed };
    }

    // ── Self-guidance policy ──────────────────────────────────────────────────

    public override async Task<GetPtzTrackingPolicyResponse> GetPtzTrackingPolicy(
      GetPtzTrackingPolicyRequest request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.CameraId))
        return new GetPtzTrackingPolicyResponse();

      var policy = await storage.GetPtzTrackingPolicyAsync(request.CameraId, context.CancellationToken);
      if (policy is null)
        return new GetPtzTrackingPolicyResponse();

      return new GetPtzTrackingPolicyResponse { Found = true, Policy = policy };
    }

    public override Task<OperationStatus> UpsertPtzTrackingPolicy(
      UpsertPtzTrackingPolicyRequest request, ServerCallContext context) =>
      cameraConfig.ConfigurePtzTrackingAsync(request.Policy, context.CancellationToken);

    public override async Task<ListPtzTrackingPoliciesResponse> ListPtzTrackingPolicies(
      Google.Protobuf.WellKnownTypes.Empty request, ServerCallContext context)
    {
      var response = new ListPtzTrackingPoliciesResponse();
      response.Policies.AddRange(
        await storage.ListPtzTrackingPoliciesAsync(context.CancellationToken));
      return response;
    }

    // ── Master/slave binding ──────────────────────────────────────────────────

    public override async Task<GetPtzSlaveBindingResponse> GetPtzSlaveBinding(
      GetPtzSlaveBindingRequest request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.SlaveCameraId))
        return new GetPtzSlaveBindingResponse();

      var binding = await storage.GetPtzSlaveBindingAsync(
        request.SlaveCameraId, context.CancellationToken);
      if (binding is null)
        return new GetPtzSlaveBindingResponse();

      return new GetPtzSlaveBindingResponse { Found = true, Binding = binding };
    }

    public override Task<OperationStatus> UpsertPtzSlaveBinding(
      UpsertPtzSlaveBindingRequest request, ServerCallContext context) =>
      cameraConfig.ConfigurePtzSlaveBindingAsync(request.Binding, context.CancellationToken);

    public override Task<OperationStatus> RemovePtzSlaveBinding(
      RemovePtzSlaveBindingRequest request, ServerCallContext context) =>
      cameraConfig.RemovePtzSlaveBindingAsync(request.SlaveCameraId, context.CancellationToken);

    public override async Task<ListPtzSlaveBindingsResponse> ListPtzSlaveBindings(
      Google.Protobuf.WellKnownTypes.Empty request, ServerCallContext context)
    {
      var response = new ListPtzSlaveBindingsResponse();
      response.Bindings.AddRange(
        await storage.ListPtzSlaveBindingsAsync(context.CancellationToken));
      return response;
    }

    // ── Device integrations ────────────────────────────────────────────────────

    public override Task<OperationStatus> RegisterIntegration(
      RegisterIntegrationRequest request, ServerCallContext context) =>
      integrations.RegisterAsync(
        request, IntegrationCaller.FromContext(context), context.CancellationToken);

    public override Task<OperationStatus> Heartbeat(
      IntegrationHeartbeat request, ServerCallContext context) =>
      integrations.HeartbeatAsync(
        request, IntegrationCaller.FromContext(context), context.CancellationToken);

    public override Task<OperationStatus> ReportIntegrationObservation(
      ReportIntegrationObservationRequest request, ServerCallContext context)
    {
      if (_profile is { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "integration observations are recorded on the Site"));
      return integrations.ReportObservationAsync(
        request.ServerId, request.Observations, context.CancellationToken);
    }

    public override Task<ListIntegrationObservationsResponse> ListIntegrationObservations(
      ListIntegrationObservationsRequest request, ServerCallContext context) =>
      integrations.ListObservationsAsync(request.ServerId, context.CancellationToken);

    public override Task<IntegrationRoute> ResolveIntegrationRoute(
      IntegrationRouteRequest request, ServerCallContext context) =>
      integrations.ResolveRouteAsync(
        request.IntegrationId, request.DeviceId, context.CancellationToken);

    public override Task<ListDeviceKindsResponse> ListDeviceKinds(
      ListDeviceKindsRequest request, ServerCallContext context) =>
      integrations.ListKindsAsync(request.Integration, context.CancellationToken);

    public override Task<ListIntegrationsResponse> ListIntegrations(
      ListIntegrationsRequest request, ServerCallContext context) =>
      integrations.ListIntegrationsAsync(context.CancellationToken);

    public override Task<ListIntegrationInstancesResponse> ListIntegrationInstances(
      ListIntegrationInstancesRequest request, ServerCallContext context) =>
      integrations.ListIntegrationInstancesAsync(
        request.IntegrationId, context.CancellationToken);

    public override Task<IntegrationInstance> CreateIntegrationInstance(
      CreateIntegrationInstanceRequest request, ServerCallContext context) =>
      integrations.CreateInstanceAsync(request, context.CancellationToken);

    public override Task<IntegrationInstance> UpdateIntegrationInstance(
      UpdateIntegrationInstanceRequest request, ServerCallContext context) =>
      integrations.UpdateInstanceAsync(request, context.CancellationToken);

    public override Task<IntegrationInstance> SetIntegrationInstanceDesiredState(
      SetIntegrationInstanceDesiredStateRequest request, ServerCallContext context) =>
      integrations.SetDesiredStateAsync(request, context.CancellationToken);

    public override Task<OperationStatus> DeleteIntegrationInstance(
      DeleteIntegrationInstanceRequest request, ServerCallContext context) =>
      integrations.DeleteInstanceAsync(request, context.CancellationToken);

    public override Task<GetIntegrationInstanceConfigResponse> GetIntegrationInstanceConfig(
      GetIntegrationInstanceConfigRequest request, ServerCallContext context) =>
      integrations.GetInstanceConfigAsync(
        request.AppId, IntegrationCaller.FromContext(context), context.CancellationToken);

    public override Task<ListDevicesResponse> ListDevices(
      ListDevicesRequest request, ServerCallContext context) =>
      devices.ListAsync(request, context.CancellationToken);

    public override Task<GetDeviceResponse> GetDevice(
      GetDeviceRequest request, ServerCallContext context) =>
      devices.GetAsync(request.Id, context.CancellationToken);

    public override Task<CreateDeviceResponse> CreateDevice(
      CreateDeviceRequest request, ServerCallContext context) =>
      devices.CreateAsync(request, context.CancellationToken);

    public override Task<UpdateDeviceResponse> UpdateDevice(
      UpdateDeviceRequest request, ServerCallContext context) =>
      devices.UpdateAsync(request, context.CancellationToken);

    public override Task<OperationStatus> SetDeviceEnabled(
      SetDeviceEnabledRequest request, ServerCallContext context) =>
      devices.SetEnabledAsync(request.Id, request.Enabled, context.CancellationToken);

    public override Task<OperationStatus> TrashDevice(
      TrashDeviceRequest request, ServerCallContext context) =>
      devices.TrashAsync(request.Id, context.CancellationToken);

    public override Task<OperationStatus> RestoreDevice(
      RestoreDeviceRequest request, ServerCallContext context) =>
      devices.RestoreAsync(request.Id, context.CancellationToken);

    public override Task<ListTrashedDevicesResponse> ListTrashedDevices(
      ListTrashedDevicesRequest request, ServerCallContext context) =>
      devices.ListTrashedAsync(request, context.CancellationToken);

    public override Task<OperationStatus> BeginDevicePurge(
      BeginDevicePurgeRequest request, ServerCallContext context) =>
      devices.BeginPurgeAsync(request.Id, context.CancellationToken);

    public override Task<ListDevicesPendingPurgeResponse> ListDevicesPendingPurge(
      ListDevicesPendingPurgeRequest request, ServerCallContext context) =>
      devices.ListPendingPurgeAsync(context.CancellationToken);

    public override Task<OperationStatus> CompleteDevicePurge(
      CompleteDevicePurgeRequest request, ServerCallContext context) =>
      devices.CompletePurgeAsync(request, context.CancellationToken);

    public override async Task<OperationStatus> ConfirmDevicePurgeCarrier(
      ConfirmDevicePurgeCarrierRequest request, ServerCallContext context)
    {
      if (_profile is { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition,
          "carrier dispositions are recorded on the Site's VmsCfg"));
      if (_devicePurges is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "device purge barrier storage is not configured on this VmsCfg"));
      return await _devicePurges.ConfirmCarrierAsync(
        request.DeviceId, request.ServerId, request.Disposition, request.ConfirmedBy,
        context.CancellationToken);
    }

    public override async Task<DevicePurgeBarrierList> ListDevicePurgeBarriers(
      Empty request, ServerCallContext context)
    {
      if (_profile is not { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition,
          "device purge barriers are read by a Node's local VmsCfg"));
      if (_nodeDevicePurges is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition,
          "node device purge storage is not configured on this VmsCfg"));
      var barriers = await _nodeDevicePurges.ListAsync(null, context.CancellationToken);
      var response = new DevicePurgeBarrierList();
      response.Barriers.AddRange(barriers.Select(ToProto));
      return response;
    }

    public override async Task<OperationStatus> ReportDevicePurgeStop(
      ReportDevicePurgeStopRequest request, ServerCallContext context)
    {
      if (_profile is not { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition,
          "device purge stops are accepted only by a Node's local VmsCfg"));
      if (_nodeDevicePurges is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition,
          "node device purge storage is not configured on this VmsCfg"));
      return await _nodeDevicePurges.ReportAsync(
        request.ServerId, request.DeviceId, request.ExecutorId, request.Error,
        context.CancellationToken);
    }

    public override async Task<LinkMembershipState> GetLinkMembership(
      GetLinkMembershipRequest request, ServerCallContext context)
    {
      var record = await RequireLinkMembership().GetAsync(
        request.MemberId, context.CancellationToken);
      if (record is null)
        return new LinkMembershipState { Found = false };
      return new LinkMembershipState
      {
        Found = true,
        AuthorityId = record.AuthorityId,
        MemberId = record.MemberId,
        MembershipId = record.MembershipId,
        LinkId = record.LinkId,
        Active = record.Active,
        AcceptedSessionNumber = record.AcceptedSessionNumber,
        LiveSessionNumber = record.LiveSessionNumber,
      };
    }

    public override async Task<OperationStatus> MarkLinkSessionLive(
      MarkLinkSessionLiveRequest request, ServerCallContext context) =>
      await RequireLinkMembership().MarkLiveAsync(
        request.MemberId, request.MembershipId, request.SessionNumber, context.CancellationToken);

    public override async Task<OperationStatus> ClearLinkSessionLive(
      ClearLinkSessionLiveRequest request, ServerCallContext context) =>
      await RequireLinkMembership().ClearLiveAsync(
        request.MemberId, request.MembershipId, request.SessionNumber, context.CancellationToken);

    public override async Task<ListLinkMembershipsResponse> ListLinkMemberships(
      ListLinkMembershipsRequest request, ServerCallContext context)
    {
      var rows = await RequireLinkMembership().ListReservedAsync(context.CancellationToken);
      var response = new ListLinkMembershipsResponse();
      foreach (var row in rows)
      {
        response.Memberships.Add(new LinkMembershipListEntry
        {
          AuthorityId = row.AuthorityId,
          MemberId = row.MemberId,
          MembershipId = row.MembershipId,
          LinkId = row.LinkId,
          Active = row.Active,
          LastReservedSessionNumber = row.LastReservedSessionNumber,
        });
      }
      return response;
    }

    public override async Task<Vms.Cfg.LinkSessionReservation> ReserveLinkSession(
      LinkSessionReservationRequest request, ServerCallContext context)
    {
      var reservation = await RequireLinkMembership().ReserveSessionNumberAsync(
        request.AuthorityId,
        request.MemberId,
        request.MembershipId,
        request.LinkId,
        context.CancellationToken);
      return new Vms.Cfg.LinkSessionReservation
      {
        Success = reservation.Success,
        Message = reservation.Message,
        SessionNumber = reservation.SessionNumber,
      };
    }

    public override async Task<OperationStatus> RecordLinkSession(
      RecordLinkSessionRequest request, ServerCallContext context) =>
      await RequireLinkMembership().RecordSessionNumberAsync(
        request.AuthorityId,
        request.MemberId,
        request.MembershipId,
        request.LinkId,
        request.SessionNumber,
        context.CancellationToken);

    public override async Task<NodeConfigGeneration> GetNodeConfigGeneration(
      NodeConfigGenerationRequest request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.ServerId))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "server_id is required"));
      if (_nodeGenerations is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node config generation storage is not configured on this VmsCfg"));
      var generation = await _nodeGenerations.GetGenerationAsync(
        request.ServerId, context.CancellationToken);
      return new NodeConfigGeneration
      {
        ServerId = request.ServerId.Trim(),
        Generation = generation,
      };
    }

    public override async Task<OperationStatus> ReportNodeConfigConsumer(
      ReportNodeConfigConsumerRequest request, ServerCallContext context)
    {
      if (_profile is not { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "consumer confirmations are accepted only by a Node's local VmsCfg"));
      if (_nodeConsumers is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node config consumer storage is not configured on this VmsCfg"));
      return await _nodeConsumers.ReportAsync(
        request.ServerId, request.ConsumerId, request.Generation, request.Error,
        context.CancellationToken);
    }

    public override async Task<Vms.Cfg.NodeConfigApplyState> GetNodeConfigApplyState(
      Empty request, ServerCallContext context)
    {
      if (_nodeApply is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node config apply service is not configured on this VmsCfg"));
      if (_nodeConsumers is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node config consumer storage is not configured on this VmsCfg"));
      var state = await _nodeApply.InspectAsync(context.CancellationToken);
      var consumers = await _nodeConsumers.GetAsync(context.CancellationToken);
      var response = new Vms.Cfg.NodeConfigApplyState
      {
        Status = state.Status,
        Detail = state.Detail,
        ServerId = state.ActiveServerId ?? string.Empty,
        Generation = state.ActiveGeneration is > 0 ? (ulong)state.ActiveGeneration.Value : 0,
        Sha256 = state.ActiveSha256 ?? string.Empty,
      };
      if (state.AppliedAt is { } appliedAt)
        response.AppliedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(appliedAt, DateTimeKind.Utc));
      response.Consumers.AddRange(consumers.Select(ToProto));
      if (_nodeAssignments is not null)
      {
        var stops = await _nodeAssignments.ListAsync(state.ActiveServerId, context.CancellationToken);
        response.AssignmentStops.AddRange(stops.Select(ToProto));
      }
      if (_nodeDevicePurges is not null)
      {
        var purges = await _nodeDevicePurges.ListAsync(state.ActiveServerId, context.CancellationToken);
        response.DevicePurges.AddRange(purges.Select(ToProto));
      }
      return response;
    }

    public override async Task<OperationStatus> ReportNodeConfigStatus(
      ReportNodeConfigStatusRequest request, ServerCallContext context)
    {
      if (_profile is { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node configuration observations are recorded on the Site"));
      if (_nodeReports is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node config report storage is not configured on this VmsCfg"));
      var consumers = request.Consumers
        .Select(c => (c.ConsumerId, c.Generation, c.Error))
        .ToList();
      var response = await _nodeReports.ReportAsync(
        request.ServerId, request.Status, request.Detail, request.AppliedGeneration, consumers,
        context.CancellationToken, request.AppliedAt?.ToDateTime());
      if (response.Success && _cameraMoves is not null && request.AssignmentStops.Count > 0)
      {
        var stops = request.AssignmentStops.Select(s => new CameraAssignmentStopReport(
          Guid.TryParse(s.MoveId, out var moveId) ? moveId : Guid.Empty,
          s.CameraId,
          s.AssignmentRevision > long.MaxValue ? 0 : (long)s.AssignmentRevision,
          s.Complete,
          s.Executors.Select(e => new CameraAssignmentExecutorStopReport(
            e.ExecutorId, e.Error, e.UpdatedAt?.ToDateTime())).ToList())).ToList();
        await _cameraMoves.RecordNodeReportAsync(
          request.ServerId, stops, context.CancellationToken);
      }
      if (response.Success && _devicePurges is not null && request.DevicePurges.Count > 0)
      {
        var reports = request.DevicePurges
          .SelectMany(b => b.Executors.Select(e => new DevicePurgeStopReport(
            b.DeviceId, e.ExecutorId, e.Error)))
          .ToList();
        try
        {
          await _devicePurges.RecordNodeReportsAsync(
            request.ServerId, reports, context.CancellationToken);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          // The heartbeat repeats the whole snapshot; a failed store is retried by the next one.
          logger.LogWarning(
            ex, "Recording device purge stop confirmations for '{ServerId}' failed",
            request.ServerId);
        }
      }
      return response;
    }

    public override async Task<CameraMoveOperation> BeginCameraMove(
      BeginCameraMoveRequest request, ServerCallContext context)
    {
      if (_profile is { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "camera moves are owned by the Site's VmsCfg"));
      if (_profile is not { NewSiteProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition,
          "camera moves require the Site profile; the shared-configuration contour moves a " +
          "camera through UpdateDevice"));
      var service = RequireCameraMoves();
      try
      {
        return ToProto(await service.BeginAsync(
          request.CameraId, request.ToServerId, request.StorageIds, context.CancellationToken));
      }
      catch (KeyNotFoundException ex)
      {
        throw new RpcException(new Status(StatusCode.NotFound, ex.Message));
      }
      catch (InvalidOperationException ex)
      {
        throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
      }
    }

    public override async Task<GetCameraMoveResponse> GetCameraMove(
      GetCameraMoveRequest request, ServerCallContext context)
    {
      if (_profile is { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "camera moves are owned by the Site's VmsCfg"));
      var service = RequireCameraMoves();
      Guid? moveId = null;
      if (!string.IsNullOrWhiteSpace(request.MoveId))
      {
        if (!Guid.TryParse(request.MoveId, out var parsed))
          throw new RpcException(new Status(StatusCode.InvalidArgument, "move_id must be a UUID"));
        moveId = parsed;
      }
      if (moveId is null && string.IsNullOrWhiteSpace(request.CameraId))
        throw new RpcException(new Status(
          StatusCode.InvalidArgument, "move_id or camera_id is required"));
      var snapshot = await service.GetAsync(
        moveId, request.CameraId, context.CancellationToken);
      var response = new GetCameraMoveResponse { Found = snapshot is not null };
      if (snapshot is not null)
        response.Move = ToProto(snapshot);
      return response;
    }

    public override async Task<CameraMoveOperation> CancelCameraMove(
      CancelCameraMoveRequest request, ServerCallContext context)
    {
      if (_profile is { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "camera moves are owned by the Site's VmsCfg"));
      var service = RequireCameraMoves();
      if (!Guid.TryParse(request.MoveId, out var moveId))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "move_id must be a UUID"));
      try
      {
        return ToProto(await service.CancelAsync(moveId, context.CancellationToken));
      }
      catch (KeyNotFoundException ex)
      {
        throw new RpcException(new Status(StatusCode.NotFound, ex.Message));
      }
      catch (InvalidOperationException ex)
      {
        throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
      }
    }

    public override async Task<CameraAssignmentStopList> ListCameraAssignmentStops(
      Empty request, ServerCallContext context)
    {
      if (_profile is not { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "camera assignment stops are read by a Node's local VmsCfg"));
      if (_nodeAssignments is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node camera assignment storage is not configured on this VmsCfg"));
      var stops = await _nodeAssignments.ListAsync(null, context.CancellationToken);
      var response = new CameraAssignmentStopList();
      response.Stops.AddRange(stops.Select(ToProto));
      return response;
    }

    public override async Task<CameraAssignmentTailList> ListCameraAssignmentTails(
      Empty request, ServerCallContext context)
    {
      if (_profile is not { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "camera assignment tails are read by a Node's local VmsCfg"));
      if (_nodeAssignments is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node camera assignment storage is not configured on this VmsCfg"));
      var tails = await _nodeAssignments.ListTailsAsync(null, context.CancellationToken);
      var response = new CameraAssignmentTailList();
      foreach (var tail in tails)
      {
        response.Tails.Add(new CameraAssignmentTailState
        {
          CameraId = tail.CameraId.ToString("D"),
          AssignmentRevision = tail.AssignmentRevision > 0 ? (ulong)tail.AssignmentRevision : 0,
        });
      }
      return response;
    }

    public override async Task<OperationStatus> ReportCameraAssignmentStop(
      ReportCameraAssignmentStopRequest request, ServerCallContext context)
    {
      if (_profile is not { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "camera assignment stops are accepted only by a Node's local VmsCfg"));
      if (_nodeAssignments is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node camera assignment storage is not configured on this VmsCfg"));
      if (!Guid.TryParse(request.MoveId, out var moveId))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "move_id must be a UUID"));
      if (request.AssignmentRevision > long.MaxValue)
        throw new RpcException(new Status(StatusCode.InvalidArgument, "assignment_revision is out of range"));
      return await _nodeAssignments.ReportAsync(
        request.ServerId, moveId, request.CameraId, request.AssignmentRevision,
        request.ExecutorId, request.Error, context.CancellationToken);
    }

    public override async Task<OperationStatus> ReportCameraAssignmentTailDrained(
      ReportCameraAssignmentTailDrainedRequest request, ServerCallContext context)
    {
      if (_profile is not { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "camera assignment tails are confirmed only on a Node's local VmsCfg"));
      if (_nodeAssignments is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node camera assignment storage is not configured on this VmsCfg"));
      if (request.AssignmentRevision > long.MaxValue)
        throw new RpcException(new Status(StatusCode.InvalidArgument, "assignment_revision is out of range"));
      return await _nodeAssignments.ReportTailDrainedAsync(
        request.ServerId, request.CameraId, request.AssignmentRevision, context.CancellationToken);
    }

    public override async Task<CameraAssignmentFactAdmission> AdmitCameraAssignmentFact(
      CameraAssignmentFactRequest request, ServerCallContext context)
    {
      if (_profile is not { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "assignment fact admission is evaluated by a Node's local VmsCfg"));
      if (_nodeAssignments is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node camera assignment storage is not configured on this VmsCfg"));
      if (request.AssignmentRevision > long.MaxValue)
        return new CameraAssignmentFactAdmission { Allowed = false, Reason = "assignment_revision is out of range" };
      var (allowed, reason) = await _nodeAssignments.AdmitFactAsync(
        request.ServerId, request.CameraId, request.AssignmentRevision, request.IsFinal,
        context.CancellationToken);
      return new CameraAssignmentFactAdmission { Allowed = allowed, Reason = reason };
    }

    private CameraMoveService RequireCameraMoves() =>
      _cameraMoves ?? throw new RpcException(new Status(
        StatusCode.FailedPrecondition, "camera move service is not configured on this VmsCfg"));

    public override async Task<NodeConfigCommandAdmission> GetNodeConfigCommandAdmission(
      NodeConfigCommandAdmissionRequest request, ServerCallContext context)
    {
      if (_profile is not { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "command admission is evaluated by a Node's local VmsCfg"));
      if (_nodeConsumers is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node config consumer storage is not configured on this VmsCfg"));
      var admission = await _nodeConsumers.CheckCommandAsync(
        request.ServerId, request.RequiredGeneration, request.ConsumerIds,
        context.CancellationToken);
      return new NodeConfigCommandAdmission
      {
        Allowed = admission.Allowed,
        AppliedGeneration = admission.AppliedGeneration,
        BlockedBy = admission.BlockedBy,
        ConfirmedGeneration = admission.ConfirmedGeneration,
        Reason = admission.Reason,
      };
    }

    private static CameraAssignmentStopState ToProto(NodeCameraAssignmentStopView stop)
    {
      var state = new CameraAssignmentStopState
      {
        MoveId = stop.MoveId.ToString("D"),
        CameraId = stop.CameraId,
        AssignmentRevision = stop.AssignmentRevision > 0 ? (ulong)stop.AssignmentRevision : 0,
        ServerId = stop.ServerId,
        Complete = stop.Complete,
      };
      state.RequiredExecutors.AddRange(stop.RequiredExecutors);
      foreach (var executor in stop.Executors)
      {
        state.Executors.Add(new CameraAssignmentExecutorStopState
        {
          ExecutorId = executor.ExecutorId,
          Error = executor.Error,
          UpdatedAt = Timestamp.FromDateTime(
            DateTime.SpecifyKind(executor.UpdatedAt, DateTimeKind.Utc)),
        });
      }
      return state;
    }

    private static CameraMoveOperation ToProto(CameraMoveSnapshot move)
    {
      var response = new CameraMoveOperation
      {
        MoveId = move.MoveId.ToString("D"),
        CameraId = move.CameraId,
        FromServerId = move.FromServerId,
        ToServerId = move.ToServerId,
        AssignmentRevision = move.AssignmentRevision > 0 ? (ulong)move.AssignmentRevision : 0,
        Phase = move.Phase,
        Detail = move.Detail,
        CreatedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(move.CreatedAt, DateTimeKind.Utc)),
        UpdatedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(move.UpdatedAt, DateTimeKind.Utc)),
      };
      response.TargetStorageIds.AddRange(move.TargetStorageIds);
      response.RequiredExecutors.AddRange(move.RequiredExecutors);
      if (move.CompletedAt is { } completed)
        response.CompletedAt = Timestamp.FromDateTime(
          DateTime.SpecifyKind(completed, DateTimeKind.Utc));
      if (move.CancelledAt is { } cancelled)
        response.CancelledAt = Timestamp.FromDateTime(
          DateTime.SpecifyKind(cancelled, DateTimeKind.Utc));
      foreach (var confirmation in move.Confirmations)
      {
        response.Confirmations.Add(new CameraMoveStopConfirmation
        {
          ServerId = confirmation.ServerId,
          ExecutorId = confirmation.ExecutorId,
          AssignmentRevision = confirmation.AssignmentRevision > 0
            ? (ulong)confirmation.AssignmentRevision : 0,
          Error = confirmation.Error,
          UpdatedAt = Timestamp.FromDateTime(
            DateTime.SpecifyKind(confirmation.UpdatedAt, DateTimeKind.Utc)),
        });
      }
      return response;
    }

    private static NodeConfigConsumerStatus ToProto(NodeConfigConsumerConfirmation consumer) => new()
    {
      ConsumerId = consumer.ConsumerId,
      Generation = consumer.Generation,
      Error = consumer.Error,
      UpdatedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(consumer.UpdatedAt, DateTimeKind.Utc)),
    };

    private NodeConfigArtifactService RequireArtifacts() =>
      _artifacts ?? throw new RpcException(new Status(
        StatusCode.Unavailable, "node config artifact service is not configured in this process"));

    public override async Task<Vms.Cfg.NodeConfigArtifactDescriptor> PrepareNodeConfigArtifact(
      PrepareNodeConfigArtifactRequest request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.ServerId))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "server_id is required"));
      try
      {
        var descriptor = await RequireArtifacts().PrepareAsync(
          request.ServerId.Trim(), context.CancellationToken);
        return ToProto(descriptor);
      }
      catch (InvalidOperationException ex)
      {
        throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
      }
    }

    public override async Task FetchNodeConfigArtifact(
      FetchNodeConfigArtifactRequest request,
      IServerStreamWriter<NodeConfigArtifactChunk> responseStream,
      ServerCallContext context)
    {
      if (request.Generation > long.MaxValue)
        throw new RpcException(new Status(StatusCode.InvalidArgument, "generation is out of range"));
      NodeConfigArtifactDownload download;
      try
      {
        download = await RequireArtifacts().OpenDownloadAsync(
          request.AuthorityId, request.MembershipId, request.ServerId,
          (long)request.Generation, context.CancellationToken);
      }
      catch (KeyNotFoundException ex)
      {
        throw new RpcException(new Status(StatusCode.NotFound, ex.Message));
      }
      catch (InvalidOperationException ex)
      {
        throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
      }

      var data = download.Ciphertext;
      var total = (ulong)data.LongLength;
      var ct = context.CancellationToken;
      for (long offset = 0; offset < data.LongLength; offset += NodeConfigArtifactService.MaxChunkBytes)
      {
        ct.ThrowIfCancellationRequested();
        var count = (int)Math.Min(NodeConfigArtifactService.MaxChunkBytes, data.LongLength - offset);
        await responseStream.WriteAsync(new NodeConfigArtifactChunk
        {
          Data = Google.Protobuf.ByteString.CopyFrom(data, (int)offset, count),
          Offset = (ulong)offset,
          TotalLength = total,
        }, ct);
      }
    }

    public override async Task<NodeConfigApplyResult> ApplyNodeConfigArtifact(
      IAsyncStreamReader<ApplyNodeConfigArtifactRequest> requestStream, ServerCallContext context)
    {
      if (_profile is not { NodeProfile: true })
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node configuration is applied only by a Node's local VmsCfg"));
      NodeLocalApplyCallerGuard.Ensure(_localApplyCaller, context);
      if (_nodeApply is null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "node config apply service is not configured on this VmsCfg"));

      var ct = context.CancellationToken;
      if (!await requestStream.MoveNext(ct))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "node config apply stream is empty"));
      var first = requestStream.Current;
      if (first.BodyCase != ApplyNodeConfigArtifactRequest.BodyOneofCase.Header ||
          first.Header?.Artifact is null)
        throw new RpcException(new Status(
          StatusCode.InvalidArgument, "first node config apply frame must be the artifact header"));
      var header = first.Header;
      if (header.SessionNumber == 0 || header.SessionNumber > long.MaxValue)
        throw new RpcException(new Status(StatusCode.InvalidArgument, "link session number is out of range"));
      var descriptor = header.Artifact;
      if (descriptor.CiphertextLength == 0 ||
          descriptor.CiphertextLength > (ulong)NodeConfigApplyService.MaxArtifactCiphertextBytes ||
          descriptor.CiphertextLength > int.MaxValue)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "artifact ciphertext length is outside the local apply limit"));
      if (descriptor.Generation > long.MaxValue || descriptor.Length > long.MaxValue ||
          descriptor.SchemaVersion > int.MaxValue)
        throw new RpcException(new Status(StatusCode.InvalidArgument, "artifact descriptor is out of range"));

      var ciphertext = new byte[(int)descriptor.CiphertextLength];
      ulong received = 0;
      while (await requestStream.MoveNext(ct))
      {
        var message = requestStream.Current;
        if (message.BodyCase != ApplyNodeConfigArtifactRequest.BodyOneofCase.Chunk ||
            message.Chunk is null)
          throw new RpcException(new Status(
            StatusCode.InvalidArgument, "node config apply stream carries a chunk after the header only"));
        var chunk = message.Chunk;
        if (chunk.Data.IsEmpty || chunk.Data.Length > NodeConfigArtifactService.MaxChunkBytes)
          throw new RpcException(new Status(
            StatusCode.InvalidArgument,
            $"artifact chunk length {chunk.Data.Length} is outside 1..{NodeConfigArtifactService.MaxChunkBytes}"));
        if (chunk.Offset != received)
          throw new RpcException(new Status(
            StatusCode.InvalidArgument, $"artifact chunk offset {chunk.Offset} does not follow {received}"));
        if (chunk.TotalLength != descriptor.CiphertextLength)
          throw new RpcException(new Status(
            StatusCode.InvalidArgument, "artifact chunk total length does not match its descriptor"));
        if (received + (ulong)chunk.Data.Length > descriptor.CiphertextLength)
          throw new RpcException(new Status(
            StatusCode.InvalidArgument, "artifact stream exceeds its declared ciphertext length"));
        chunk.Data.Span.CopyTo(ciphertext.AsSpan((int)received, chunk.Data.Length));
        received += (ulong)chunk.Data.Length;
      }
      if (received != descriptor.CiphertextLength)
        throw new RpcException(new Status(
          StatusCode.InvalidArgument,
          $"artifact stream ended at {received} of {descriptor.CiphertextLength} bytes"));

      var info = new NodeConfigArtifactInfo(
        descriptor.AuthorityId, descriptor.MembershipId, descriptor.ServerId,
        (long)descriptor.Generation, (int)descriptor.SchemaVersion, (long)descriptor.Length,
        descriptor.Sha256, descriptor.WrappedKey.ToByteArray(), descriptor.Nonce.ToByteArray(),
        (long)descriptor.CiphertextLength);
      try
      {
        var report = await _nodeApply.ApplyAsync(
          new NodeConfigArtifactDownload(info, ciphertext), header.SessionNumber, ct);
        return new NodeConfigApplyResult
        {
          Outcome = report.Outcome switch
          {
            NodeConfigApplyOutcome.Applied => "applied",
            NodeConfigApplyOutcome.AlreadyApplied => "already_applied",
            NodeConfigApplyOutcome.Stale => "stale",
            _ => report.Outcome.ToString().ToLowerInvariant(),
          },
          ServerId = report.ServerId,
          Generation = report.Generation > 0 ? (ulong)report.Generation : 0,
          Sha256 = report.Sha256,
        };
      }
      catch (NodeConfigApplyRejectedException ex)
      {
        throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        logger.LogWarning(
          ex, "Applying node configuration artifact for '{ServerId}' failed", info.ServerId);
        throw new RpcException(new Status(StatusCode.Unavailable, "node configuration apply failed"));
      }
    }

    private static Vms.Cfg.NodeConfigArtifactDescriptor ToProto(NodeConfigArtifactInfo d) => new()
    {
      AuthorityId = d.AuthorityId,
      MembershipId = d.MembershipId,
      ServerId = d.ServerId,
      Generation = (ulong)d.Generation,
      SchemaVersion = (uint)d.SchemaVersion,
      Length = (ulong)d.Length,
      Sha256 = d.Sha256,
      WrappedKey = Google.Protobuf.ByteString.CopyFrom(d.WrappedKey),
      Nonce = Google.Protobuf.ByteString.CopyFrom(d.Nonce),
      CiphertextLength = (ulong)d.CiphertextLength,
    };

    private LinkMembershipStorage RequireLinkMembership() =>
      _linkMembership ?? throw new RpcException(new Status(
        StatusCode.FailedPrecondition, "link membership storage is not configured on this VmsCfg"));
    private static DevicePurgeExecutorStopState ToProto(NodeDevicePurgeExecutorStop stop) => new()
    {
      ExecutorId = stop.ExecutorId,
      Error = stop.Error,
      UpdatedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(stop.UpdatedAt, DateTimeKind.Utc)),
    };

    private static DevicePurgeBarrierState ToProto(NodeDevicePurgeBarrierView barrier)
    {
      var proto = new DevicePurgeBarrierState
      {
        DeviceId = barrier.DeviceId.ToString("D"),
        Kind = barrier.Kind,
        ServerId = barrier.ServerId,
        DeviceGeneration = barrier.DeviceGeneration,
        AssignmentRevision = barrier.AssignmentRevision > 0 ? (ulong)barrier.AssignmentRevision : 0,
      };
      proto.RequiredExecutors.AddRange(barrier.RequiredExecutors);
      proto.Executors.AddRange(barrier.Executors.Select(ToProto));
      return proto;
    }
  }
}
