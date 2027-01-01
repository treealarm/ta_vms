using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapr.Client;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsCfg.Tests;

/// <summary>
/// Plan 47d §2: a Node applies a verified, addressee-encrypted Site slice into its local ta_cfg in
/// one transaction, keeps immutable encrypted copies and the active generation, preserves runtime
/// and pending fields, and reports unprovisioned/corrupt instead of an empty success. Needs
/// PostgreSQL; runs when VMS_CFG_TEST_DSN is set.
/// </summary>
[Collection("VmsCfgPostgres")]
public sealed class NodeConfigApplyPostgresTests : IDisposable
{
  private const string StorageBaseEnv = "VMS_STORAGE_BASE_PATH";
  private const string MediaStorageDirectoryName = "media_storage";
  private const string FirstStorageDirectoryName = "storage-a";
  private const string SecondStorageDirectoryName = "storage-b";
  private const string OutsideDirectoryName = "outside";
  private const string ChangedCameraName = "changed";
  private const string DeepDirectoryName = "deep";
  private const string MissingRootMessagePart = "does not exist";
  private readonly string? _savedStorageBase;
  private const string AuthorityId = "authority-apply";
  private const string NodeId = "node-apply";
  private const string MembershipId = "membership-apply";
  private const string LinkId = "link-apply";
  private const string ContinuousProfileId = "00000000-0000-0000-0000-000000000001";
  private const string CameraKind = "camera";
  private const string OnvifIntegration = "onvif";
  private const string AdapterIntegration = "adapter_a";
  private const string AdapterAppId = "adapter-a-1";
  private const string LocalSingletonAppId = "vmssingleton";
  private const string CallerAppIdHeader = "dapr-caller-app-id";
  private const string LoopbackPeer = "ipv4:127.0.0.1:1";
  private const string RemotePeer = "ipv4:10.0.0.5:1";
  private const ulong SessionNumber = 1;
  private const string OnvifManifest = """
    {
      "integration": { "id": "onvif", "api_version": 1, "title_key": "integration.onvif" },
      "kinds": [{
        "kind": "camera",
        "title_key": "deviceKind.camera",
        "icon": "camera",
        "container": "server",
        "config_storage": "typed",
        "config_schema_version": 1,
        "connection_loss_state": "DISCONNECTED",
        "identity": { "rule": "caller" },
        "config": [],
        "features": ["video_stream"],
        "capabilities": [],
        "extensions": [],
        "states": [{ "code": "NO_VIDEO", "class": "warning" }],
        "object_types": [],
        "map": { "placeable": true, "children_placeable": false },
        "commands": []
      }]
    }
    """;
  private const string AdapterManifest = """
    {
      "integration": {
        "id": "adapter_a", "api_version": 1, "title_key": "integration.adapterA",
        "instance": { "config": [{ "name": "endpoint", "type": "string" }] }
      },
      "kinds": [{
        "kind": "sensor",
        "title_key": "deviceKind.sensor",
        "icon": "sensor",
        "container": "root",
        "config_storage": "generic",
        "config_schema_version": 1,
        "connection_loss_state": "OFFLINE",
        "identity": { "rule": "server" },
        "config": [],
        "features": [],
        "capabilities": [],
        "extensions": [],
        "states": [{ "code": "SENSOR_OPEN", "class": "warning" }],
        "object_types": [],
        "map": { "placeable": true, "children_placeable": false },
        "commands": []
      }]
    }
    """;

  public NodeConfigApplyPostgresTests()
  {
    _savedStorageBase = Environment.GetEnvironmentVariable(StorageBaseEnv);
    // Every temp storage root used by these tests is a child of the temp directory; per-test
    // cases that exercise the base boundary set their own narrower base explicitly.
    Environment.SetEnvironmentVariable(StorageBaseEnv, Path.GetTempPath());
  }

  public void Dispose() =>
    Environment.SetEnvironmentVariable(StorageBaseEnv, _savedStorageBase);

  [PostgresFact]
  public async Task Apply_materializes_the_site_slice_and_preserves_runtime_and_pending_fields()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);

    var first = await fixture.PrepareAsync();
    var report = await nodeFixture.ApplyAsync(first);
    Assert.Equal(NodeConfigApplyOutcome.Applied, report.Outcome);
    Assert.Equal(NodeId, report.ServerId);
    Assert.Equal(first.Descriptor.Generation, report.Generation);

    var state = await nodeFixture.InspectAsync();
    Assert.Equal(NodeConfigApplyStatuses.Applied, state.Status);
    Assert.Equal(NodeId, state.ActiveServerId);
    Assert.Equal(first.Descriptor.Generation, state.ActiveGeneration);
    Assert.Equal(first.Descriptor.Sha256, state.ActiveSha256);
    Assert.Equal(string.Empty, state.Detail);

    // The encrypted copy is what the Node received; plaintext secrets are not stored in it.
    var copy = await node.CopyAsync(first);
    Assert.Equal(first.Descriptor.AuthorityId, copy.AuthorityId);
    Assert.Equal(first.Descriptor.MembershipId, copy.MembershipId);
    Assert.Equal(first.Descriptor.Sha256, copy.Sha256);
    Assert.True(copy.Ciphertext.SequenceEqual(first.Ciphertext));
    Assert.False(Encoding.UTF8.GetString(copy.Ciphertext).Contains("camera-secret", StringComparison.Ordinal));
    Assert.Equal(0L, await node.CountAsync("SELECT count(*) FROM node_config_generation;"));

    // Declarative rows are materialized with local storage mapping and MediaMTX default.
    var nodeRow = await node.SingleRowAsync(
      "SELECT fs_id, onvif_id, logger_id, media_mtx_server_id::text, active FROM media_server_node WHERE server_id = $1;",
      NodeId);
    Assert.Equal(NodeId + "-fs", nodeRow[0]);
    Assert.Equal(NodeId + "-onvif", nodeRow[1]);
    Assert.Equal(NodeId + "-logger", nodeRow[2]);
    Assert.Equal(fixture.MediaMtxId, nodeRow[3]);
    Assert.Equal(true, nodeRow[4]);

    var storageRow = await node.SingleRowAsync(
      "SELECT root_path, reserved_bytes, owner_server_id, storage_id::text, local_storage_id::text FROM storage WHERE storage_id = $1::uuid;",
      fixture.LocalStorageId);
    Assert.Equal(root.Path, storageRow[0]);
    Assert.Equal(1_000L, storageRow[1]);
    Assert.Equal(NodeId, storageRow[2]);
    Assert.Equal(fixture.LocalStorageId, storageRow[3]);
    Assert.Equal(fixture.LocalStorageId, storageRow[4]);

    var cameraRow = await node.SingleRowAsync(
      "SELECT name, cred_user, cred_pass, server_id, onvif_ip, media_mtx_server_id::text FROM camera_setup WHERE camera_id = $1::uuid;",
      fixture.CameraId);
    Assert.Equal("entrance", cameraRow[0]);
    Assert.Equal("camera-user", cameraRow[1]);
    Assert.Equal("camera-secret", cameraRow[2]);
    Assert.Equal(NodeId, cameraRow[3]);
    Assert.Equal("10.0.0.11", cameraRow[4]);
    Assert.Null(cameraRow[5]);

    var streamRow = await node.SingleRowAsync(
      "SELECT recording_profile_id::text, override_profile_id::text, override_revision, alarm_override_until FROM camera_stream WHERE camera_id = $1::uuid AND stream_name = $2;",
      fixture.CameraId, "main");
    Assert.Equal(ContinuousProfileId, streamRow[0]);
    Assert.Equal(fixture.ManualProfileId, streamRow[1]);
    Assert.Equal(1L, streamRow[2]);
    Assert.Null(streamRow[3]);

    var storageAssignment = await node.ScalarAsync(
      "SELECT storage_id::text FROM camera_storage WHERE camera_id = $1::uuid;", fixture.CameraId);
    Assert.Equal(fixture.LocalStorageId, storageAssignment);

    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM camera_states WHERE camera_id = $1::uuid AND armed = true;", fixture.CameraId));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM onvif_alarm_filter WHERE camera_id = $1::uuid AND filter_text = 'RuleEngine/Motion';",
      fixture.CameraId));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM onvif_event_subscription WHERE camera_id = $1::uuid AND poll_timeout_seconds = 7;",
      fixture.CameraId));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM device_settings WHERE camera_id = $1::uuid AND token = 'in1' AND name = 'Door';",
      fixture.CameraId));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM analytics_watch WHERE camera_id = $1::uuid AND classes = 'person';",
      fixture.CameraId));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM ptz_slave_binding_point WHERE slave_camera_id = $1::uuid AND preset_name = 'Entrance';",
      fixture.CameraId));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM camera_schedule WHERE camera_id = $1::uuid AND schedule_id = $2::uuid;",
      fixture.CameraId, fixture.ScheduleId));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM recording_schedule WHERE id = $1::uuid AND timezone = 'Europe/Berlin';",
      fixture.ScheduleId));
    Assert.Equal(2L, await node.CountAsync(
      "SELECT count(*) FROM recording_schedule_window WHERE schedule_id = $1::uuid;", fixture.ScheduleId));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM integration_manifest WHERE integration_id = $1;", AdapterIntegration));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM integration_instance WHERE integration_id = $1 AND app_id = $2;",
      AdapterIntegration, AdapterAppId));
    Assert.Equal(NodeId, await node.ScalarAsync(
      "SELECT deployment_node FROM integration_instance_placement WHERE app_id = $1;", AdapterAppId));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM device d JOIN device_config c ON c.device_id = d.id WHERE d.integration = $1 AND c.config->>'zone' = 'north';",
      AdapterIntegration));
    var mtxRow = await node.SingleRowAsync(
      "SELECT publish_user, publish_pass, read_user, read_pass, server_id FROM media_mtx_server WHERE id = $1::uuid;",
      fixture.MediaMtxId);
    Assert.Equal("pub-user", mtxRow[0]);
    Assert.Equal("pub-secret", mtxRow[1]);
    Assert.Equal(string.Empty, mtxRow[2]);
    Assert.Equal(string.Empty, mtxRow[3]);
    Assert.Equal(NodeId, mtxRow[4]);

    // Local runtime and pending state that the next slice must not overwrite.
    var alarmDeadline = DateTime.UtcNow.AddMinutes(30);
    await node.ExecAsync("""
      UPDATE camera_stream SET alarm_override_until = $3
      WHERE camera_id = $1::uuid AND stream_name = $2;
      INSERT INTO camera_storage_assignment_pending (camera_id) VALUES ($1::uuid);
      INSERT INTO alarm_override_expiry_pending (camera_id) VALUES ($1::uuid);
      """, fixture.CameraId, "main", alarmDeadline);
    await node.ExecAsync("""
      UPDATE media_mtx_server SET read_user = 'local-reader', read_pass = 'local-read-secret' WHERE id = $1::uuid;
      UPDATE integration_instance SET version = '9.9.9', last_seen_at = '2026-01-02T03:04:05Z'
      WHERE integration_id = $2 AND app_id = $3;
      """, fixture.MediaMtxId, AdapterIntegration, AdapterAppId);
    var lastSeenBefore = await node.ScalarAsync(
      "SELECT last_seen_at FROM integration_instance WHERE app_id = $1;", AdapterAppId);

    await site.ExecAsync("UPDATE camera_setup SET name = 'renamed' WHERE camera_id = $1::uuid;", fixture.CameraId);
    await site.ExecAsync(
      "UPDATE camera_stream SET path = 'rtsp://10.0.0.11/renamed' WHERE camera_id = $1::uuid AND stream_name = $2;",
      fixture.CameraId, "main");
    var second = await fixture.PrepareAsync();
    Assert.True(second.Descriptor.Generation > first.Descriptor.Generation);
    var secondReport = await nodeFixture.ApplyAsync(second);
    Assert.Equal(NodeConfigApplyOutcome.Applied, secondReport.Outcome);

    Assert.Equal("renamed", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal("rtsp://10.0.0.11/renamed", await node.ScalarAsync(
      "SELECT path FROM camera_stream WHERE camera_id = $1::uuid AND stream_name = $2;",
      fixture.CameraId, "main"));
    Assert.NotNull(await node.ScalarAsync(
      "SELECT alarm_override_until FROM camera_stream WHERE camera_id = $1::uuid AND stream_name = $2;",
      fixture.CameraId, "main"));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM camera_storage_assignment_pending WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM alarm_override_expiry_pending WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal("local-reader", await node.ScalarAsync(
      "SELECT read_user FROM media_mtx_server WHERE id = $1::uuid;", fixture.MediaMtxId));
    Assert.Equal("local-read-secret", await node.ScalarAsync(
      "SELECT read_pass FROM media_mtx_server WHERE id = $1::uuid;", fixture.MediaMtxId));
    Assert.Equal("9.9.9", await node.ScalarAsync(
      "SELECT version FROM integration_instance WHERE app_id = $1;", AdapterAppId));
    var lastSeenAfter = await node.ScalarAsync(
      "SELECT last_seen_at FROM integration_instance WHERE app_id = $1;", AdapterAppId);
    Assert.Equal(lastSeenBefore, lastSeenAfter);

    // A newer manual override revision clears the local alarm lease; the Site alarm deadline is
    // independent and the pending rows stay.
    await site.ExecAsync("""
      UPDATE camera_stream SET override_profile_id = $3::uuid, override_revision = override_revision + 1
      WHERE camera_id = $1::uuid AND stream_name = $2;
      """, fixture.CameraId, "main", fixture.ManualProfileId);
    var third = await fixture.PrepareAsync();
    await nodeFixture.ApplyAsync(third);
    var streamAfterOverride = await node.SingleRowAsync(
      "SELECT override_profile_id::text, override_revision, alarm_override_until FROM camera_stream WHERE camera_id = $1::uuid AND stream_name = $2;",
      fixture.CameraId, "main");
    Assert.Equal(fixture.ManualProfileId, streamAfterOverride[0]);
    Assert.Equal(2L, streamAfterOverride[1]);
    Assert.Null(streamAfterOverride[2]);
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM camera_storage_assignment_pending WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM alarm_override_expiry_pending WHERE camera_id = $1::uuid;", fixture.CameraId));

    // Removing the camera from the full slice removes its declaration; the volume row stays.
    await site.ExecAsync("DELETE FROM device WHERE id = $1::uuid;", fixture.CameraId);
    var fourth = await fixture.PrepareAsync();
    Assert.DoesNotContain(fixture.CameraId, Encoding.UTF8.GetString(
      await DecryptPlaintextAsync(fourth, privateKey)));
    await nodeFixture.ApplyAsync(fourth);
    Assert.Equal(0L, await node.CountAsync(
      "SELECT count(*) FROM device WHERE id = $1::uuid;", fixture.CameraId));
    Assert.Equal(0L, await node.CountAsync(
      "SELECT count(*) FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM storage WHERE storage_id = $1::uuid;", fixture.LocalStorageId));
  }

  [PostgresFact]
  public async Task Verified_process_assignment_is_exported_protected_and_removed_when_corrupt()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);

    // A second administrator-defined instance (stopped) and a builtin projection placed on the
    // same node: only the defined definitions belong to the installer's process assignment.
    await site.ExecAsync("""
      INSERT INTO integration_instance (
        integration_id, app_id, display_name, config, desired_state, managed_by)
      VALUES ('adapter_a', 'adapter-a-2', 'Adapter A stopped', '{"endpoint":"secret-b"}'::jsonb,
              'stopped', 'defined');
      """);
    await site.ExecAsync(
      "INSERT INTO integration_instance_placement (app_id, deployment_node) VALUES ('adapter-a-2', $1);",
      NodeId);
    await site.ExecAsync("""
      INSERT INTO integration_instance (
        integration_id, app_id, display_name, desired_state, managed_by)
      VALUES ('onvif', 'onvif-node', 'Builtin projection', 'running', 'builtin');
      """);
    await site.ExecAsync(
      "INSERT INTO integration_instance_placement (app_id, deployment_node) VALUES ('onvif-node', $1);",
      NodeId);

    var exportPath = NodeConfigProcessExporter.PathForDataDirectory(root.Path);
    var exporter = new NodeConfigProcessExporter(
      node.Factory, exportPath, NullLogger<NodeConfigProcessExporter>.Instance);
    Directory.CreateDirectory(Path.GetDirectoryName(exportPath)!);
    await File.WriteAllTextAsync(exportPath, "stale");
    var service = nodeFixture.ApplyService(exporter);

    // An unprovisioned Node has no verified assignment: an old export is removed, not kept.
    var unprovisioned = await service.InspectAsync(CancellationToken.None);
    Assert.Equal(NodeConfigApplyStatuses.Unprovisioned, unprovisioned.Status);
    Assert.False(File.Exists(exportPath));

    var first = await fixture.PrepareAsync();
    var report = await service.ApplyAsync(first, CancellationToken.None);
    Assert.Equal(NodeConfigApplyOutcome.Applied, report.Outcome);
    Assert.True(File.Exists(exportPath));

    if (!OperatingSystem.IsWindows())
    {
      Assert.Equal(
        UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(exportPath));
      Assert.Equal(
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
        File.GetUnixFileMode(Path.GetDirectoryName(exportPath)!));
    }

    using (var document = JsonDocument.Parse(await File.ReadAllBytesAsync(exportPath)))
    {
      var rootElement = document.RootElement;
      Assert.Equal(
        ["formatVersion", "generation", "instances", "serverId", "sha256"],
        rootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
      Assert.Equal(NodeConfigProcessExporter.FormatVersion, rootElement.GetProperty("formatVersion").GetInt32());
      Assert.Equal(NodeId, rootElement.GetProperty("serverId").GetString());
      Assert.Equal(first.Descriptor.Generation, rootElement.GetProperty("generation").GetInt64());
      Assert.Equal(first.Descriptor.Sha256, rootElement.GetProperty("sha256").GetString());
      var instances = rootElement.GetProperty("instances").EnumerateArray().ToList();
      Assert.Equal(2, instances.Count);
      var definitions = instances.Select(i => new
      {
        IntegrationId = i.GetProperty("integrationId").GetString(),
        AppId = i.GetProperty("appId").GetString(),
        DesiredState = i.GetProperty("desiredState").GetString(),
        Keys = i.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray(),
      }).ToList();
      Assert.Equal(["adapter-a-1", "adapter-a-2"], definitions.Select(d => d.AppId));
      var runningDefinition = Assert.Single(definitions, d => d.AppId == AdapterAppId);
      Assert.Equal(AdapterIntegration, runningDefinition.IntegrationId);
      Assert.Equal("running", runningDefinition.DesiredState);
      var stoppedDefinition = Assert.Single(definitions, d => d.AppId == "adapter-a-2");
      Assert.Equal("stopped", stoppedDefinition.DesiredState);
      Assert.All(definitions, d =>
        Assert.Equal(["appId", "desiredState", "integrationId"], d.Keys));
    }
    var rawExport = await File.ReadAllTextAsync(exportPath);
    Assert.DoesNotContain("adapter-secret", rawExport, StringComparison.Ordinal);
    Assert.DoesNotContain("local-a", rawExport, StringComparison.Ordinal);
    Assert.DoesNotContain("image", rawExport, StringComparison.OrdinalIgnoreCase);
    Assert.DoesNotContain("command", rawExport, StringComparison.OrdinalIgnoreCase);

    // A rejected next artifact keeps the last verified assignment and its export intact.
    var rejected = WithCiphertext(first, bytes => bytes[0] ^= 0xFF);
    await Assert.ThrowsAsync<NodeConfigApplyRejectedException>(
      () => service.ApplyAsync(rejected, CancellationToken.None));
    using (var document = JsonDocument.Parse(await File.ReadAllBytesAsync(exportPath)))
      Assert.Equal(first.Descriptor.Sha256, document.RootElement.GetProperty("sha256").GetString());

    // When the active copy disappears, inspection marks the node corrupt and removes the export.
    await node.ExecAsync(
      "DELETE FROM node_config_copy WHERE server_id = $1 AND generation = $2;",
      NodeId, first.Descriptor.Generation);
    var corrupt = await service.InspectAsync(CancellationToken.None);
    Assert.Equal(NodeConfigApplyStatuses.Corrupt, corrupt.Status);
    Assert.False(File.Exists(exportPath));

    // A later verified generation restores the export from the new active copy.
    await site.ExecAsync(
      "INSERT INTO node_config_generation (server_id) VALUES ($1);", NodeId);
    var second = await fixture.PrepareAsync();
    Assert.True(second.Descriptor.Generation > first.Descriptor.Generation);
    var secondReport = await service.ApplyAsync(second, CancellationToken.None);
    Assert.Equal(NodeConfigApplyOutcome.Applied, secondReport.Outcome);
    using (var document = JsonDocument.Parse(await File.ReadAllBytesAsync(exportPath)))
    {
      Assert.Equal(second.Descriptor.Generation, document.RootElement.GetProperty("generation").GetInt64());
      Assert.Equal(second.Descriptor.Sha256, document.RootElement.GetProperty("sha256").GetString());
    }
  }

  [PostgresFact]
  public async Task Node_local_vmscfg_serves_the_applied_read_contract_without_fact_writes_changing_it()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);
    var artifact = await fixture.PrepareAsync();
    var applied = await nodeFixture.ApplyAsync(artifact);
    Assert.Equal(NodeConfigApplyOutcome.Applied, applied.Outcome);

    var savedPubSub = Environment.GetEnvironmentVariable("PUBSUB_NAME");
    var savedStateStore = Environment.GetEnvironmentVariable("DAPR_STATE_STORE_NAME");
    Environment.SetEnvironmentVariable("PUBSUB_NAME", "orderpubsub");
    Environment.SetEnvironmentVariable("DAPR_STATE_STORE_NAME", "statestore");
    try
    {
      var settings = new VmsCfgBusSettings("orderpubsub", "statestore");
      // No sidecar beside this test: the state-store reads fail fast and the reads still answer.
      var dapr = new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build();
      var scheduleDb = new ScheduleDb(node.Factory);
      var scheduleCache = new ScheduleCache(
        scheduleDb, dapr, NullLogger<ScheduleCache>.Instance);
      await scheduleCache.ReloadAsync(CancellationToken.None);
      var storage = new CameraStorage(
        node.Source, node.Factory, scheduleCache,
        new StreamStatsCache(dapr, NullLogger<StreamStatsCache>.Instance),
        NullLogger<CameraStorage>.Instance, DeploymentProfile.FromRole("node", null));
      var nodes = new NodeRegistry(node.Factory, storage, NullLogger<NodeRegistry>.Instance);
      var storageDb = new StorageDb(node.Factory);
      var integrations = new IntegrationRegistry(
        node.Source, node.Factory, NullLogger<IntegrationRegistry>.Instance,
        DeploymentProfile.FromRole("node", null));
      var registry = new DeviceRegistryStorage(node.Source, node.Factory);
      var cameraConfig = new CameraConfigService(
        storage, nodes, storageDb, node.Factory, null!, NullLogger<CameraConfigService>.Instance);
      var devices = new DeviceLifecycleService(
        registry, node.Factory, integrations,
        [
          new CameraLifecycleHandler(cameraConfig, storage),
          new ManifestDeviceLifecycleHandler(registry),
        ],
        null!, new NoPurgeNotifier(), NullLogger<DeviceLifecycleService>.Instance);
      var cfg = new CfgServiceImpl(
        storage, nodes,
        new CameraDeviceSettingsStorage(node.Factory),
        new AlarmDefinitionStorage(node.Factory),
        new EventSubscriptionStorage(node.Factory),
        scheduleDb, scheduleCache, dapr, settings,
        null!, null!, cameraConfig, null!, null!, integrations, devices,
        NullLogger<CfgServiceImpl>.Instance,
        statusReader: new MediaServerStatusReader(
          dapr, settings, NullLogger<MediaServerStatusReader>.Instance));
      var storageService = new StorageServiceImpl(
        storageDb, cameraConfig, dapr, NullLogger<StorageServiceImpl>.Instance);
      var context = TestServerCallContext.Default;

      // ListMediaServers: the node's own pair is what VmsFs/VmsOnvif/VmsAnalytics resolve.
      var mediaServers = await cfg.ListMediaServers(new ListMediaServersRequest(), context);
      var listedNode = Assert.Single(mediaServers.Servers);
      Assert.Equal(NodeId, listedNode.ServerId);
      Assert.Equal(NodeId + "-fs", listedNode.FsId);
      Assert.Equal(NodeId + "-onvif", listedNode.OnvifId);
      Assert.Equal(NodeId + "-logger", listedNode.LoggerId);
      Assert.Equal(fixture.MediaMtxId, listedNode.MediaMtxServerId);

      // ListDevices/GetDevice: video_srv enumerates its container and reads each camera setup.
      var listed = await cfg.ListDevices(new ListDevicesRequest
      {
        Kind = CameraKind,
        ContainerId = NodeId,
        OrderBy = "id",
        PageSize = 50,
      }, context);
      Assert.Equal(
        new[] { fixture.CameraId, fixture.CameraMasterId }.OrderBy(id => id, StringComparer.Ordinal),
        listed.Devices.Select(d => d.Id).OrderBy(id => id, StringComparer.Ordinal));
      Assert.All(listed.Devices, d =>
      {
        Assert.True(d.Enabled);
        Assert.Equal(NodeId, d.ContainerId);
        Assert.True(d.ConfigRevision > 0);
      });

      var device = await cfg.GetDevice(new GetDeviceRequest { Id = fixture.CameraId }, context);
      Assert.True(device.Found);
      Assert.Equal(fixture.CameraId, device.Device.Camera.CameraId);
      Assert.Equal("entrance", device.Device.Camera.Name);
      Assert.Equal(NodeId, device.Device.Camera.ServerId);
      Assert.Equal("camera-user", device.Device.Camera.Cred.User);
      Assert.Equal("camera-secret", device.Device.Camera.Cred.Pass);
      Assert.Equal(
        new[] { "alarm", "main" },
        device.Device.Camera.Streams.Select(s => s.StreamName).OrderBy(n => n, StringComparer.Ordinal));
      var mainStream = device.Device.Camera.Streams.Single(s => s.StreamName == "main");
      Assert.Equal(ContinuousProfileId, mainStream.RecordingProfile.Id);
      Assert.Equal(fixture.ManualProfileId, mainStream.OverrideProfile.Id);
      // The camera inherits the node's MediaMTX default without writing it back to the override.
      Assert.False(device.Device.Camera.HasMediaMtxServerId);
      Assert.Equal(fixture.MediaMtxId, device.Device.Camera.EffectiveMediaMtxServerId);
      Assert.Equal(new[] { fixture.ScheduleId }, device.Device.Camera.ScheduleIds);
      Assert.False((await cfg.GetDevice(
        new GetDeviceRequest { Id = Guid.NewGuid().ToString() }, context)).Found);

      // GetCamState/GetCamStates: the applied effective arming state.
      Assert.True((await cfg.GetCamState(
        new GetCamStateRequest { CameraId = fixture.CameraId }, context)).Armed);
      var states = await cfg.GetCamStates(new GetCamStatesRequest
      {
        CameraIds = { fixture.CameraId, fixture.CameraMasterId },
      }, context);
      Assert.True(states.States.Single(s => s.CameraId == fixture.CameraId).Armed);
      // Every camera carries its effective flag; the one the map never armed reads false.
      Assert.False(states.States.Single(s => s.CameraId == fixture.CameraMasterId).Armed);

      // StorageService: the node's local row and its camera assignment.
      var storages = await storageService.ListStorages(new ListStoragesRequest(), context);
      var storageRow = Assert.Single(storages.Storages);
      Assert.Equal(fixture.LocalStorageId, storageRow.StorageId);
      Assert.Equal(root.Path, storageRow.RootPath);
      Assert.Equal(1_000UL, storageRow.ReservedBytes);
      Assert.Equal(NodeId, storageRow.OwnerServerId);
      var assignments = await storageService.GetCameraStorages(
        new CameraStoragesRequest { CameraId = fixture.CameraId }, context);
      var assignment = Assert.Single(assignments.Assignments);
      Assert.Equal(fixture.LocalStorageId, assignment.StorageId);

      // Recording schedules: definitions with their timezone and windows, and the ticker state.
      var schedules = await cfg.ListRecordingSchedules(
        new ListRecordingSchedulesRequest(), context);
      var schedule = Assert.Single(schedules.Schedules);
      Assert.Equal(fixture.ScheduleId, schedule.Id);
      Assert.Equal("night", schedule.Name);
      Assert.Equal("Europe/Berlin", schedule.Timezone);
      Assert.Equal(2, schedule.Windows.Count);
      var scheduleState = await cfg.GetRecordingScheduleState(new Empty(), context);
      Assert.Contains(fixture.CameraId, scheduleState.ScheduledCameraIds);

      // A stream with the base profile off is the one an alarm can switch to continuous.
      await node.ExecAsync("""
        UPDATE camera_stream SET recording_profile_id = '00000000-0000-0000-0000-000000000003'::uuid
        WHERE camera_id = $1::uuid AND stream_name = 'alarm';
        """, fixture.CameraId);
      // Fact writes that are allowed on a Node touch only runtime/observation columns; the
      // declarative slice stays byte-for-byte as it was.
      var declarationBefore = await DeclarationFingerprintAsync(node, fixture.CameraId);
      var until = DateTime.UtcNow.AddMinutes(10);
      var outcome = await storage.ActivateAlarmOverrideAsync(
        fixture.CameraId, "alarm", until, CancellationToken.None);
      Assert.True(outcome.Started);
      var streamRow = await node.SingleRowAsync("""
        SELECT alarm_override_until, override_profile_id::text, override_revision, recording_profile_id::text
        FROM camera_stream WHERE camera_id = $1::uuid AND stream_name = 'alarm';
        """, fixture.CameraId);
      Assert.NotNull(streamRow[0]);
      Assert.Null(streamRow[1]);
      Assert.Equal(0L, streamRow[2]);
      Assert.Equal("00000000-0000-0000-0000-000000000003", streamRow[3]);
      Assert.Equal(declarationBefore, await DeclarationFingerprintAsync(node, fixture.CameraId));

      var registryRow = nodeFixture.LocalRegistry();
      // Registration only records version/last_seen_at of an instance placed on this node.
      var manifest = await node.ScalarAsync(
        "SELECT manifest::text FROM integration_manifest WHERE integration_id = $1;", AdapterIntegration);
      var reportedVersionBefore = await node.ScalarAsync(
        "SELECT version FROM integration_instance WHERE app_id = $1;", AdapterAppId);
      await registryRow.RegisterAsync(new RegisterIntegrationRequest
      {
        IntegrationId = AdapterIntegration,
        AppId = AdapterAppId,
        ApiVersion = 1,
        Version = "2.0.0",
        ManifestJson = manifest!.ToString(),
      }, AdapterAppId, CancellationToken.None);
      Assert.Equal("2.0.0", await node.ScalarAsync(
        "SELECT version FROM integration_instance WHERE app_id = $1;", AdapterAppId));
      Assert.NotEqual(reportedVersionBefore, await node.ScalarAsync(
        "SELECT version FROM integration_instance WHERE app_id = $1;", AdapterAppId));
      Assert.Equal(declarationBefore, await DeclarationFingerprintAsync(node, fixture.CameraId));
    }
    finally
    {
      Environment.SetEnvironmentVariable("PUBSUB_NAME", savedPubSub);
      Environment.SetEnvironmentVariable("DAPR_STATE_STORE_NAME", savedStateStore);
    }
  }

  private static async Task<string> DeclarationFingerprintAsync(TempDatabase db, string cameraId)
  {
    // The declarative tables a Node reads from, excluding runtime observations and pending rows.
    var rows = await db.SingleRowAsync("""
      SELECT concat(
        (SELECT coalesce(string_agg(concat_ws(',', id, kind, integration, name, enabled,
                generation::text, config_revision::text, coalesce(instance_app_id, '')), ';' ORDER BY id), '')
           FROM device),
        '|',
        (SELECT coalesce(string_agg(concat_ws(',', camera_id, server_id, name, cred_user, cred_pass,
                onvif_ip, onvif_port, coalesce(media_mtx_server_id::text, '')), ';' ORDER BY camera_id), '')
           FROM camera_setup),
        '|',
        (SELECT coalesce(string_agg(concat_ws(',', camera_id, stream_name, profile_token, path, web_rtc,
                coalesce(recording_profile_id::text, ''), coalesce(override_profile_id::text, ''),
                override_revision::text, recordable), ';' ORDER BY camera_id, stream_name), '')
           FROM camera_stream),
        '|',
        (SELECT coalesce(string_agg(concat_ws(',', camera_id, armed), ';' ORDER BY camera_id), '')
           FROM camera_states),
        '|',
        (SELECT coalesce(string_agg(concat_ws(',', storage_id, root_path, reserved_bytes::text, disabled,
                owner_server_id), ';' ORDER BY storage_id), '')
           FROM storage),
        '|',
        (SELECT coalesce(string_agg(concat_ws(',', camera_id, storage_id, priority::text),
                ';' ORDER BY camera_id, storage_id), '')
           FROM camera_storage),
        '|',
        (SELECT coalesce(string_agg(concat_ws(',', id, name, timezone, lead_in_seconds::text),
                ';' ORDER BY id), '')
           FROM recording_schedule),
        '|',
        (SELECT coalesce(string_agg(concat_ws(',', camera_id, schedule_id), ';' ORDER BY camera_id, schedule_id), '')
           FROM camera_schedule),
        '|',
        (SELECT coalesce(string_agg(concat_ws(',', server_id, fs_id, onvif_id, logger_id,
                coalesce(media_mtx_server_id::text, ''), active::text), ';' ORDER BY server_id), '')
           FROM media_server_node),
        '|',
        (SELECT coalesce(string_agg(concat_ws(',', id, name, host, rtsp_port::text), ';' ORDER BY id), '')
           FROM media_mtx_server),
        '|',
        (SELECT coalesce(string_agg(concat_ws(',', integration_id, app_id, display_name,
                coalesce(config::text, ''), desired_state, managed_by), ';' ORDER BY integration_id, app_id), '')
           FROM integration_instance),
        '|',
        (SELECT coalesce(string_agg(concat_ws(',', integration_id, api_version::text, manifest::text),
                ';' ORDER BY integration_id), '')
           FROM integration_manifest)
      );
      """);
    // The fingerprint is deliberately blind to the changed value itself; compare all rows.
    _ = cameraId;
    return rows[0]?.ToString() ?? string.Empty;
  }

  [PostgresFact]
  public async Task Apply_is_idempotent_for_the_same_copy_and_ignores_or_refuses_conflicts()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);

    var first = await fixture.PrepareAsync();
    Assert.Equal(NodeConfigApplyOutcome.Applied, (await nodeFixture.ApplyAsync(first)).Outcome);
    Assert.Equal(NodeConfigApplyOutcome.AlreadyApplied, (await nodeFixture.ApplyAsync(first)).Outcome);
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM node_config_copy WHERE server_id = $1;", NodeId));

    // The same generation with different authenticated content is an integrity error.
    var content = await fixture.ContentAsync(first, privateKey);
    var forged = Seal(content with
    {
      Cameras = content.Cameras.Select(c => c.CameraId == fixture.CameraId
        ? c with { Name = "other-content" } : c).ToList(),
    }, publicKey);
    var conflict = await Assert.ThrowsAsync<NodeConfigApplyRejectedException>(() =>
      nodeFixture.ApplyAsync(forged));
    Assert.Contains("different content", conflict.Message);
    Assert.Equal("entrance", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(NodeConfigApplyStatuses.Applied, (await nodeFixture.GetStateAsync()).Status);

    // A later generation applies; the old one is ignored as stale.
    await site.ExecAsync("UPDATE camera_setup SET name = 'second' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var second = await fixture.PrepareAsync();
    Assert.Equal(NodeConfigApplyOutcome.Applied, (await nodeFixture.ApplyAsync(second)).Outcome);
    Assert.Equal(NodeConfigApplyOutcome.Stale, (await nodeFixture.ApplyAsync(first)).Outcome);
    Assert.Equal("second", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(second.Descriptor.Generation, (await nodeFixture.GetStateAsync()).ActiveGeneration);
  }

  [PostgresFact]
  public async Task Apply_verifies_addressee_hash_links_pair_timezone_storage_secrets_and_map_slice()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);

    var valid = await fixture.PrepareAsync();
    var content = await fixture.ContentAsync(valid, privateKey);

    var tampered = WithCiphertext(valid, bytes => bytes[0] ^= 0xFF);
    await AssertRejected(() => nodeFixture.ApplyAsync(tampered), "decrypted");

    var (otherPublicKey, _) = NewRsaKey();
    var wrongRecipient = Seal(content with { Generation = content.Generation + 1 }, otherPublicKey);
    await AssertRejected(() => nodeFixture.ApplyAsync(wrongRecipient), "decrypted");

    var foreign = Seal(content with { ServerId = "other-node", Node = content.Node with { ServerId = "other-node" } },
      publicKey);
    await AssertRejected(() => nodeFixture.ApplyAsync(foreign), "addressed to node");

    var badPair = Seal(content with
    {
      Node = content.Node with { FsId = "other-fs" },
      Generation = content.Generation + 1,
    }, publicKey);
    await AssertRejected(() => nodeFixture.ApplyAsync(badPair), "local pair");

    var badTimezone = Seal(content with
    {
      Generation = content.Generation + 1,
      RecordingSchedules = content.RecordingSchedules.Select(s =>
        s with { Timezone = "Mars/Olympus" }).ToList(),
    }, publicKey);
    await AssertRejected(() => nodeFixture.ApplyAsync(badTimezone), "timezone");

    var missingProfile = Seal(content with
    {
      Generation = content.Generation + 1,
      Cameras = content.Cameras.Select(c => c.CameraId == fixture.CameraId
        ? c with
        {
          Streams = c.Streams.Select(s => s.StreamName == "main"
            ? s with { RecordingProfileId = Guid.NewGuid().ToString() } : s).ToList(),
        } : c).ToList(),
    }, publicKey);
    await AssertRejected(() => nodeFixture.ApplyAsync(missingProfile), "recording profile");

    var overlapping = Seal(content with
    {
      Generation = content.Generation + 1,
      Storages = content.Storages.Concat([
        content.Storages[0] with
        {
          StorageId = Guid.NewGuid().ToString(),
          LocalStorageId = Guid.NewGuid().ToString(),
          RootPath = Path.Combine(root.Path, "nested"),
        },
      ]).ToList(),
    }, publicKey);
    await AssertRejected(() => nodeFixture.ApplyAsync(overlapping), "overlap");

    var missingRoot = Seal(content with
    {
      Generation = content.Generation + 1,
      Storages = content.Storages.Select(s => s with
      {
        RootPath = Path.Combine(root.Path, "absent-" + Guid.NewGuid().ToString("N")),
      }).ToList(),
    }, publicKey);
    await AssertRejected(() => nodeFixture.ApplyAsync(missingRoot), MissingRootMessagePart);

    var nulSecret = Seal(content with
    {
      Generation = content.Generation + 1,
      Cameras = content.Cameras.Select(c => c.CameraId == fixture.CameraId
        ? c with { CredPass = "secret\0tail" } : c).ToList(),
    }, publicKey);
    await AssertRejected(() => nodeFixture.ApplyAsync(nulSecret), "NUL");

    var badMap = Seal(content with
    {
      Generation = content.Generation + 1,
      MapSlice = new NodeConfigMapSlice
      {
        Revision = 1,
        Length = 1,
        Sha256 = new string('0', 64),
        PayloadBase64 = Convert.ToBase64String([1]),
      },
    }, publicKey);
    await AssertRejected(() => nodeFixture.ApplyAsync(badMap), "map slice");

    // Every rejection on a fresh node leaves it corrupt, not a successful empty slice.
    var corrupt = await nodeFixture.GetStateAsync();
    Assert.Equal(NodeConfigApplyStatuses.Corrupt, corrupt.Status);
    Assert.Null(corrupt.ActiveGeneration);
    Assert.Equal(0L, await node.CountAsync("SELECT count(*) FROM node_config_copy;"));
    Assert.Equal(0L, await node.CountAsync("SELECT count(*) FROM camera_setup;"));
    Assert.Equal(0L, await node.CountAsync("SELECT count(*) FROM node_config_invalidation_job;"));

    // A valid artifact still applies afterwards and clears the diagnostic detail.
    var report = await nodeFixture.ApplyAsync(valid);
    Assert.Equal(NodeConfigApplyOutcome.Applied, report.Outcome);
    var applied = await nodeFixture.GetStateAsync();
    Assert.Equal(NodeConfigApplyStatuses.Applied, applied.Status);
    Assert.Equal(string.Empty, applied.Detail);
    Assert.True(await node.CountAsync("SELECT count(*) FROM node_config_invalidation_job;") > 0);
  }

  [PostgresFact]
  public async Task Apply_refuses_a_storage_root_reached_through_an_intermediate_symlink_inside_the_base()
  {
    if (OperatingSystem.IsWindows()) return;
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    var storageBase = Path.Combine(root.Path, MediaStorageDirectoryName);
    var outside = Path.Combine(root.Path, OutsideDirectoryName);
    var deepOutside = Path.Combine(outside, DeepDirectoryName);
    var inside = Path.Combine(storageBase, "real");
    var deepInside = Path.Combine(inside, DeepDirectoryName);
    Directory.CreateDirectory(storageBase);
    Directory.CreateDirectory(deepOutside);
    Directory.CreateDirectory(deepInside);
    var aliasOutside = Path.Combine(storageBase, "alias-outside");
    var aliasInside = Path.Combine(storageBase, "alias-inside");
    Directory.CreateSymbolicLink(aliasOutside, outside);
    Directory.CreateSymbolicLink(aliasInside, inside);
    Environment.SetEnvironmentVariable(StorageBaseEnv, storageBase);

    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, deepOutside, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);

    var linkedOutside = Path.Combine(aliasOutside, DeepDirectoryName);
    await site.ExecAsync(
      "UPDATE storage SET root_path = $1 WHERE storage_id = $2::uuid;",
      linkedOutside, fixture.LogicalStorageId);
    var outsideArtifact = await fixture.PrepareAsync();
    await AssertRejected(() => nodeFixture.ApplyAsync(outsideArtifact), OutsideDirectoryName);

    var linkedInside = Path.Combine(aliasInside, DeepDirectoryName);
    await site.ExecAsync(
      "UPDATE storage SET root_path = $1 WHERE storage_id = $2::uuid;",
      linkedInside, fixture.LogicalStorageId);
    var insideArtifact = await fixture.PrepareAsync();
    await AssertRejected(() => nodeFixture.ApplyAsync(insideArtifact), "symbolic link");
    Assert.Equal(0L, await node.CountAsync("SELECT count(*) FROM node_config_copy;"));
  }

  [PostgresFact]
  public async Task Apply_rejects_a_storage_root_changed_after_selection_and_keeps_the_active_slice()
  {
    if (OperatingSystem.IsWindows()) return;
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    var storageBase = Path.Combine(root.Path, MediaStorageDirectoryName);
    var storageDir = Path.Combine(storageBase, FirstStorageDirectoryName);
    var outside = Path.Combine(root.Path, OutsideDirectoryName);
    Directory.CreateDirectory(storageDir);
    Directory.CreateDirectory(outside);
    Environment.SetEnvironmentVariable(StorageBaseEnv, storageBase);

    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, storageDir, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);

    var first = await fixture.PrepareAsync();
    Assert.Equal(NodeConfigApplyOutcome.Applied, (await nodeFixture.ApplyAsync(first)).Outcome);
    await site.ExecAsync(
      $"UPDATE camera_setup SET name = '{ChangedCameraName}' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var second = await fixture.PrepareAsync();
    var content = await fixture.ContentAsync(second, privateKey);
    await NodeConfigValidator.ValidateContentAsync(
      content, second.Descriptor, fixture.Identity, new LocalNodeStorageAccessProbe(),
      CancellationToken.None);

    // The selected directory is replaced by a link after validation and before apply.
    Directory.Delete(storageDir);
    Directory.CreateSymbolicLink(storageDir, outside);

    await AssertRejected(() => nodeFixture.ApplyAsync(second), OutsideDirectoryName);
    var state = await nodeFixture.GetStateAsync();
    Assert.Equal(NodeConfigApplyStatuses.Applied, state.Status);
    Assert.Equal(first.Descriptor.Generation, state.ActiveGeneration);
    Assert.Equal(first.Descriptor.Sha256, state.ActiveSha256);
    Assert.Equal("entrance", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(1L, await node.CountAsync("SELECT count(*) FROM node_config_copy;"));
  }

  [PostgresFact]
  public async Task Apply_rechecks_the_storage_root_before_commit_and_keeps_the_active_slice()
  {
    if (OperatingSystem.IsWindows()) return;
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    var storageBase = Path.Combine(root.Path, MediaStorageDirectoryName);
    var storageDir = Path.Combine(storageBase, FirstStorageDirectoryName);
    var outside = Path.Combine(root.Path, OutsideDirectoryName);
    Directory.CreateDirectory(storageDir);
    Directory.CreateDirectory(outside);
    Environment.SetEnvironmentVariable(StorageBaseEnv, storageBase);

    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, storageDir, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);
    var first = await fixture.PrepareAsync();
    await nodeFixture.ApplyAsync(first);
    await site.ExecAsync(
      $"UPDATE camera_setup SET name = '{ChangedCameraName}' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var second = await fixture.PrepareAsync();
    var probe = new MutatingStorageProbe(() =>
    {
      Directory.Delete(storageDir);
      Directory.CreateSymbolicLink(storageDir, outside);
    });

    await AssertRejected(() => nodeFixture.ApplyAsync(second, storageProbe: probe), "before commit");
    var state = await nodeFixture.GetStateAsync();
    Assert.Equal(NodeConfigApplyStatuses.Applied, state.Status);
    Assert.Equal(first.Descriptor.Generation, state.ActiveGeneration);
    Assert.Equal("entrance", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(1L, await node.CountAsync("SELECT count(*) FROM node_config_copy;"));
  }

  [PostgresFact]
  public async Task Apply_rechecks_the_active_volume_before_commit_and_keeps_the_active_slice()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    var storageBase = Path.Combine(root.Path, MediaStorageDirectoryName);
    var storageDir = Path.Combine(storageBase, FirstStorageDirectoryName);
    Directory.CreateDirectory(storageDir);
    Environment.SetEnvironmentVariable(StorageBaseEnv, storageBase);

    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, storageDir, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);
    var first = await fixture.PrepareAsync();
    await nodeFixture.ApplyAsync(first);
    await site.ExecAsync(
      $"UPDATE camera_setup SET name = '{ChangedCameraName}' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var second = await fixture.PrepareAsync();
    var probe = new MutatingStorageProbe(() => Directory.Delete(storageDir));

    await AssertRejected(() => nodeFixture.ApplyAsync(second, storageProbe: probe), MissingRootMessagePart);
    var state = await nodeFixture.GetStateAsync();
    Assert.Equal(NodeConfigApplyStatuses.Applied, state.Status);
    Assert.Equal(first.Descriptor.Generation, state.ActiveGeneration);
    Assert.Equal("entrance", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(1L, await node.CountAsync("SELECT count(*) FROM node_config_copy;"));
  }

  [PostgresFact]
  public async Task Apply_allows_two_ordinary_subdirectories_of_the_storage_base()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    var storageBase = Path.Combine(root.Path, MediaStorageDirectoryName);
    var firstStorage = Path.Combine(storageBase, FirstStorageDirectoryName);
    var secondStorage = Path.Combine(storageBase, SecondStorageDirectoryName);
    Directory.CreateDirectory(firstStorage);
    Directory.CreateDirectory(secondStorage);
    Environment.SetEnvironmentVariable(StorageBaseEnv, storageBase);

    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, firstStorage, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);
    await site.ExecAsync("""
      INSERT INTO storage (
        storage_id, root_path, reserved_bytes, disabled, owner_server_id, local_storage_id)
      VALUES ($1::uuid, $2, 1000, false, $3, $4::uuid);
      """, Guid.NewGuid().ToString("D"), secondStorage, NodeId, Guid.NewGuid().ToString("D"));

    var artifact = await fixture.PrepareAsync();
    Assert.Equal(NodeConfigApplyOutcome.Applied, (await nodeFixture.ApplyAsync(artifact)).Outcome);
    var roots = new List<string>();
    await using var command = node.Source.CreateCommand(
      "SELECT root_path FROM storage ORDER BY root_path;");
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync())
      roots.Add(reader.GetString(0));
    Assert.Equal(
      new[] { firstStorage, secondStorage }.OrderBy(p => p, StringComparer.Ordinal), roots);
  }

  [PostgresFact]
  public async Task Validation_compares_physical_storage_roots_with_the_host_case_rules()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    var storageBase = Path.Combine(root.Path, MediaStorageDirectoryName);
    var firstStorage = Path.Combine(storageBase, FirstStorageDirectoryName);
    var secondStorage = Path.Combine(storageBase, "Storage-A");
    Directory.CreateDirectory(firstStorage);
    if (!OperatingSystem.IsWindows())
      Directory.CreateDirectory(secondStorage);
    Environment.SetEnvironmentVariable(StorageBaseEnv, storageBase);

    await using var site = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, firstStorage, publicKey);
    var artifact = await fixture.PrepareAsync();
    var content = await fixture.ContentAsync(artifact, privateKey);
    var withSecond = content with
    {
      Storages = content.Storages.Concat([
        content.Storages[0] with
        {
          StorageId = Guid.NewGuid().ToString("D"),
          LocalStorageId = Guid.NewGuid().ToString("D"),
          RootPath = secondStorage,
        },
      ]).ToList(),
    };

    var validation = NodeConfigValidator.ValidateContentAsync(
      withSecond, artifact.Descriptor, fixture.Identity, new LocalNodeStorageAccessProbe(),
      CancellationToken.None);
    if (OperatingSystem.IsWindows())
    {
      var error = await Assert.ThrowsAsync<NodeConfigApplyRejectedException>(() => validation);
      Assert.Contains("overlap", error.Message, StringComparison.OrdinalIgnoreCase);
    }
    else
    {
      await validation;
    }
  }

  [PostgresFact]
  public async Task Apply_allows_identical_storage_roots_on_different_nodes()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    var storageBase = Path.Combine(root.Path, MediaStorageDirectoryName);
    var sharedStorage = Path.Combine(storageBase, "shared");
    Directory.CreateDirectory(sharedStorage);
    Environment.SetEnvironmentVariable(StorageBaseEnv, storageBase);

    await using var site = await TempDatabase.CreateAsync();
    await using var firstNode = await TempDatabase.CreateAsync();
    await using var secondNode = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, sharedStorage, publicKey);
    const string secondNodeId = "node-identical-root";
    await AddTargetNodeAsync(site, secondNodeId, publicKey, sharedStorage);
    var secondIdentity = new NodeConfigLocalIdentity(
      secondNodeId, secondNodeId + "-fs", secondNodeId + "-onvif", secondNodeId + "-logger",
      string.Empty, string.Empty);
    await using var firstFixture = await NodeFixture.CreateAsync(
      firstNode, fixture.Identity, privateKey);
    await using var secondFixture = await NodeFixture.CreateAsync(
      secondNode, secondIdentity, privateKey);

    var firstArtifact = await fixture.PrepareAsync();
    Assert.Equal(
      NodeConfigApplyOutcome.Applied, (await firstFixture.ApplyAsync(firstArtifact)).Outcome);
    var secondArtifact = await site.ArtifactsForSite()
      .PrepareDownloadAsync(secondNodeId, CancellationToken.None);
    var secondContent = await fixture.ContentAsync(secondArtifact, privateKey);
    Assert.Equal(sharedStorage, Assert.Single(secondContent.Storages).RootPath);
    Assert.Equal(
      NodeConfigApplyOutcome.Applied, (await secondFixture.ApplyAsync(secondArtifact)).Outcome);
    Assert.Equal(sharedStorage, await firstNode.ScalarAsync("SELECT root_path FROM storage LIMIT 1;"));
    Assert.Equal(sharedStorage, await secondNode.ScalarAsync("SELECT root_path FROM storage LIMIT 1;"));
  }

  [PostgresFact]
  public async Task Apply_refuses_a_storage_root_when_the_storage_base_cannot_be_verified()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    var storageDir = Path.Combine(root.Path, FirstStorageDirectoryName);
    Directory.CreateDirectory(storageDir);
    Environment.SetEnvironmentVariable(StorageBaseEnv, string.Empty);

    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, storageDir, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);
    var artifact = await fixture.PrepareAsync();

    await AssertRejected(() => nodeFixture.ApplyAsync(artifact), "not configured");
    Assert.Equal(0L, await node.CountAsync("SELECT count(*) FROM node_config_copy;"));

    Environment.SetEnvironmentVariable(StorageBaseEnv, Path.Combine(root.Path, "missing-base"));
    await AssertRejected(() => nodeFixture.ApplyAsync(artifact), MissingRootMessagePart);
    Assert.Equal(0L, await node.CountAsync("SELECT count(*) FROM node_config_copy;"));
  }

  [PostgresFact]
  public async Task Apply_records_durable_invalidation_jobs_and_delivers_addressed_signals()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);

    // Dapr is unreachable right after commit: the slice is still applied and the jobs stay pending.
    var publisher = new RecordingPublisher { Fail = true };
    var firstDispatcher = nodeFixture.Dispatcher(publisher);
    var first = await fixture.PrepareAsync();
    var report = await nodeFixture.ApplyAsync(first, firstDispatcher);
    Assert.Equal(NodeConfigApplyOutcome.Applied, report.Outcome);
    Assert.Equal(NodeConfigApplyStatuses.Applied, (await nodeFixture.GetStateAsync()).Status);
    var pendingAfterFailure = await node.CountAsync(
      "SELECT count(*) FROM node_config_invalidation_job WHERE completed_at IS NULL;");
    Assert.True(pendingAfterFailure > 0);
    Assert.Equal(pendingAfterFailure, await node.CountAsync(
      "SELECT count(*) FROM node_config_invalidation_job;"));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM node_config_invalidation_job WHERE attempts = 1 AND last_error <> '';"));
    Assert.Empty(publisher.VersionKeys);

    // A fresh dispatcher after restart delivers everything that stayed pending.
    publisher.Fail = false;
    var restartedDispatcher = nodeFixture.Dispatcher(publisher);
    var delivered = await restartedDispatcher.DispatchPendingAsync(CancellationToken.None);
    Assert.Equal((int)pendingAfterFailure, delivered);
    Assert.Equal(0L, await node.CountAsync(
      "SELECT count(*) FROM node_config_invalidation_job WHERE completed_at IS NULL;"));
    Assert.Contains("device-config-version", publisher.VersionKeys);
    Assert.Contains("schedule-version", publisher.VersionKeys);

    var deviceEvent = publisher.Published
      .Where(p => p.Topic == "device-config-changed")
      .Select(p => JsonDocument.Parse(p.Payload).RootElement)
      .Single(e => e.GetProperty("device_ids").EnumerateArray()
        .Any(id => id.GetString() == fixture.CameraId));
    Assert.Equal("camera", deviceEvent.GetProperty("kind").GetString());
    Assert.Equal("onvif", deviceEvent.GetProperty("integration").GetString());
    Assert.Contains(NodeId, deviceEvent.GetProperty("container_ids").EnumerateArray()
      .Select(id => id.GetString()));
    var integrationEvent = publisher.Published
      .Where(p => p.Topic == "device-config-changed")
      .Select(p => JsonDocument.Parse(p.Payload).RootElement)
      .Single(e => e.GetProperty("kind").GetString() == string.Empty
                   && e.GetProperty("integration").GetString() == AdapterIntegration);
    Assert.Empty(integrationEvent.GetProperty("device_ids").EnumerateArray());
    Assert.Equal("storage-config-changed", publisher.Published.Single(p =>
      p.Topic == "storage-config-changed").Topic);
    Assert.Equal(fixture.LocalStorageId, JsonDocument.Parse(
      publisher.Published.Single(p => p.Topic == "storage-config-changed").Payload)
      .RootElement.GetString());
    Assert.Equal(fixture.CameraId, JsonDocument.Parse(
      publisher.Published.Single(p => p.Topic == "camera-storage-changed").Payload)
      .RootElement.GetString());
    Assert.Equal(string.Empty, JsonDocument.Parse(
      publisher.Published.Single(p => p.Topic == "recording-schedule-changed").Payload)
      .RootElement.GetString());
    var runtimeEvent = JsonDocument.Parse(
      publisher.Published.Single(p => p.Topic == "camera-runtime-changed").Payload).RootElement;
    Assert.Equal(NodeId, runtimeEvent.GetProperty("server_id").GetString());
    Assert.Contains(fixture.CameraId, runtimeEvent.GetProperty("camera_ids").EnumerateArray()
      .Select(id => id.GetString()));
    Assert.Equal(fixture.CameraId, JsonDocument.Parse(
      publisher.Published.Single(p => p.Topic == "analytics-watch-changed").Payload)
      .RootElement.GetString());
    Assert.Contains(fixture.CameraId, publisher.Published
      .Where(p => p.Topic == "camera-state-changed")
      .Select(p => JsonDocument.Parse(p.Payload).RootElement.GetString()));

    // Re-applying the same generation adds no jobs; the next generation addresses only what moved.
    var totalJobs = await node.CountAsync("SELECT count(*) FROM node_config_invalidation_job;");
    var repeated = await nodeFixture.ApplyAsync(first, nodeFixture.Dispatcher(publisher));
    Assert.Equal(NodeConfigApplyOutcome.AlreadyApplied, repeated.Outcome);
    Assert.Equal(totalJobs, await node.CountAsync(
      "SELECT count(*) FROM node_config_invalidation_job;"));

    await site.ExecAsync("UPDATE camera_setup SET name = 'renamed' WHERE camera_id = $1::uuid;", fixture.CameraId);
    await site.ExecAsync("UPDATE camera_states SET armed = false WHERE camera_id = $1::uuid;", fixture.CameraId);
    await site.ExecAsync("DELETE FROM analytics_watch WHERE camera_id = $1::uuid;", fixture.CameraId);
    await site.ExecAsync("UPDATE storage SET disabled = true WHERE storage_id = $1::uuid;", fixture.LogicalStorageId);
    await site.ExecAsync("""
      UPDATE recording_schedule_window SET end_second = 7200
      WHERE schedule_id = $1::uuid AND kind = 'weekly';
      """, fixture.ScheduleId);
    var second = await fixture.PrepareAsync();
    var secondPublisher = new RecordingPublisher();
    var secondReport = await nodeFixture.ApplyAsync(second, nodeFixture.Dispatcher(secondPublisher));
    Assert.Equal(NodeConfigApplyOutcome.Applied, secondReport.Outcome);
    Assert.Equal(0L, await node.CountAsync(
      "SELECT count(*) FROM node_config_invalidation_job WHERE completed_at IS NULL;"));

    Assert.Contains("device-config-version", secondPublisher.VersionKeys);
    Assert.Contains("schedule-version", secondPublisher.VersionKeys);
    var secondDeviceEvent = secondPublisher.Published
      .Where(p => p.Topic == "device-config-changed")
      .Select(p => JsonDocument.Parse(p.Payload).RootElement)
      .Single(e => e.GetProperty("device_ids").EnumerateArray()
        .Any(id => id.GetString() == fixture.CameraId));
    Assert.Single(secondDeviceEvent.GetProperty("device_ids").EnumerateArray());
    Assert.Contains(fixture.LocalStorageId, secondPublisher.Published
      .Where(p => p.Topic == "storage-config-changed")
      .Select(p => JsonDocument.Parse(p.Payload).RootElement.GetString()));
    Assert.DoesNotContain(secondPublisher.Published, p => p.Topic == "camera-storage-changed");
    Assert.Contains(secondPublisher.Published, p => p.Topic == "recording-schedule-changed");
    Assert.Contains(fixture.CameraId, JsonDocument.Parse(
      secondPublisher.Published.Single(p => p.Topic == "camera-runtime-changed").Payload)
      .RootElement.GetProperty("camera_ids").EnumerateArray().Select(id => id.GetString()));
    Assert.Equal(fixture.CameraId, JsonDocument.Parse(
      secondPublisher.Published.Single(p => p.Topic == "camera-state-changed").Payload)
      .RootElement.GetString());
    Assert.Equal(fixture.CameraId, JsonDocument.Parse(
      secondPublisher.Published.Single(p => p.Topic == "analytics-watch-changed").Payload)
      .RootElement.GetString());

    // The applied generation is what a Node reports to its consumers; the Site trigger rows stay
    // cleared, and a corrupt state reports no applied generation.
    Assert.Equal((ulong)second.Descriptor.Generation,
      await nodeFixture.GenerationStorage().GetGenerationAsync(NodeId, CancellationToken.None));
    Assert.Equal(0UL,
      await nodeFixture.GenerationStorage().GetGenerationAsync("another-node", CancellationToken.None));
    Assert.Equal(0UL, await new NodeConfigGenerationStorage(node.Factory)
      .GetGenerationAsync(NodeId, CancellationToken.None));
    await node.ExecAsync("UPDATE node_config_state SET status = 'corrupt' WHERE id = 1;");
    Assert.Equal(0UL,
      await nodeFixture.GenerationStorage().GetGenerationAsync(NodeId, CancellationToken.None));
  }

  [PostgresFact]
  public async Task Local_registration_records_an_observation_without_changing_the_applied_slice()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);
    await nodeFixture.ApplyAsync(await fixture.PrepareAsync());

    var registry = nodeFixture.LocalRegistry();
    var unassignedDevice = Guid.NewGuid().ToString();
    await node.ExecAsync("""
      INSERT INTO device (id, kind, integration, name, enabled, generation)
      VALUES ($1::uuid, 'sensor', $2, 'Unassigned sensor', true, $3::uuid);
      """, unassignedDevice, AdapterIntegration, Guid.NewGuid().ToString());
    var seenBefore = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    await node.ExecAsync("""
      UPDATE integration_instance SET version = '0.1.0', last_seen_at = $3
      WHERE integration_id = $1 AND app_id = $2;
      """, AdapterIntegration, AdapterAppId, seenBefore);

    var request = new RegisterIntegrationRequest
    {
      IntegrationId = AdapterIntegration,
      AppId = AdapterAppId,
      ApiVersion = 1,
      Version = "1.2.3",
      ManifestJson = AdapterManifest,
    };
    var status = await registry.RegisterAsync(request, AdapterAppId, CancellationToken.None);
    Assert.True(status.Success);

    var instance = await node.SingleRowAsync("""
      SELECT version, last_seen_at, display_name, config->>'endpoint', desired_state, managed_by
      FROM integration_instance WHERE integration_id = $1 AND app_id = $2;
      """, AdapterIntegration, AdapterAppId);
    Assert.Equal("1.2.3", instance[0]);
    Assert.True((DateTime)instance[1]! > seenBefore);
    Assert.Equal("Adapter A", instance[2]);
    Assert.Equal("local-a", instance[3]);
    Assert.Equal(DbIntegrationInstance.DesiredRunning, instance[4]);
    Assert.Equal(DbIntegrationInstance.ManagedDefined, instance[5]);
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM integration_instance WHERE integration_id = $1;", AdapterIntegration));
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM integration_manifest WHERE integration_id = $1;", AdapterIntegration));

    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM device WHERE id = $1::uuid AND instance_app_id IS NULL;",
      unassignedDevice));
    var page = await new DeviceRegistryStorage(node.Source, node.Factory).ListAsync(
      string.Empty, AdapterIntegration, string.Empty, AdapterAppId, string.Empty,
      false, false, "name", DeviceRegistryStorage.MaxPageSize, string.Empty, CancellationToken.None);
    var listed = Assert.Single(page.Rows);
    Assert.Equal("Adapter A device", listed.Device.Name);
    Assert.Equal(AdapterAppId, listed.Device.InstanceAppId);

    var config = await registry.GetInstanceConfigAsync(
      AdapterAppId, AdapterAppId, CancellationToken.None);
    using (var document = JsonDocument.Parse(config.ConfigJson))
    {
      Assert.Equal("local-a", document.RootElement.GetProperty("endpoint").GetString());
    }

    var incompatible = request.Clone();
    incompatible.ManifestJson =
      AdapterManifest.Replace("deviceKind.sensor", "deviceKind.other");
    var conflict = await Assert.ThrowsAsync<RpcException>(() =>
      registry.RegisterAsync(incompatible, AdapterAppId, CancellationToken.None));
    Assert.Equal(StatusCode.FailedPrecondition, conflict.StatusCode);
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM integration_instance WHERE integration_id = $1 AND version = '1.2.3' AND last_seen_at = $2;",
      AdapterIntegration, (DateTime)instance[1]!));

    var oldVersion = request.Clone();
    oldVersion.ApiVersion = 2;
    var unsupported = await Assert.ThrowsAsync<RpcException>(() =>
      registry.RegisterAsync(oldVersion, AdapterAppId, CancellationToken.None));
    Assert.Equal(StatusCode.InvalidArgument, unsupported.StatusCode);

    var unassignedInstance = request.Clone();
    unassignedInstance.AppId = "adapter-a-unassigned";
    var missingInstance = await Assert.ThrowsAsync<RpcException>(() =>
      registry.RegisterAsync(unassignedInstance, unassignedInstance.AppId, CancellationToken.None));
    Assert.Equal(StatusCode.NotFound, missingInstance.StatusCode);
    Assert.Equal(0L, await node.CountAsync(
      "SELECT count(*) FROM integration_instance WHERE app_id = $1;", unassignedInstance.AppId));

    var unknown = request.Clone();
    unknown.IntegrationId = "unassigned_adapter";
    unknown.AppId = "unassigned-adapter-1";
    unknown.ManifestJson = AdapterManifest.Replace("adapter_a", unknown.IntegrationId);
    var missingIntegration = await Assert.ThrowsAsync<RpcException>(() =>
      registry.RegisterAsync(unknown, unknown.AppId, CancellationToken.None));
    Assert.Equal(StatusCode.NotFound, missingIntegration.StatusCode);
    Assert.Equal(0L, await node.CountAsync(
      "SELECT count(*) FROM integration_manifest WHERE integration_id = $1;", unknown.IntegrationId));
    Assert.Equal(0L, await node.CountAsync(
      "SELECT count(*) FROM integration_instance WHERE app_id = $1;", unknown.AppId));
  }

  [PostgresFact]
  public async Task Local_registration_accepts_the_adapter_manifest_against_the_builtin_placeholder()
  {
    PostgresFactAttribute.RequireDsn();
    await using var node = await TempDatabase.CreateAsync();
    var registry = new IntegrationRegistry(
      node.Source, node.Factory, NullLogger<IntegrationRegistry>.Instance,
      DeploymentProfile.FromRole("node", null));
    await node.ExecAsync("""
      INSERT INTO media_server_node (server_id, fs_id, onvif_id, logger_id, name, active)
      VALUES ('vms', 'vmsfs', 'vmsonvif', 'vmslogger', 'vms', true);
      INSERT INTO integration_manifest (integration_id, api_version, manifest)
      VALUES ($1, 1, $2::jsonb);
      INSERT INTO integration_instance
        (integration_id, app_id, display_name, desired_state, managed_by)
      VALUES ($1, $3, 'Adapter A', 'running', 'builtin');
      INSERT INTO integration_instance_placement (app_id, deployment_node)
      VALUES ($3, 'vms');
      """, AdapterIntegration, AdapterManifest.Replace(
        "\"api_version\": 1,", "\"api_version\": 1, \"builtin\": true,"), AdapterAppId);
    var request = new RegisterIntegrationRequest
    {
      IntegrationId = AdapterIntegration,
      AppId = AdapterAppId,
      ApiVersion = 1,
      Version = "1.2.3",
      ManifestJson = AdapterManifest,
    };
    var status = await registry.RegisterAsync(request, AdapterAppId, CancellationToken.None);
    Assert.True(status.Success);
    Assert.Equal("1.2.3", (await node.SingleRowAsync(
      "SELECT version FROM integration_instance WHERE integration_id = $1 AND app_id = $2;",
      AdapterIntegration, AdapterAppId))[0]);
    var incompatible = request.Clone();
    incompatible.ManifestJson =
      AdapterManifest.Replace("deviceKind.sensor", "deviceKind.other");
    var conflict = await Assert.ThrowsAsync<RpcException>(() =>
      registry.RegisterAsync(incompatible, AdapterAppId, CancellationToken.None));
    Assert.Equal(StatusCode.FailedPrecondition, conflict.StatusCode);
  }

  [PostgresFact]
  public async Task Apply_requires_current_active_membership_and_keeps_the_active_copy_on_rejection()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);

    var first = await fixture.PrepareAsync();
    await nodeFixture.ApplyAsync(first);
    await site.ExecAsync("UPDATE camera_setup SET name = 'while-offline' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var second = await fixture.PrepareAsync();

    await node.ExecAsync("UPDATE link_membership SET active = false WHERE member_id = $1;", NodeId);
    await AssertRejected(() => nodeFixture.ApplyAsync(second), "membership is not active");
    Assert.Equal("entrance", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    var state = await nodeFixture.GetStateAsync();
    Assert.Equal(NodeConfigApplyStatuses.Applied, state.Status);
    Assert.Equal(first.Descriptor.Generation, state.ActiveGeneration);
    Assert.Contains("membership", state.Detail);
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM node_config_copy WHERE server_id = $1;", NodeId));

    await node.ExecAsync("UPDATE link_membership SET active = true WHERE member_id = $1;", NodeId);
    var report = await nodeFixture.ApplyAsync(second);
    Assert.Equal(NodeConfigApplyOutcome.Applied, report.Outcome);
    Assert.Equal("while-offline", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(string.Empty, (await nodeFixture.GetStateAsync()).Detail);

    // An unknown membership is refused too.
    await node.ExecAsync("DELETE FROM link_membership WHERE member_id = $1;", NodeId);
    await site.ExecAsync("UPDATE camera_setup SET name = 'third' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var third = await fixture.PrepareAsync();
    await AssertRejected(() => nodeFixture.ApplyAsync(third), "not current");
    Assert.Equal("while-offline", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
  }

  [PostgresFact]
  public async Task Startup_inspection_reports_unprovisioned_or_corrupt_without_switching_to_an_old_copy()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);

    var initial = await nodeFixture.InspectAsync();
    Assert.Equal(NodeConfigApplyStatuses.Unprovisioned, initial.Status);
    Assert.Null(initial.ActiveGeneration);

    var first = await fixture.PrepareAsync();
    await nodeFixture.ApplyAsync(first);
    await site.ExecAsync("UPDATE camera_setup SET name = 'newer' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var second = await fixture.PrepareAsync();
    await nodeFixture.ApplyAsync(second);
    Assert.Equal(2L, await node.CountAsync(
      "SELECT count(*) FROM node_config_copy WHERE server_id = $1;", NodeId));

    // The active copy disappears; the older copy is still stored but is not selected.
    await node.ExecAsync(
      "DELETE FROM node_config_copy WHERE server_id = $1 AND generation = $2;",
      NodeId, second.Descriptor.Generation);
    var corrupt = await nodeFixture.InspectAsync();
    Assert.Equal(NodeConfigApplyStatuses.Corrupt, corrupt.Status);
    Assert.Equal(second.Descriptor.Generation, corrupt.ActiveGeneration);
    Assert.Contains("missing", corrupt.Detail);
    Assert.Equal(1L, await node.CountAsync(
      "SELECT count(*) FROM node_config_copy WHERE server_id = $1;", NodeId));
    Assert.Equal("newer", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
  }

  [PostgresFact]
  public async Task Consumer_confirmations_gate_dependent_groups_and_apply_report_is_recoverable()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);

    var first = await fixture.PrepareAsync();
    var firstReport = await nodeFixture.ApplyAsync(first);
    Assert.Equal(NodeConfigApplyOutcome.Applied, firstReport.Outcome);
    var consumers = new NodeConfigConsumerStorage(node.Factory);
    var cfg = NodeConsumerCfg(nodeFixture, consumers);
    var context = TestServerCallContext.Default;

    // The apply report is recoverable from the database after a lost response; an idempotent retry
    // returns AlreadyApplied without changing the state.
    var state = await cfg.GetNodeConfigApplyState(new Empty(), context);
    Assert.Equal(NodeConfigApplyStatuses.Applied, state.Status);
    Assert.Equal(NodeId, state.ServerId);
    Assert.Equal((ulong)first.Descriptor.Generation, state.Generation);
    Assert.Equal(first.Descriptor.Sha256, state.Sha256);
    Assert.NotNull(state.AppliedAt);
    Assert.Empty(state.Consumers);
    var repeated = await nodeFixture.ApplyAsync(first);
    Assert.Equal(NodeConfigApplyOutcome.AlreadyApplied, repeated.Outcome);
    Assert.Equal((ulong)first.Descriptor.Generation,
      (await cfg.GetNodeConfigApplyState(new Empty(), context)).Generation);

    // A consumer confirms its reconciled generation; an execution error does not lower it.
    Assert.True((await cfg.ReportNodeConfigConsumer(new ReportNodeConfigConsumerRequest
    {
      ServerId = NodeId,
      ConsumerId = "vms",
      Generation = (ulong)first.Descriptor.Generation,
    }, context)).Success);
    Assert.True((await cfg.ReportNodeConfigConsumer(new ReportNodeConfigConsumerRequest
    {
      ServerId = NodeId,
      ConsumerId = "vms",
      Generation = (ulong)first.Descriptor.Generation,
      Error = "camera 'camera-1' is unavailable",
    }, context)).Success);
    state = await cfg.GetNodeConfigApplyState(new Empty(), context);
    var firstConsumer = Assert.Single(state.Consumers);
    Assert.Equal("vms", firstConsumer.ConsumerId);
    Assert.Equal((ulong)first.Descriptor.Generation, firstConsumer.Generation);
    Assert.Equal("camera 'camera-1' is unavailable", firstConsumer.Error);

    // A new Site generation is applied. The consumer that stayed on the old generation keeps the
    // old confirmation; a dependent command group is refused while an independent group runs.
    await site.ExecAsync(
      "UPDATE camera_setup SET name = 'renamed' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var second = await fixture.PrepareAsync();
    var secondGeneration = (ulong)second.Descriptor.Generation;
    Assert.True(secondGeneration > (ulong)first.Descriptor.Generation);
    await nodeFixture.ApplyAsync(second);
    await cfg.ReportNodeConfigConsumer(new ReportNodeConfigConsumerRequest
    {
      ServerId = NodeId,
      ConsumerId = "vmsfs",
      Generation = secondGeneration,
    }, context);

    var independent = await cfg.GetNodeConfigCommandAdmission(new NodeConfigCommandAdmissionRequest
    {
      ServerId = NodeId,
      RequiredGeneration = secondGeneration,
      ConsumerIds = { "vmsfs" },
    }, context);
    Assert.True(independent.Allowed);
    Assert.Equal(secondGeneration, independent.AppliedGeneration);

    var dependent = await cfg.GetNodeConfigCommandAdmission(new NodeConfigCommandAdmissionRequest
    {
      ServerId = NodeId,
      RequiredGeneration = secondGeneration,
      ConsumerIds = { "vms", "vmsfs" },
    }, context);
    Assert.False(dependent.Allowed);
    Assert.Equal("vms", dependent.BlockedBy);
    Assert.Equal((ulong)first.Descriptor.Generation, dependent.ConfirmedGeneration);
    Assert.Equal(secondGeneration, dependent.AppliedGeneration);
    Assert.Contains("vms", dependent.Reason, StringComparison.Ordinal);

    // A consumer that failed during repeated invalidation reports its previous confirmed
    // generation with the error; it is still behind. A new launch reads the generation from the
    // database first and confirms it only after reconciling.
    await site.ExecAsync(
      "UPDATE camera_setup SET name = 'third' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var third = await fixture.PrepareAsync();
    var thirdGeneration = (ulong)third.Descriptor.Generation;
    Assert.True(thirdGeneration > secondGeneration);
    await nodeFixture.ApplyAsync(third);
    await cfg.ReportNodeConfigConsumer(new ReportNodeConfigConsumerRequest
    {
      ServerId = NodeId,
      ConsumerId = "vmsfs",
      Generation = thirdGeneration,
    }, context);
    await cfg.ReportNodeConfigConsumer(new ReportNodeConfigConsumerRequest
    {
      ServerId = NodeId,
      ConsumerId = "vms",
      Generation = (ulong)first.Descriptor.Generation,
      Error = "reconcile failed while reinvalidating",
    }, context);
    var afterFailure = await cfg.GetNodeConfigCommandAdmission(new NodeConfigCommandAdmissionRequest
    {
      ServerId = NodeId,
      RequiredGeneration = thirdGeneration,
      ConsumerIds = { "vms", "vmsfs" },
    }, context);
    Assert.False(afterFailure.Allowed);
    Assert.Equal("vms", afterFailure.BlockedBy);
    Assert.Equal((ulong)first.Descriptor.Generation, afterFailure.ConfirmedGeneration);

    Assert.Equal(thirdGeneration,
      await nodeFixture.GenerationStorage().GetGenerationAsync(NodeId, CancellationToken.None));
    await cfg.ReportNodeConfigConsumer(new ReportNodeConfigConsumerRequest
    {
      ServerId = NodeId,
      ConsumerId = "vms",
      Generation = thirdGeneration,
    }, context);

    // A late stale report from the old process cannot lower the confirmation or restore its error.
    await cfg.ReportNodeConfigConsumer(new ReportNodeConfigConsumerRequest
    {
      ServerId = NodeId,
      ConsumerId = "vms",
      Generation = (ulong)first.Descriptor.Generation,
      Error = "old process still failing",
    }, context);
    var admitted = await cfg.GetNodeConfigCommandAdmission(new NodeConfigCommandAdmissionRequest
    {
      ServerId = NodeId,
      RequiredGeneration = thirdGeneration,
      ConsumerIds = { "vms", "vmsfs" },
    }, context);
    Assert.True(admitted.Allowed);
    Assert.Equal(thirdGeneration, admitted.ConfirmedGeneration);
    state = await cfg.GetNodeConfigApplyState(new Empty(), context);
    var current = state.Consumers.Single(c => c.ConsumerId == "vms");
    Assert.Equal(thirdGeneration, current.Generation);
    Assert.Equal(string.Empty, current.Error);

    // A report above the applied generation, for another node, or for an unknown consumer group
    // is refused; a command requiring an unconfirmed or future generation is blocked.
    Assert.False((await cfg.ReportNodeConfigConsumer(new ReportNodeConfigConsumerRequest
    {
      ServerId = NodeId,
      ConsumerId = "vms",
      Generation = thirdGeneration + 1,
    }, context)).Success);
    Assert.False((await cfg.ReportNodeConfigConsumer(new ReportNodeConfigConsumerRequest
    {
      ServerId = "another-node",
      ConsumerId = "vms",
      Generation = thirdGeneration,
    }, context)).Success);
    var unknown = await cfg.GetNodeConfigCommandAdmission(new NodeConfigCommandAdmissionRequest
    {
      ServerId = NodeId,
      RequiredGeneration = thirdGeneration,
      ConsumerIds = { "vms", "missing" },
    }, context);
    Assert.False(unknown.Allowed);
    Assert.Equal("missing", unknown.BlockedBy);
    var future = await cfg.GetNodeConfigCommandAdmission(new NodeConfigCommandAdmissionRequest
    {
      ServerId = NodeId,
      RequiredGeneration = thirdGeneration + 1,
    }, context);
    Assert.False(future.Allowed);
    Assert.Equal(thirdGeneration, future.AppliedGeneration);
  }

  [PostgresFact]
  public async Task Site_records_the_latest_node_observation_and_exposes_it_in_the_node_list()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);

    var reports = new NodeConfigReportStorage(site.Factory);
    var generations = new NodeConfigGenerationStorage(site.Factory);
    var nodes = new NodeRegistry(site.Factory, null!, NullLogger<NodeRegistry>.Instance);
    var dapr = new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build();
    var cfg = new CfgServiceImpl(
      null!, nodes, null!, null!, null!, null!, null!, dapr,
      new VmsCfgBusSettings("orderpubsub", "statestore"),
      null!, null!, null!, null!, null!, null!, null!,
      NullLogger<CfgServiceImpl>.Instance,
      nodeGenerations: generations,
      nodeReports: reports);
    var context = TestServerCallContext.Default;

    var authorityGeneration = await generations.GetGenerationAsync(NodeId, CancellationToken.None);
    Assert.True(authorityGeneration > 0);
    Assert.True((await cfg.ReportNodeConfigStatus(new ReportNodeConfigStatusRequest
    {
      ServerId = NodeId,
      Status = NodeConfigApplyStatuses.Applied,
      Detail = "last artifact was rejected",
      AppliedGeneration = 4,
      Consumers =
      {
        new NodeConfigConsumerStatus
        {
          ConsumerId = "vms",
          Generation = 4,
          Error = "camera 'camera-1' is unavailable",
        },
      },
    }, context)).Success);

    var listed = Assert.Single((await cfg.ListNodes(new Empty(), context)).Nodes);
    Assert.Equal(authorityGeneration, listed.ConfigAuthorityGeneration);
    Assert.Equal(NodeConfigApplyStatuses.Applied, listed.ConfigStatus);
    Assert.Equal("last artifact was rejected", listed.ConfigDetail);
    Assert.Equal(4UL, listed.ConfigAppliedGeneration);
    var listedConsumer = Assert.Single(listed.ConfigConsumers);
    Assert.Equal("vms", listedConsumer.ConsumerId);
    Assert.Equal(4UL, listedConsumer.Generation);
    Assert.Equal("camera 'camera-1' is unavailable", listedConsumer.Error);

    // A new heartbeat report replaces the consumer snapshot: a lost consumer is removed, not kept.
    Assert.True((await cfg.ReportNodeConfigStatus(new ReportNodeConfigStatusRequest
    {
      ServerId = NodeId,
      Status = NodeConfigApplyStatuses.Applied,
      AppliedGeneration = 5,
      Consumers =
      {
        new NodeConfigConsumerStatus { ConsumerId = "vms", Generation = 5 },
        new NodeConfigConsumerStatus { ConsumerId = "vmsfs", Generation = 4, Error = "disk busy" },
      },
    }, context)).Success);
    var stored = (await reports.GetAsync([NodeId], CancellationToken.None))[NodeId];
    Assert.Equal(5UL, stored.AppliedGeneration);
    Assert.Equal(2, stored.Consumers.Count);
    Assert.Equal(string.Empty, stored.Consumers.Single(c => c.ConsumerId == "vms").Error);
    Assert.Equal("disk busy", stored.Consumers.Single(c => c.ConsumerId == "vmsfs").Error);

    Assert.False((await reports.ReportAsync(
      "unregistered-node", NodeConfigApplyStatuses.Applied, string.Empty, 1, [], CancellationToken.None)).Success);
    Assert.False((await reports.ReportAsync(
      NodeId, "unknown", string.Empty, 1, [], CancellationToken.None)).Success);
  }

  private sealed class NoopDevicePurgeNotifier : IDevicePurgeNotifier
  {
    public Task NotifyAsync(string kind, string id, CancellationToken ct) => Task.CompletedTask;
  }

  private sealed class NoopDeviceConfigNotifier : IDeviceConfigNotifier
  {
    public List<(IReadOnlyList<string> CameraIds, IReadOnlyDictionary<string, string>? OldServers)> Moves { get; } = [];

    public Task NotifyAsync(
      string kind, string integration, IReadOnlyList<string> deviceIds,
      IReadOnlyList<string> containerIds, CancellationToken ct) => Task.CompletedTask;

    public Task NotifyCameraConfigAsync(
      IReadOnlyList<string> cameraIds,
      IReadOnlyDictionary<string, string>? oldServerIdsByCamera,
      CancellationToken ct)
    {
      Moves.Add((cameraIds, oldServerIdsByCamera));
      return Task.CompletedTask;
    }
  }

  [PostgresFact]
  public async Task Camera_move_waits_for_every_executor_stop_and_fences_old_revision()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    using var targetRoot = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var oldNodeDb = await TempDatabase.CreateAsync();
    await using var newNodeDb = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    const string targetNodeId = "node-apply-target";
    var targetIdentity = new NodeConfigLocalIdentity(
      targetNodeId, targetNodeId + "-fs", targetNodeId + "-onvif", targetNodeId + "-logger",
      string.Empty, string.Empty);
    var targetStorageId = Guid.NewGuid();
    var targetLocalStorageId = Guid.NewGuid();

    await site.ExecAsync("""
      INSERT INTO media_server_node (
        server_id, fs_id, onvif_id, logger_id, roi_id, analytics_id, name, active, configured)
      VALUES ($1, $2, $3, $4, '', '', $1, true, false);
      INSERT INTO link_membership (
        authority_id, member_id, membership_id, link_id, active, next_session_number,
        accepted_session_number, recipient_public_key)
      VALUES ($5, $1, $6, $7, true, 1, 0, $8);
      INSERT INTO storage (
        storage_id, root_path, reserved_bytes, disabled, owner_server_id, local_storage_id)
      VALUES ($9::uuid, $10, 1000, false, $1, $11::uuid);
      INSERT INTO integration_instance (
        integration_id, app_id, display_name, desired_state, managed_by)
      VALUES ('onvif', $3, $1, 'running', 'builtin'),
             ('onvif', $12, $13, 'running', 'builtin');
      INSERT INTO integration_instance_placement (app_id, deployment_node)
      VALUES ($3, $1), ($12, $13);
      UPDATE device SET instance_app_id = $12 WHERE id = $14::uuid;
      """, targetNodeId, targetIdentity.FsId, targetIdentity.OnvifId, targetIdentity.LoggerId,
      AuthorityId, MembershipId, LinkId, publicKey, targetStorageId.ToString(), targetRoot.Path,
      targetLocalStorageId.ToString(), fixture.Identity.OnvifId, NodeId, fixture.CameraId);

    var oldNode = await NodeFixture.CreateAsync(oldNodeDb, fixture.Identity, privateKey);
    var newNode = await NodeFixture.CreateAsync(newNodeDb, targetIdentity, privateKey);

    // PTZ master/slave bindings are node-local in the artifact; a camera bound to a master that
    // stays behind cannot move alone. The fixture has one such binding; clear it for this move.
    await site.ExecAsync(
      "DELETE FROM ptz_slave_binding WHERE slave_camera_id = $1::uuid;", fixture.CameraId);
    var moveNotifier = new NoopDeviceConfigNotifier();
    var moves = new CameraMoveService(
      site.Factory, moveNotifier, NullLogger<CameraMoveService>.Instance);
    var reports = new NodeConfigReportStorage(site.Factory);
    var generations = new NodeConfigGenerationStorage(site.Factory);
    var siteCfg = new CfgServiceImpl(
      null!, null!, null!, null!, null!, null!, null!, null!,
      new VmsCfgBusSettings("orderpubsub", "statestore"),
      null!, null!, null!, null!, null!, null!, null!,
      NullLogger<CfgServiceImpl>.Instance,
      nodeGenerations: generations,
      nodeReports: reports,
      cameraMoves: moves);
    var context = TestServerCallContext.Default;

    var siteProfile = DeploymentProfile.FromRole("site", null);
    var directStorage = new CameraStorage(
      site.Source, site.Factory, null!, null!, NullLogger<CameraStorage>.Instance, siteProfile);
    var directConfig = new CameraConfigService(
      directStorage,
      new NodeRegistry(site.Factory, directStorage, NullLogger<NodeRegistry>.Instance),
      new StorageDb(site.Factory), site.Factory, new NoopDeviceConfigNotifier(),
      NullLogger<CameraConfigService>.Instance, siteProfile);
    var directMove = await Assert.ThrowsAsync<RpcException>(() => directConfig.ConfigureCameraAsync(
      new CameraSetup { CameraId = fixture.CameraId, ServerId = targetNodeId, Name = "entrance" },
      CancellationToken.None));
    Assert.Contains("BeginCameraMove", directMove.Status.Detail);

    var initial = await fixture.PrepareAsync();
    var initialContent = await fixture.ContentAsync(initial, privateKey);
    await oldNode.ApplyAsync(initial);
    var oldAuthorityBefore = await site.CountAsync(
      "SELECT count(*) FROM node_config_generation WHERE server_id = $1;", NodeId);

    var started = await moves.BeginAsync(fixture.CameraId, targetNodeId, [], CancellationToken.None);
    Assert.Equal(CameraMovePhases.StoppingOld, started.Phase);
    Assert.Equal(2L, started.AssignmentRevision);
    Assert.Equal(targetStorageId.ToString(), Assert.Single(started.TargetStorageIds));
    Assert.Equal(3, started.RequiredExecutors.Count);
    Assert.Contains(NodeId, started.RequiredExecutors);
    Assert.Contains(NodeId + "-fs", started.RequiredExecutors);
    Assert.Contains(NodeId + "-onvif", started.RequiredExecutors);
    var oldAuthorityDuringStop = await site.CountAsync(
      "SELECT count(*) FROM node_config_generation WHERE server_id = $1;", NodeId);
    Assert.True(oldAuthorityDuringStop > oldAuthorityBefore);
    Assert.Equal(NodeId, await site.ScalarAsync(
      "SELECT server_id FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(2L, await site.ScalarAsync(
      "SELECT assignment_revision FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));

    // The old Node receives the stop barrier: the camera is hidden from the read contract and
    // every required executor must report before the Site may switch.
    var stopArtifact = await fixture.PrepareAsync();
    var stopContent = await fixture.ContentAsync(stopArtifact, privateKey);
    var stop = Assert.Single(stopContent.AssignmentStops);
    Assert.Equal(started.MoveId.ToString(), stop.MoveId);
    Assert.Equal(2UL, stop.AssignmentRevision);
    Assert.Equal(3, stop.RequiredExecutors.Count);
    await oldNode.ApplyAsync(stopArtifact);
    var fence = await oldNodeDb.SingleRowAsync(
      "SELECT revision, stop_move_id::text, stop_revision FROM node_camera_assignment_fence WHERE camera_id = $1::uuid;",
      fixture.CameraId);
    Assert.Equal(2L, fence[0]);
    Assert.Equal(started.MoveId.ToString(), fence[1]);
    Assert.Equal(2L, fence[2]);
    Assert.Null(await new DeviceRegistryStorage(oldNodeDb.Source, oldNodeDb.Factory)
      .GetAsync(fixture.CameraId, CancellationToken.None));
    var oldDevices = await new DeviceRegistryStorage(oldNodeDb.Source, oldNodeDb.Factory).ListAsync(
      "camera", "onvif", NodeId, string.Empty, string.Empty, false, false, "id", 100, string.Empty,
      CancellationToken.None);
    Assert.DoesNotContain(oldDevices.Rows, row => row.Device.Id == fixture.CameraId);

    // A reissued old snapshot at a newer generation is refused by the durable fence.
    var staleGeneration = stopArtifact.Descriptor.Generation + 10;
    var staleContent = initialContent with { Generation = staleGeneration };
    var stalePlaintext = JsonSerializer.SerializeToUtf8Bytes(staleContent);
    var staleSha = Convert.ToHexString(SHA256.HashData(stalePlaintext)).ToLowerInvariant();
    var staleAd = NodeConfigArtifactCipher.AssociatedData(
      initial.Descriptor.AuthorityId, initial.Descriptor.MembershipId, NodeId,
      staleGeneration, initial.Descriptor.SchemaVersion, stalePlaintext.LongLength, staleSha);
    var staleEnvelope = NodeConfigArtifactCipher.Encrypt(stalePlaintext, publicKey, staleAd);
    var staleArtifact = new NodeConfigArtifactDownload(
      new NodeConfigArtifactInfo(
        initial.Descriptor.AuthorityId, initial.Descriptor.MembershipId, NodeId,
        staleGeneration, initial.Descriptor.SchemaVersion, stalePlaintext.LongLength, staleSha,
        staleEnvelope.WrappedKey, staleEnvelope.Nonce, staleEnvelope.Ciphertext.LongLength),
      staleEnvelope.Ciphertext);
    await AssertRejected(() => oldNode.ApplyAsync(staleArtifact), "assignment revision");

    var nodeAssignments = new NodeCameraAssignmentService(oldNodeDb.Factory);
    // Facts carry the assignment revision: the old assignment's tail (revision 1) is accepted
    // while the stop drains, the new revision is not this node's.
    Assert.True((await nodeAssignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 1, CancellationToken.None)).Allowed);
    var notOwnedYet = await nodeAssignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 2, CancellationToken.None);
    Assert.False(notOwnedYet.Allowed);
    Assert.Contains("stopping", notOwnedYet.Reason);
    var nodeStops = await nodeAssignments.ListAsync(NodeId, CancellationToken.None);
    var nodeStop = Assert.Single(nodeStops);
    Assert.False(nodeStop.Complete);
    Assert.True((await nodeAssignments.ReportAsync(
      NodeId, started.MoveId, fixture.CameraId, 2, NodeId, string.Empty, CancellationToken.None)).Success);
    Assert.True((await nodeAssignments.ReportAsync(
      NodeId, started.MoveId, fixture.CameraId, 2, NodeId + "-fs", string.Empty,
      CancellationToken.None)).Success);
    Assert.False((await nodeAssignments.ListAsync(NodeId, CancellationToken.None))[0].Complete);
    Assert.True((await nodeAssignments.ReportAsync(
      NodeId, started.MoveId, fixture.CameraId, 2, NodeId + "-onvif", string.Empty,
      CancellationToken.None)).Success);
    Assert.True((await nodeAssignments.ListAsync(NodeId, CancellationToken.None))[0].Complete);

    // The Site does not switch with only part of the executors, even when the report says complete.
    var partial = new CameraAssignmentStopState
    {
      MoveId = started.MoveId.ToString(),
      CameraId = fixture.CameraId,
      AssignmentRevision = 2,
      ServerId = NodeId,
      Complete = true,
    };
    partial.RequiredExecutors.AddRange(started.RequiredExecutors);
    partial.Executors.Add(new CameraAssignmentExecutorStopState
    {
      ExecutorId = NodeId, Error = string.Empty,
    });
    partial.Executors.Add(new CameraAssignmentExecutorStopState
    {
      ExecutorId = NodeId + "-fs", Error = string.Empty,
    });
    Assert.True((await siteCfg.ReportNodeConfigStatus(new ReportNodeConfigStatusRequest
    {
      ServerId = NodeId,
      Status = NodeConfigApplyStatuses.Applied,
      AppliedGeneration = (ulong)stopArtifact.Descriptor.Generation,
      AssignmentStops = { partial },
    }, context)).Success);
    var pending = (await moves.GetAsync(started.MoveId, null, CancellationToken.None))!;
    Assert.Equal(CameraMovePhases.StoppingOld, pending.Phase);
    Assert.Equal(NodeId, await site.ScalarAsync(
      "SELECT server_id FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));

    // Heartbeat expiry is not a timer: the operation stays pending until the last executor confirms.
    var complete = new CameraAssignmentStopState
    {
      MoveId = started.MoveId.ToString(),
      CameraId = fixture.CameraId,
      AssignmentRevision = 2,
      ServerId = NodeId,
      Complete = true,
    };
    complete.RequiredExecutors.AddRange(started.RequiredExecutors);
    foreach (var executorId in started.RequiredExecutors)
    {
      complete.Executors.Add(new CameraAssignmentExecutorStopState
      {
        ExecutorId = executorId, Error = string.Empty,
      });
    }
    Assert.True((await siteCfg.ReportNodeConfigStatus(new ReportNodeConfigStatusRequest
    {
      ServerId = NodeId,
      Status = NodeConfigApplyStatuses.Applied,
      AppliedGeneration = (ulong)stopArtifact.Descriptor.Generation,
      AssignmentStops = { complete },
    }, context)).Success);
    var completed = (await moves.GetAsync(started.MoveId, null, CancellationToken.None))!;
    Assert.Equal(CameraMovePhases.Completed, completed.Phase);
    Assert.Contains(moveNotifier.Moves, call =>
      call.CameraIds.Contains(fixture.CameraId)
      && call.OldServers is not null
      && call.OldServers.TryGetValue(fixture.CameraId, out var old) && old == NodeId);
    var moved = await site.SingleRowAsync(
      "SELECT server_id, assignment_revision FROM camera_setup WHERE camera_id = $1::uuid;",
      fixture.CameraId);
    Assert.Equal(targetNodeId, moved[0]);
    Assert.Equal(2L, moved[1]);
    Assert.Equal(targetStorageId.ToString(), await site.ScalarAsync(
      "SELECT storage_id::text FROM camera_storage WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(targetIdentity.OnvifId, await site.ScalarAsync(
      "SELECT instance_app_id FROM device WHERE id = $1::uuid;", fixture.CameraId));
    // Read through the fixture helper to keep the assertions independent of raw reader details.
    Assert.Equal(0L, await site.CountAsync(
      "SELECT count(*) FROM device_purge_barrier WHERE device_id = $1::uuid;", fixture.CameraId));
    Assert.Equal("active", await site.ScalarAsync(
      "SELECT status FROM device WHERE id = $1::uuid;", fixture.CameraId));
    var intervalRows = new List<object?[]>();
    await using (var command = site.Source.CreateCommand("""
      SELECT server_id, fs_id, from_revision, to_revision
      FROM camera_assignment_interval
      WHERE camera_id = $1::uuid ORDER BY from_revision;
      """))
    {
      command.Parameters.AddWithValue(fixture.CameraId);
      await using var reader = await command.ExecuteReaderAsync();
      while (await reader.ReadAsync())
      {
        intervalRows.Add([
          reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
          reader.IsDBNull(3) ? null : reader.GetInt64(3),
        ]);
      }
    }
    Assert.Equal(2, intervalRows.Count);
    Assert.Equal(NodeId, intervalRows[0][0]);
    Assert.Equal(NodeId + "-fs", intervalRows[0][1]);
    Assert.Equal(1L, intervalRows[0][2]);
    Assert.Equal(2L, intervalRows[0][3]);
    Assert.Equal(targetNodeId, intervalRows[1][0]);
    Assert.Equal(targetNodeId + "-fs", intervalRows[1][1]);
    Assert.Equal(2L, intervalRows[1][2]);
    Assert.Null(intervalRows[1][3]);

    // The old Node's next slice removes the camera but keeps its durable fence; the new Node's
    // slice is the first one that contains the camera at the new revision.
    var oldAfterSwitch = await fixture.PrepareAsync();
    var oldAfterContent = await fixture.ContentAsync(oldAfterSwitch, privateKey);
    Assert.DoesNotContain(oldAfterContent.Cameras, c => c.CameraId == fixture.CameraId);
    Assert.Empty(oldAfterContent.AssignmentStops);
    Assert.Contains(oldAfterContent.AssignmentFences,
      f => f.CameraId == fixture.CameraId && f.AssignmentRevision == 2);
    await oldNode.ApplyAsync(oldAfterSwitch);
    Assert.Equal(0L, await oldNodeDb.CountAsync(
      "SELECT count(*) FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    var fenced = await oldNodeDb.SingleRowAsync(
      "SELECT revision, stop_move_id FROM node_camera_assignment_fence WHERE camera_id = $1::uuid;",
      fixture.CameraId);
    Assert.Equal(2L, fenced[0]);
    Assert.Null(fenced[1]);
    var oldRevisionAfterMove = await nodeAssignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 1, CancellationToken.None);
    Assert.False(oldRevisionAfterMove.Allowed);
    Assert.Contains("durable fence", oldRevisionAfterMove.Reason);
    Assert.False((await nodeAssignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 2, CancellationToken.None)).Allowed);
    await AssertRejected(() => oldNode.ApplyAsync(staleArtifact), "assignment revision");

    var newArtifact = await site.ArtifactsForSite()
      .PrepareDownloadAsync(targetNodeId, CancellationToken.None);
    var newContent = await fixture.ContentAsync(newArtifact, privateKey);
    var newCamera = Assert.Single(newContent.Cameras, c => c.CameraId == fixture.CameraId);
    Assert.Equal(targetNodeId, newCamera.ServerId);
    Assert.Equal(2UL, newCamera.AssignmentRevision);
    var newReport = await newNode.ApplyAsync(newArtifact);
    Assert.Equal(NodeConfigApplyOutcome.Applied, newReport.Outcome);
    Assert.Equal(targetNodeId, await newNodeDb.ScalarAsync(
      "SELECT server_id FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(2L, await newNodeDb.ScalarAsync(
      "SELECT assignment_revision FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(targetLocalStorageId.ToString(), await newNodeDb.ScalarAsync(
      "SELECT storage_id::text FROM camera_storage WHERE camera_id = $1::uuid;", fixture.CameraId));

    // Cancelling an unfinished move is a new declaration at a newer revision; the old node's
    // stop is released only by that newer declaration.
    var back = await moves.BeginAsync(fixture.CameraId, NodeId, null, CancellationToken.None);
    Assert.Equal(3L, back.AssignmentRevision);
    var cancelled = await moves.CancelAsync(back.MoveId, CancellationToken.None);
    Assert.Equal(CameraMovePhases.Cancelled, cancelled.Phase);
    var afterCancel = await site.SingleRowAsync(
      "SELECT server_id, assignment_revision FROM camera_setup WHERE camera_id = $1::uuid;",
      fixture.CameraId);
    Assert.Equal(targetNodeId, afterCancel[0]);
    Assert.Equal(4L, afterCancel[1]);
    var nextStart = await moves.BeginAsync(fixture.CameraId, NodeId, [], CancellationToken.None);
    Assert.Equal(CameraMovePhases.StoppingOld, nextStart.Phase);
    Assert.Equal(5L, nextStart.AssignmentRevision);

    // A newer move declaration supersedes an unfinished one after inspecting its phase; the old
    // operation is cancelled and the camera advances past its revision.
    var replacement = await moves.BeginAsync(fixture.CameraId, NodeId, [], CancellationToken.None);
    Assert.Equal(CameraMovePhases.StoppingOld, replacement.Phase);
    Assert.Equal(7L, replacement.AssignmentRevision);
    var superseded = (await moves.GetAsync(nextStart.MoveId, null, CancellationToken.None))!;
    Assert.Equal(CameraMovePhases.Cancelled, superseded.Phase);
    Assert.Equal(7L, await site.ScalarAsync(
      "SELECT assignment_revision FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
  }

  [PostgresFact]
  public async Task Trash_and_move_serialize_and_an_active_move_refuses_trash_without_invalidating_the_slice()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    using var targetRoot = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    const string targetNodeId = "node-trash-target";
    await AddTargetNodeAsync(site, targetNodeId, publicKey, targetRoot.Path);
    await AddOnvifInstanceAsync(site, OnvifIntegration, fixture.Identity.OnvifId, "old-onvif", NodeId);
    await AddOnvifInstanceAsync(
      site, OnvifIntegration, targetNodeId + "-onvif", "target-onvif", targetNodeId);
    await BindCameraAsync(site, fixture.CameraId, fixture.Identity.OnvifId);
    await site.ExecAsync(
      "DELETE FROM ptz_slave_binding WHERE slave_camera_id = $1::uuid;", fixture.CameraId);
    var secondCameraId = await AddOtherCameraAsync(site, NodeId, "second");
    var moves = CreateMoves(site);
    var devices = CreateDevices(site);

    // A move in flight holds the camera ownership lock while its operation row is not yet visible:
    // a trash must wait for that lock instead of changing the camera behind the move.
    var heldMoveId = Guid.NewGuid();
    await using (var holder = await site.Source.OpenConnectionAsync())
    await using (var holdTx = await holder.BeginTransactionAsync())
    {
      await StorageLocks.AcquireCameraAsync(holder, holdTx, fixture.CameraId, default);
      await InsertActiveMoveAsync(holder, holdTx, heldMoveId, fixture.CameraId, NodeId, targetNodeId);
      var trash = devices.TrashAsync(fixture.CameraId, CancellationToken.None);
      var blocked = await WaitUntilBlockedOnLockAsync(
        site, "camera_storage_ownership", fixture.CameraId, trash);
      await holdTx.CommitAsync();
      Assert.True(blocked, "trash did not wait on the camera ownership lock");
      var refused = await Assert.ThrowsAsync<RpcException>(() => trash);
      Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
      Assert.Contains(heldMoveId.ToString(), refused.Status.Detail);
      Assert.Contains("cancel", refused.Status.Detail, StringComparison.OrdinalIgnoreCase);
    }
    Assert.Equal("active", await site.ScalarAsync(
      "SELECT status FROM device WHERE id = $1::uuid;", fixture.CameraId));
    await site.ExecAsync(
      "DELETE FROM camera_move_operation WHERE move_id = $1::uuid;", heldMoveId.ToString());

    // The real move enters stopping_old; trash refuses before changing the status, and the old
    // node's slice still carries the camera, its stop and the untouched second camera.
    var started = await moves.BeginAsync(fixture.CameraId, targetNodeId, [], CancellationToken.None);
    Assert.Equal(CameraMovePhases.StoppingOld, started.Phase);
    var refusedActive = await Assert.ThrowsAsync<RpcException>(() =>
      devices.TrashAsync(fixture.CameraId, CancellationToken.None));
    Assert.Equal(StatusCode.FailedPrecondition, refusedActive.StatusCode);
    Assert.Contains(started.MoveId.ToString(), refusedActive.Status.Detail);
    Assert.Contains("cancel", refusedActive.Status.Detail, StringComparison.OrdinalIgnoreCase);
    Assert.Equal("active", await site.ScalarAsync(
      "SELECT status FROM device WHERE id = $1::uuid;", fixture.CameraId));
    var slice = await ValidatedArtifactContentAsync(
      site, fixture, NodeId, fixture.Identity, privateKey);
    Assert.Contains(slice.Cameras, camera => camera.CameraId == fixture.CameraId);
    Assert.Contains(slice.Cameras, camera => camera.CameraId == secondCameraId);
    Assert.Contains(slice.AssignmentStops, stop =>
      stop.MoveId == started.MoveId.ToString()
      && stop.CameraId == fixture.CameraId
      && stop.AssignmentRevision == 2);

    // The other order leaves the camera trashed and the move refuses to start.
    await devices.TrashAsync(secondCameraId, CancellationToken.None);
    var refusedBegin = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      moves.BeginAsync(secondCameraId, targetNodeId, [], CancellationToken.None));
    Assert.Contains("not active", refusedBegin.Message);
  }

  [PostgresFact]
  public async Task Move_requires_the_bound_onvif_instance_to_match_the_integration_and_be_placed_on_target()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    using var targetRoot = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    const string targetNodeId = "node-placement-target";
    const string targetOnvifId = targetNodeId + "-onvif";
    await AddTargetNodeAsync(site, targetNodeId, publicKey, targetRoot.Path);
    await AddOnvifInstanceAsync(site, OnvifIntegration, fixture.Identity.OnvifId, "old-onvif", NodeId);
    await AddOnvifInstanceAsync(site, OnvifIntegration, targetOnvifId, "target-onvif", null);
    await BindCameraAsync(site, fixture.CameraId, fixture.Identity.OnvifId);
    await site.ExecAsync(
      "DELETE FROM ptz_slave_binding WHERE slave_camera_id = $1::uuid;", fixture.CameraId);
    var moves = CreateMoves(site);

    var unplaced = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      moves.BeginAsync(fixture.CameraId, targetNodeId, [], CancellationToken.None));
    Assert.Contains(targetNodeId, unplaced.Message);
    Assert.Contains("placed", unplaced.Message, StringComparison.OrdinalIgnoreCase);
    Assert.Equal(0L, await site.CountAsync(
      "SELECT count(*) FROM camera_move_operation WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(NodeId, await site.ScalarAsync(
      "SELECT server_id FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(1L, await site.ScalarAsync(
      "SELECT assignment_revision FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));

    await site.ExecAsync("""
      INSERT INTO integration_instance_placement (app_id, deployment_node)
      VALUES ($1, $2);
      """, targetOnvifId, targetNodeId);
    await site.ExecAsync(
      "UPDATE integration_instance SET integration_id = $1 WHERE app_id = $2;",
      AdapterIntegration, targetOnvifId);
    var foreignIntegration = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      moves.BeginAsync(fixture.CameraId, targetNodeId, [], CancellationToken.None));
    Assert.Contains("placed", foreignIntegration.Message, StringComparison.OrdinalIgnoreCase);
    Assert.Equal(0L, await site.CountAsync(
      "SELECT count(*) FROM camera_move_operation WHERE camera_id = $1::uuid;", fixture.CameraId));

    await site.ExecAsync(
      "UPDATE integration_instance SET integration_id = $1 WHERE app_id = $2;",
      OnvifIntegration, targetOnvifId);
    var started = await moves.BeginAsync(fixture.CameraId, targetNodeId, [], CancellationToken.None);
    Assert.Equal(CameraMovePhases.StoppingOld, started.Phase);
  }

  [PostgresFact]
  public async Task Move_rechecks_the_target_storage_under_the_lock_before_the_last_ack_switches_ownership()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    using var targetRoot = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    const string targetNodeId = "node-storage-target";
    var targetIdentity = new NodeConfigLocalIdentity(
      targetNodeId, targetNodeId + "-fs", targetNodeId + "-onvif", targetNodeId + "-logger",
      string.Empty, string.Empty);
    var targetStorageId = await AddTargetNodeAsync(site, targetNodeId, publicKey, targetRoot.Path);
    await AddOnvifInstanceAsync(site, OnvifIntegration, fixture.Identity.OnvifId, "old-onvif", NodeId);
    await AddOnvifInstanceAsync(
      site, OnvifIntegration, targetIdentity.OnvifId, "target-onvif", targetNodeId);
    await BindCameraAsync(site, fixture.CameraId, fixture.Identity.OnvifId);
    await site.ExecAsync(
      "DELETE FROM ptz_slave_binding WHERE slave_camera_id = $1::uuid;", fixture.CameraId);
    var moves = CreateMoves(site);
    var started = await moves.BeginAsync(fixture.CameraId, targetNodeId, [], CancellationToken.None);
    Assert.Equal(CameraMovePhases.StoppingOld, started.Phase);

    // The volume is disabled in a transaction holding its ownership lock. The switch must wait
    // for that lock and re-read the volume after acquiring it, not trust its pre-lock check.
    Task report;
    await using (var holder = await site.Source.OpenConnectionAsync())
    await using (var holdTx = await holder.BeginTransactionAsync())
    {
      await StorageLocks.AcquireStoragesAsync(
        holder, holdTx, [targetStorageId.ToString("D")], default);
      await using (var disable = new NpgsqlCommand(
        "UPDATE storage SET disabled = true WHERE storage_id = $1::uuid;", holder, holdTx))
      {
        disable.Parameters.AddWithValue(targetStorageId.ToString("D"));
        await disable.ExecuteNonQueryAsync();
      }
      report = moves.RecordNodeReportAsync(
        NodeId, [CompleteStopReport(started)], CancellationToken.None);
      var blocked = await WaitUntilBlockedOnLockAsync(
        site, "storage_ownership", targetStorageId.ToString("D"), report);
      await holdTx.CommitAsync();
      Assert.True(blocked, "the final switch did not wait on the target storage ownership lock");
    }
    await report;

    var failed = (await moves.GetAsync(started.MoveId, null, CancellationToken.None))!;
    Assert.Equal(CameraMovePhases.Failed, failed.Phase);
    Assert.Contains(targetStorageId.ToString("D"), failed.Detail);
    Assert.Contains("disabled", failed.Detail, StringComparison.OrdinalIgnoreCase);
    Assert.Equal(NodeId, await site.ScalarAsync(
      "SELECT server_id FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(2L, await site.ScalarAsync(
      "SELECT assignment_revision FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(0L, await site.CountAsync(
      "SELECT count(*) FROM camera_storage WHERE camera_id = $1::uuid AND storage_id = $2::uuid;",
      fixture.CameraId, targetStorageId.ToString("D")));
    Assert.Equal(NodeId, await site.ScalarAsync("""
      SELECT server_id FROM camera_assignment_interval
      WHERE camera_id = $1::uuid AND to_revision IS NULL;
      """, fixture.CameraId));
    var oldSlice = await ValidatedArtifactContentAsync(
      site, fixture, NodeId, fixture.Identity, privateKey);
    Assert.Contains(oldSlice.Cameras, camera => camera.CameraId == fixture.CameraId);
    Assert.Empty(oldSlice.AssignmentStops);
    var targetSlice = await ValidatedArtifactContentAsync(
      site, fixture, targetNodeId, targetIdentity, privateKey);
    Assert.DoesNotContain(targetSlice.Cameras, camera => camera.CameraId == fixture.CameraId);
  }

  [PostgresFact]
  public async Task A_move_that_fails_after_stop_keeps_the_source_as_sole_writer_and_cancels_at_a_new_revision()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    using var targetRoot = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    const string targetNodeId = "node-cancel-target";
    const string targetOnvifId = targetNodeId + "-onvif";
    await AddTargetNodeAsync(site, targetNodeId, publicKey, targetRoot.Path);
    await AddOnvifInstanceAsync(site, OnvifIntegration, fixture.Identity.OnvifId, "old-onvif", NodeId);
    await AddOnvifInstanceAsync(site, OnvifIntegration, targetOnvifId, "target-onvif", targetNodeId);
    await BindCameraAsync(site, fixture.CameraId, fixture.Identity.OnvifId);
    await site.ExecAsync(
      "DELETE FROM ptz_slave_binding WHERE slave_camera_id = $1::uuid;", fixture.CameraId);
    var moves = CreateMoves(site);
    var started = await moves.BeginAsync(fixture.CameraId, targetNodeId, [], CancellationToken.None);
    Assert.Equal(CameraMovePhases.StoppingOld, started.Phase);

    await site.ExecAsync(
      "DELETE FROM integration_instance_placement WHERE app_id = $1;", targetOnvifId);
    await moves.RecordNodeReportAsync(
      NodeId, [CompleteStopReport(started)], CancellationToken.None);
    var failed = (await moves.GetAsync(started.MoveId, null, CancellationToken.None))!;
    Assert.Equal(CameraMovePhases.Failed, failed.Phase);
    Assert.Contains("placed", failed.Detail, StringComparison.OrdinalIgnoreCase);
    Assert.Equal(NodeId, await site.ScalarAsync(
      "SELECT server_id FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(2L, await site.ScalarAsync(
      "SELECT assignment_revision FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(fixture.Identity.OnvifId, await site.ScalarAsync(
      "SELECT instance_app_id FROM device WHERE id = $1::uuid;", fixture.CameraId));

    var cancelled = await moves.CancelAsync(started.MoveId, CancellationToken.None);
    Assert.Equal(CameraMovePhases.Cancelled, cancelled.Phase);
    Assert.NotNull(cancelled.CancelledAt);
    Assert.Equal(NodeId, await site.ScalarAsync(
      "SELECT server_id FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(3L, await site.ScalarAsync(
      "SELECT assignment_revision FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(NodeId, await site.ScalarAsync("""
      SELECT server_id FROM camera_assignment_interval
      WHERE camera_id = $1::uuid AND to_revision IS NULL;
      """, fixture.CameraId));
    var oldSlice = await ValidatedArtifactContentAsync(
      site, fixture, NodeId, fixture.Identity, privateKey);
    var camera = Assert.Single(oldSlice.Cameras, item => item.CameraId == fixture.CameraId);
    Assert.Equal(3UL, camera.AssignmentRevision);
    Assert.Empty(oldSlice.AssignmentStops);
  }

  [PostgresFact]
  public async Task Skipped_revision_and_a_move_with_a_skipped_generation_admit_only_the_actual_local_tail()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    using var targetRoot = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var oldNodeDb = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    const string targetNodeId = "node-apply-target";
    var targetIdentity = new NodeConfigLocalIdentity(
      targetNodeId, targetNodeId + "-fs", targetNodeId + "-onvif", targetNodeId + "-logger",
      string.Empty, string.Empty);
    var targetStorageId = Guid.NewGuid();
    var targetLocalStorageId = Guid.NewGuid();

    await site.ExecAsync("""
      INSERT INTO media_server_node (
        server_id, fs_id, onvif_id, logger_id, roi_id, analytics_id, name, active, configured)
      VALUES ($1, $2, $3, $4, '', '', $1, true, false);
      INSERT INTO link_membership (
        authority_id, member_id, membership_id, link_id, active, next_session_number,
        accepted_session_number, recipient_public_key)
      VALUES ($5, $1, $6, $7, true, 1, 0, $8);
      INSERT INTO storage (
        storage_id, root_path, reserved_bytes, disabled, owner_server_id, local_storage_id)
      VALUES ($9::uuid, $10, 1000, false, $1, $11::uuid);
      INSERT INTO integration_instance (
        integration_id, app_id, display_name, desired_state, managed_by)
      VALUES ('onvif', $3, $1, 'running', 'builtin'),
             ('onvif', $12, $13, 'running', 'builtin');
      INSERT INTO integration_instance_placement (app_id, deployment_node)
      VALUES ($3, $1), ($12, $13);
      UPDATE device SET instance_app_id = $12 WHERE id = $14::uuid;
      """, targetNodeId, targetIdentity.FsId, targetIdentity.OnvifId, targetIdentity.LoggerId,
      AuthorityId, MembershipId, LinkId, publicKey, targetStorageId.ToString(), targetRoot.Path,
      targetLocalStorageId.ToString(), fixture.Identity.OnvifId, NodeId, fixture.CameraId);
    await site.ExecAsync(
      "DELETE FROM ptz_slave_binding WHERE slave_camera_id = $1::uuid;", fixture.CameraId);

    var oldNode = await NodeFixture.CreateAsync(oldNodeDb, fixture.Identity, privateKey);
    var moves = new CameraMoveService(
      site.Factory, new NoopDeviceConfigNotifier(), NullLogger<CameraMoveService>.Instance);
    await oldNode.ApplyAsync(await fixture.PrepareAsync());

    // rev1 -> rev3 with no stop slice applied in between: the cancelled move rev2 never reached
    // the old Node, so its actual previous local revision is still 1.
    var firstMove = await moves.BeginAsync(fixture.CameraId, targetNodeId, [], CancellationToken.None);
    Assert.Equal(2L, firstMove.AssignmentRevision);
    var cancelledFirst = await moves.CancelAsync(firstMove.MoveId, CancellationToken.None);
    Assert.Equal(CameraMovePhases.Cancelled, cancelledFirst.Phase);
    var thirdArtifact = await fixture.PrepareAsync();
    var thirdContent = await fixture.ContentAsync(thirdArtifact, privateKey);
    var thirdCamera = Assert.Single(thirdContent.Cameras, c => c.CameraId == fixture.CameraId);
    Assert.Equal(3UL, thirdCamera.AssignmentRevision);
    Assert.Empty(thirdContent.AssignmentStops);
    await oldNode.ApplyAsync(thirdArtifact);
    Assert.Equal(3L, await oldNodeDb.ScalarAsync(
      "SELECT assignment_revision FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));

    var assignments = new NodeCameraAssignmentService(oldNodeDb.Factory);
    var firstTail = Assert.Single(await assignments.ListTailsAsync(NodeId, CancellationToken.None));
    Assert.Equal(Guid.Parse(fixture.CameraId), firstTail.CameraId);
    Assert.Equal(1L, firstTail.AssignmentRevision);
    Assert.True((await assignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 1, isFinal: true, CancellationToken.None)).Allowed);
    var openTail = await assignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 1, isFinal: false, CancellationToken.None);
    Assert.False(openTail.Allowed);
    Assert.Contains("only final facts", openTail.Reason);
    Assert.False((await assignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 2, isFinal: true, CancellationToken.None)).Allowed);
    Assert.True((await assignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 3, isFinal: false, CancellationToken.None)).Allowed);

    Assert.True((await assignments.ReportTailDrainedAsync(
      NodeId, fixture.CameraId, 1, CancellationToken.None)).Success);
    Assert.Empty(await assignments.ListTailsAsync(NodeId, CancellationToken.None));
    Assert.False((await assignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 1, isFinal: true, CancellationToken.None)).Allowed);

    // Repeat the move with skipped generations: rev4 stop never applied, cancelled to rev5, then a
    // new move at rev6. The old Node's writer still has rev3; rev5 is not this Node's fact.
    var skippedFirst = await moves.BeginAsync(
      fixture.CameraId, targetNodeId, [], CancellationToken.None);
    Assert.Equal(4L, skippedFirst.AssignmentRevision);
    await moves.CancelAsync(skippedFirst.MoveId, CancellationToken.None);
    var skippedMove = await moves.BeginAsync(
      fixture.CameraId, targetNodeId, [], CancellationToken.None);
    Assert.Equal(6L, skippedMove.AssignmentRevision);
    var stopArtifact = await fixture.PrepareAsync();
    await oldNode.ApplyAsync(stopArtifact);

    var secondTail = Assert.Single(await assignments.ListTailsAsync(NodeId, CancellationToken.None));
    Assert.Equal(Guid.Parse(fixture.CameraId), secondTail.CameraId);
    Assert.Equal(3L, secondTail.AssignmentRevision);
    Assert.True((await assignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 3, isFinal: true, CancellationToken.None)).Allowed);
    var nonFinalSecondTail = await assignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 3, isFinal: false, CancellationToken.None);
    Assert.False(nonFinalSecondTail.Allowed);
    Assert.Contains("only final facts", nonFinalSecondTail.Reason);
    Assert.False((await assignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 5, isFinal: true, CancellationToken.None)).Allowed);
    var stopping = await assignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 6, isFinal: true, CancellationToken.None);
    Assert.False(stopping.Allowed);
    Assert.Contains("stopping", stopping.Reason);

    foreach (var executorId in skippedMove.RequiredExecutors)
    {
      Assert.True((await assignments.ReportAsync(
        NodeId, skippedMove.MoveId, fixture.CameraId, 6, executorId, string.Empty,
        CancellationToken.None)).Success);
    }
    Assert.Empty(await assignments.ListTailsAsync(NodeId, CancellationToken.None));
    var oldAfterStop = await assignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 3, isFinal: true, CancellationToken.None);
    Assert.False(oldAfterStop.Allowed);
    Assert.Contains("older than", oldAfterStop.Reason);
  }

  [PostgresFact]
  public async Task Trash_keeps_the_actual_local_revision_for_final_facts_until_drain_and_tombstone_wins()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);
    await nodeFixture.ApplyAsync(await fixture.PrepareAsync());
    Assert.Equal(1L, await node.ScalarAsync(
      "SELECT assignment_revision FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));

    await CreateDevices(site).TrashAsync(fixture.CameraId, CancellationToken.None);
    var trashArtifact = await fixture.PrepareAsync();
    var trashContent = await fixture.ContentAsync(trashArtifact, privateKey);
    Assert.DoesNotContain(trashContent.Cameras, c => c.CameraId == fixture.CameraId);
    await nodeFixture.ApplyAsync(trashArtifact);
    Assert.Equal(0L, await node.CountAsync(
      "SELECT count(*) FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));

    var assignments = new NodeCameraAssignmentService(node.Factory);
    var nodeCfg = NodeAssignmentCfg(assignments);
    var listedTails = await nodeCfg.ListCameraAssignmentTails(
      new Empty(), TestServerCallContext.Default);
    var listedTail = Assert.Single(listedTails.Tails);
    Assert.Equal(fixture.CameraId, listedTail.CameraId);
    Assert.Equal(1UL, listedTail.AssignmentRevision);
    var tail = Assert.Single(await assignments.ListTailsAsync(NodeId, CancellationToken.None));
    Assert.Equal(Guid.Parse(fixture.CameraId), tail.CameraId);
    Assert.Equal(1L, tail.AssignmentRevision);
    Assert.True((await assignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 1, isFinal: true, CancellationToken.None)).Allowed);
    var nonFinal = await assignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 1, isFinal: false, CancellationToken.None);
    Assert.False(nonFinal.Allowed);
    Assert.Contains("only final facts", nonFinal.Reason);
    Assert.False((await assignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 2, isFinal: true, CancellationToken.None)).Allowed);

    // The waiting admission survives a restart; a purge tombstone takes priority over it.
    var reopened = NodeFixture.Reopen(node, fixture.Identity, privateKey);
    var reopenedAssignments = new NodeCameraAssignmentService(reopened.Db.Factory);
    Assert.Single(await reopenedAssignments.ListTailsAsync(NodeId, CancellationToken.None));
    Assert.True((await reopenedAssignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 1, isFinal: true, CancellationToken.None)).Allowed);
    await node.ExecAsync("""
      INSERT INTO node_device_purge_tombstone (
        device_id, kind, device_generation, assignment_revision, required_executors)
      VALUES ($1::uuid, 'camera', $2::uuid, 1, ARRAY['node-apply']);
      """, fixture.CameraId, Guid.NewGuid().ToString());
    var purged = await reopenedAssignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 1, isFinal: true, CancellationToken.None);
    Assert.False(purged.Allowed);
    Assert.Contains("purged", purged.Reason);
    await node.ExecAsync(
      "DELETE FROM node_device_purge_tombstone WHERE device_id = $1::uuid;", fixture.CameraId);
    Assert.True((await reopenedAssignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 1, isFinal: true, CancellationToken.None)).Allowed);

    var drained = await NodeAssignmentCfg(reopenedAssignments).ReportCameraAssignmentTailDrained(
      new ReportCameraAssignmentTailDrainedRequest
      {
        ServerId = NodeId,
        CameraId = fixture.CameraId,
        AssignmentRevision = 1,
      }, TestServerCallContext.Default);
    Assert.True(drained.Success);
    Assert.Empty(await reopenedAssignments.ListTailsAsync(NodeId, CancellationToken.None));
    Assert.False((await reopenedAssignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 1, isFinal: true, CancellationToken.None)).Allowed);
    Assert.True((await reopenedAssignments.ReportTailDrainedAsync(
      NodeId, fixture.CameraId, 1, CancellationToken.None)).Success);
  }

  [PostgresFact]
  public async Task Purge_barrier_reaches_every_interval_owner_and_fences_stale_snapshot_and_delayed_facts()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    using var targetRoot = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var oldNodeDb = await TempDatabase.CreateAsync();
    await using var newNodeDb = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    const string targetNodeId = "node-purge-target";
    var targetIdentity = new NodeConfigLocalIdentity(
      targetNodeId, targetNodeId + "-fs", targetNodeId + "-onvif", targetNodeId + "-logger",
      string.Empty, string.Empty);
    var targetStorageId = Guid.NewGuid();
    var targetLocalStorageId = Guid.NewGuid();
    await site.ExecAsync("""
      INSERT INTO media_server_node (
        server_id, fs_id, onvif_id, logger_id, roi_id, analytics_id, name, active, configured)
      VALUES ($1, $2, $3, $4, '', '', $1, true, false);
      INSERT INTO link_membership (
        authority_id, member_id, membership_id, link_id, active, next_session_number,
        accepted_session_number, recipient_public_key)
      VALUES ($5, $1, $6, $7, true, 1, 0, $8);
      INSERT INTO storage (
        storage_id, root_path, reserved_bytes, disabled, owner_server_id, local_storage_id)
      VALUES ($9::uuid, $10, 1000, false, $1, $11::uuid);
      """, targetNodeId, targetIdentity.FsId, targetIdentity.OnvifId, targetIdentity.LoggerId,
      AuthorityId, MembershipId, LinkId, publicKey, targetStorageId.ToString(), targetRoot.Path,
      targetLocalStorageId.ToString());

    var oldNode = await NodeFixture.CreateAsync(oldNodeDb, fixture.Identity, privateKey);
    var newNode = await NodeFixture.CreateAsync(newNodeDb, targetIdentity, privateKey);
    await site.ExecAsync(
      "DELETE FROM ptz_slave_binding WHERE slave_camera_id = $1::uuid;", fixture.CameraId);

    var moves = new CameraMoveService(
      site.Factory, new NoopDeviceConfigNotifier(), NullLogger<CameraMoveService>.Instance);
    var reports = new NodeConfigReportStorage(site.Factory);
    var generations = new NodeConfigGenerationStorage(site.Factory);
    var siteCfg = new CfgServiceImpl(
      null!, null!, null!, null!, null!, null!, null!, null!,
      new VmsCfgBusSettings("orderpubsub", "statestore"),
      null!, null!, null!, null!, null!, null!, null!,
      NullLogger<CfgServiceImpl>.Instance,
      nodeGenerations: generations,
      nodeReports: reports,
      cameraMoves: moves,
      devicePurges: new DevicePurgeBarrierService(site.Factory));
    var context = TestServerCallContext.Default;
    var siteProfile = DeploymentProfile.FromRole("site", null);
    var directStorage = new CameraStorage(
      site.Source, site.Factory, null!, null!, NullLogger<CameraStorage>.Instance, siteProfile);
    var integrations = new IntegrationRegistry(
      site.Source, site.Factory, NullLogger<IntegrationRegistry>.Instance);
    var registry = new DeviceRegistryStorage(site.Source, site.Factory);
    var cameraConfig = new CameraConfigService(
      directStorage,
      new NodeRegistry(site.Factory, directStorage, NullLogger<NodeRegistry>.Instance),
      new StorageDb(site.Factory), site.Factory, new NoopDeviceConfigNotifier(),
      NullLogger<CameraConfigService>.Instance, siteProfile);
    var devices = new DeviceLifecycleService(
      registry,
      site.Factory,
      integrations,
      [new CameraLifecycleHandler(cameraConfig, directStorage),
       new ManifestDeviceLifecycleHandler(registry)],
      new NoopDeviceConfigNotifier(),
      new NoopDevicePurgeNotifier(),
      NullLogger<DeviceLifecycleService>.Instance,
      siteProfile);

    // A real Site move records both ownership intervals; the move itself neither starts a purge
    // nor creates a barrier.
    var initial = await fixture.PrepareAsync();
    var initialContent = await fixture.ContentAsync(initial, privateKey);
    await oldNode.ApplyAsync(initial);
    var started = await moves.BeginAsync(fixture.CameraId, targetNodeId, [], CancellationToken.None);
    var stopArtifact = await fixture.PrepareAsync();
    await oldNode.ApplyAsync(stopArtifact);
    var complete = new CameraAssignmentStopState
    {
      MoveId = started.MoveId.ToString(),
      CameraId = fixture.CameraId,
      AssignmentRevision = 2,
      ServerId = NodeId,
      Complete = true,
    };
    complete.RequiredExecutors.AddRange(started.RequiredExecutors);
    foreach (var executorId in started.RequiredExecutors)
    {
      complete.Executors.Add(new CameraAssignmentExecutorStopState
      {
        ExecutorId = executorId,
        Error = string.Empty,
      });
    }
    Assert.True((await siteCfg.ReportNodeConfigStatus(new ReportNodeConfigStatusRequest
    {
      ServerId = NodeId,
      Status = NodeConfigApplyStatuses.Applied,
      AppliedGeneration = (ulong)stopArtifact.Descriptor.Generation,
      AssignmentStops = { complete },
    }, context)).Success);
    Assert.Equal(CameraMovePhases.Completed,
      (await moves.GetAsync(started.MoveId, null, CancellationToken.None))!.Phase);
    Assert.Equal(0L, await site.CountAsync(
      "SELECT count(*) FROM device_purge_barrier WHERE device_id = $1::uuid;", fixture.CameraId));
    Assert.Equal("active", await site.ScalarAsync(
      "SELECT status FROM device WHERE id = $1::uuid;", fixture.CameraId));

    // Before trashing, A receives its final slice after the move: the camera is gone and its
    // closed fence is recorded, so the purge slice is a real change on A rather than an
    // unapplied first artifact.
    var oldAfterMove = await fixture.PrepareAsync();
    var oldAfterMoveContent = await fixture.ContentAsync(oldAfterMove, privateKey);
    Assert.DoesNotContain(oldAfterMoveContent.Cameras, c => c.CameraId == fixture.CameraId);
    Assert.Contains(oldAfterMoveContent.AssignmentFences,
      f => f.CameraId == fixture.CameraId && f.AssignmentRevision == 2);
    await oldNode.ApplyAsync(oldAfterMove);
    Assert.Equal(0L, await oldNodeDb.CountAsync(
      "SELECT count(*) FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    var generationABeforePurge = await site.CountAsync(
      "SELECT count(*) FROM node_config_generation WHERE server_id = $1;", NodeId);

    // Archive artifacts on both storage roots: the config purge stops history writers and removes
    // the device declaration, it does not delete segments, the FS index or retention.
    var oldArchive = System.IO.Path.Combine(root.Path, "archive");
    var targetArchive = System.IO.Path.Combine(targetRoot.Path, "archive");
    Directory.CreateDirectory(oldArchive);
    Directory.CreateDirectory(targetArchive);
    var oldSegment = System.IO.Path.Combine(oldArchive, "segment-0001.mp4");
    var oldIndex = System.IO.Path.Combine(oldArchive, "frag-index.json");
    var oldRetention = System.IO.Path.Combine(oldArchive, "retention.json");
    var targetSegment = System.IO.Path.Combine(targetArchive, "segment-0002.mp4");
    var targetIndex = System.IO.Path.Combine(targetArchive, "frag-index.json");
    var targetRetention = System.IO.Path.Combine(targetArchive, "retention.json");
    await File.WriteAllTextAsync(oldSegment, "segment-a");
    await File.WriteAllTextAsync(oldIndex, "{}");
    await File.WriteAllTextAsync(oldRetention, "[]");
    await File.WriteAllTextAsync(targetSegment, "segment-b");
    await File.WriteAllTextAsync(targetIndex, "{}");
    await File.WriteAllTextAsync(targetRetention, "[]");

    // Moving to the trash and then beginning the permanent purge creates the durable barrier.
    await devices.TrashAsync(fixture.CameraId, CancellationToken.None);
    Assert.Equal(0L, await site.CountAsync(
      "SELECT count(*) FROM device_purge_barrier WHERE device_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(generationABeforePurge, await site.CountAsync(
      "SELECT count(*) FROM node_config_generation WHERE server_id = $1;", NodeId));
    await devices.BeginPurgeAsync(fixture.CameraId, CancellationToken.None);
    var generationAAfterPurge = await site.CountAsync(
      "SELECT count(*) FROM node_config_generation WHERE server_id = $1;", NodeId);
    var generationBAfterPurge = await site.CountAsync(
      "SELECT count(*) FROM node_config_generation WHERE server_id = $1;", targetNodeId);
    Assert.True(generationAAfterPurge > generationABeforePurge,
      "adding a purge owner bumps the generation of every affected server");
    Assert.True(generationBAfterPurge > 0);
    // Repeating the call without changing the barrier owners bumps nothing.
    Assert.True((await devices.BeginPurgeAsync(fixture.CameraId, CancellationToken.None)).Success);
    Assert.Equal(generationAAfterPurge, await site.CountAsync(
      "SELECT count(*) FROM node_config_generation WHERE server_id = $1;", NodeId));
    Assert.Equal(generationBAfterPurge, await site.CountAsync(
      "SELECT count(*) FROM node_config_generation WHERE server_id = $1;", targetNodeId));
    var deviceGeneration = (await site.ScalarAsync(
      "SELECT generation::text FROM device WHERE id = $1::uuid;", fixture.CameraId))!.ToString();
    var pending = (await devices.ListPendingPurgeAsync(CancellationToken.None))
      .Devices.Single(d => d.Id == fixture.CameraId);
    Assert.False(pending.BarrierReady);
    Assert.Equal(deviceGeneration, pending.DeviceGeneration);
    Assert.Equal(
      new[] { NodeId, targetNodeId }.OrderBy(id => id, StringComparer.Ordinal),
      pending.Owners.Select(o => o.ServerId).Distinct().OrderBy(id => id, StringComparer.Ordinal));
    Assert.Equal(3, pending.Owners.Count(o => o.ServerId == NodeId));
    Assert.Equal(3, pending.Owners.Count(o => o.ServerId == targetNodeId));
    Assert.Equal(1L, await site.ScalarAsync(
      "SELECT min(assignment_revision) FROM device_purge_owner WHERE device_id = $1::uuid AND server_id = $2;",
      fixture.CameraId, NodeId));
    Assert.Equal(2L, await site.ScalarAsync(
      "SELECT min(assignment_revision) FROM device_purge_owner WHERE device_id = $1::uuid AND server_id = $2;",
      fixture.CameraId, targetNodeId));
    var refused = await Assert.ThrowsAsync<RpcException>(() => devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = fixture.CameraId, Kind = CameraKind }, CancellationToken.None));
    Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);

    // The old Node receives the purge barrier: a durable tombstone is written before the camera
    // disappears from its local slice, and the camera is hidden from its read contract.
    var purgeArtifact = await fixture.PrepareAsync();
    Assert.True(purgeArtifact.Descriptor.Generation > oldAfterMove.Descriptor.Generation,
      "the purge slice is published at the new generation of A");
    var purgeContent = await fixture.ContentAsync(purgeArtifact, privateKey);
    Assert.DoesNotContain(purgeContent.Cameras, c => c.CameraId == fixture.CameraId);
    Assert.DoesNotContain(purgeContent.Devices, d => d.Id == fixture.CameraId);
    var purge = Assert.Single(purgeContent.DevicePurges, p => p.DeviceId == fixture.CameraId);
    Assert.Equal(CameraKind, purge.Kind);
    Assert.Equal(NodeId, purge.ServerId);
    Assert.Equal(deviceGeneration, purge.DeviceGeneration);
    Assert.Equal(1UL, purge.AssignmentRevision);
    Assert.Equal(
      new[] { NodeId, NodeId + "-fs", NodeId + "-onvif" }.OrderBy(id => id, StringComparer.Ordinal),
      purge.RequiredExecutors.OrderBy(id => id, StringComparer.Ordinal));
    await oldNode.ApplyAsync(purgeArtifact);
    var purgeArtifactB = await site.ArtifactsForSite()
      .PrepareDownloadAsync(targetNodeId, CancellationToken.None);
    var purgeContentB = await fixture.ContentAsync(purgeArtifactB, privateKey);
    Assert.DoesNotContain(purgeContentB.Cameras, c => c.CameraId == fixture.CameraId);
    var purgeB = Assert.Single(purgeContentB.DevicePurges, p => p.DeviceId == fixture.CameraId);
    Assert.Equal(CameraKind, purgeB.Kind);
    Assert.Equal(targetNodeId, purgeB.ServerId);
    Assert.Equal(deviceGeneration, purgeB.DeviceGeneration);
    Assert.Equal(2UL, purgeB.AssignmentRevision);
    Assert.Equal(
      new[] { targetNodeId, targetNodeId + "-fs", targetNodeId + "-onvif" }
        .OrderBy(id => id, StringComparer.Ordinal),
      purgeB.RequiredExecutors.OrderBy(id => id, StringComparer.Ordinal));
    Assert.Equal(NodeConfigApplyOutcome.Applied,
      (await newNode.ApplyAsync(purgeArtifactB)).Outcome);
    Assert.Equal(1L, await newNodeDb.CountAsync(
      "SELECT count(*) FROM node_device_purge_tombstone WHERE device_id = $1::uuid;", fixture.CameraId));
    var tombstone = await oldNodeDb.SingleRowAsync(
      "SELECT kind, device_generation::text, assignment_revision, array_to_string(required_executors, ',') FROM node_device_purge_tombstone WHERE device_id = $1::uuid;",
      fixture.CameraId);
    Assert.Equal(CameraKind, tombstone[0]);
    Assert.Equal(deviceGeneration, tombstone[1]);
    Assert.Equal(1L, tombstone[2]);

    var oldRegistry = new DeviceRegistryStorage(oldNodeDb.Source, oldNodeDb.Factory);
    Assert.Null(await oldRegistry.GetAsync(fixture.CameraId, CancellationToken.None));
    var oldDevices = await oldRegistry.ListAsync(
      CameraKind, "onvif", NodeId, string.Empty, string.Empty, false, false, "id", 100,
      string.Empty, CancellationToken.None);
    Assert.DoesNotContain(oldDevices.Rows, r => r.Device.Id == fixture.CameraId);
    var oldStorage = new CameraStorage(
      oldNodeDb.Source, oldNodeDb.Factory, null!, null!, NullLogger<CameraStorage>.Instance,
      DeploymentProfile.FromRole("node", null));
    Assert.Empty(await oldStorage.ListAnalyticsWatchesAsync(
      fixture.CameraId, NodeId, CancellationToken.None));

    // The delayed fact tail of the old revision is rejected while the tombstone stands.
    var nodeAssignments = new NodeCameraAssignmentService(oldNodeDb.Factory);
    var delayed = await nodeAssignments.AdmitFactAsync(
      NodeId, fixture.CameraId, 1, CancellationToken.None);
    Assert.False(delayed.Allowed);
    Assert.Contains("purged", delayed.Reason);

    // A reissued old snapshot (same device generation, even at a newer artifact generation) cannot
    // revive the purged camera or lift the barrier.
    var staleSnapshot = Seal(
      initialContent with { Generation = purgeArtifact.Descriptor.Generation + 10 }, publicKey);
    var staleError = await AssertRejected(() => oldNode.ApplyAsync(staleSnapshot), "old snapshot");
    Assert.Contains("purged", staleError.Message);
    Assert.Equal(1L, await oldNodeDb.CountAsync(
      "SELECT count(*) FROM node_device_purge_tombstone WHERE device_id = $1::uuid;", fixture.CameraId));

    // Executors confirm through the Node's local VmsCfg RPCs; each Node reports the aggregate
    // over the link heartbeat into the Site barrier. B confirms first while A is offline, so the
    // device stays deleting; A then reports its real RPCs and the purge completes.
    var oldNodeCfg = NodePurgeCfg(new NodeDevicePurgeService(oldNodeDb.Factory));
    var newNodeCfg = NodePurgeCfg(new NodeDevicePurgeService(newNodeDb.Factory));
    var oldBarrier = Assert.Single(
      (await oldNodeCfg.ListDevicePurgeBarriers(new Empty(), context)).Barriers);
    Assert.Equal(fixture.CameraId, oldBarrier.DeviceId);
    Assert.Equal(NodeId, oldBarrier.ServerId);
    var newBarrier = Assert.Single(
      (await newNodeCfg.ListDevicePurgeBarriers(new Empty(), context)).Barriers);
    Assert.Equal(fixture.CameraId, newBarrier.DeviceId);
    Assert.Equal(targetNodeId, newBarrier.ServerId);
    foreach (var executor in newBarrier.RequiredExecutors)
    {
      Assert.True((await newNodeCfg.ReportDevicePurgeStop(new ReportDevicePurgeStopRequest
      {
        ServerId = targetNodeId,
        DeviceId = fixture.CameraId,
        ExecutorId = executor,
        Error = string.Empty,
      }, context)).Success);
    }
    var newReport = Assert.Single(
      (await newNodeCfg.ListDevicePurgeBarriers(new Empty(), context)).Barriers);
    Assert.True((await siteCfg.ReportNodeConfigStatus(new ReportNodeConfigStatusRequest
    {
      ServerId = targetNodeId,
      Status = NodeConfigApplyStatuses.Applied,
      AppliedGeneration = (ulong)purgeArtifactB.Descriptor.Generation,
      DevicePurges = { newReport },
    }, context)).Success);
    var halfConfirmed = (await devices.ListPendingPurgeAsync(CancellationToken.None))
      .Devices.Single(d => d.Id == fixture.CameraId);
    Assert.False(halfConfirmed.BarrierReady);
    Assert.All(
      halfConfirmed.Owners.Where(o => o.ServerId == NodeId),
      o => Assert.False(o.Confirmed));
    Assert.All(
      halfConfirmed.Owners.Where(o => o.ServerId == targetNodeId),
      o => Assert.True(o.Confirmed));
    var stillRefused = await Assert.ThrowsAsync<RpcException>(() => devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = fixture.CameraId, Kind = CameraKind }, CancellationToken.None));
    Assert.Equal(StatusCode.FailedPrecondition, stillRefused.StatusCode);

    var foreign = await oldNodeCfg.ReportDevicePurgeStop(new ReportDevicePurgeStopRequest
    {
      ServerId = NodeId,
      DeviceId = fixture.CameraId,
      ExecutorId = "foreign-executor",
      Error = string.Empty,
    }, context);
    Assert.False(foreign.Success);
    Assert.Contains("not required", foreign.Message);
    foreach (var executor in oldBarrier.RequiredExecutors)
    {
      Assert.True((await oldNodeCfg.ReportDevicePurgeStop(new ReportDevicePurgeStopRequest
      {
        ServerId = NodeId,
        DeviceId = fixture.CameraId,
        ExecutorId = executor,
        Error = string.Empty,
      }, context)).Success);
    }
    var oldReport = Assert.Single(
      (await oldNodeCfg.ListDevicePurgeBarriers(new Empty(), context)).Barriers);
    Assert.True((await siteCfg.ReportNodeConfigStatus(new ReportNodeConfigStatusRequest
    {
      ServerId = NodeId,
      Status = NodeConfigApplyStatuses.Applied,
      AppliedGeneration = (ulong)purgeArtifact.Descriptor.Generation,
      DevicePurges = { oldReport },
    }, context)).Success);
    Assert.True((await devices.ListPendingPurgeAsync(CancellationToken.None))
      .Devices.Single(d => d.Id == fixture.CameraId).BarrierReady);
    var generationABeforeComplete = await site.CountAsync(
      "SELECT count(*) FROM node_config_generation WHERE server_id = $1;", NodeId);
    var generationBBeforeComplete = await site.CountAsync(
      "SELECT count(*) FROM node_config_generation WHERE server_id = $1;", targetNodeId);
    var completed = await devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = fixture.CameraId, Kind = CameraKind }, CancellationToken.None);
    Assert.True(completed.Success);
    Assert.Equal(0L, await site.CountAsync(
      "SELECT count(*) FROM device WHERE id = $1::uuid;", fixture.CameraId));
    Assert.Equal(0L, await site.CountAsync(
      "SELECT count(*) FROM device_purge_barrier WHERE device_id = $1::uuid;", fixture.CameraId));
    var generationAAfterComplete = await site.CountAsync(
      "SELECT count(*) FROM node_config_generation WHERE server_id = $1;", NodeId);
    var generationBAfterComplete = await site.CountAsync(
      "SELECT count(*) FROM node_config_generation WHERE server_id = $1;", targetNodeId);
    Assert.True(generationAAfterComplete > generationABeforeComplete,
      "removing the barrier bumps the generation of every owner that was on it");
    Assert.True(generationBAfterComplete > generationBBeforeComplete);
    Assert.True((await devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = fixture.CameraId, Kind = CameraKind }, CancellationToken.None)).Success);
    Assert.Equal(generationAAfterComplete, await site.CountAsync(
      "SELECT count(*) FROM node_config_generation WHERE server_id = $1;", NodeId));
    Assert.Equal(generationBAfterComplete, await site.CountAsync(
      "SELECT count(*) FROM node_config_generation WHERE server_id = $1;", targetNodeId));
    Assert.Equal("segment-a", await File.ReadAllTextAsync(oldSegment));
    Assert.Equal("{}", await File.ReadAllTextAsync(oldIndex));
    Assert.Equal("[]", await File.ReadAllTextAsync(oldRetention));
    Assert.Equal("segment-b", await File.ReadAllTextAsync(targetSegment));
    Assert.Equal("{}", await File.ReadAllTextAsync(targetIndex));
    Assert.Equal("[]", await File.ReadAllTextAsync(targetRetention));

    // The tombstone stays durable after the Site finished; only a genuinely new incarnation of the
    // same id (another device generation) lifts it.
    Assert.Equal(1L, await oldNodeDb.CountAsync(
      "SELECT count(*) FROM node_device_purge_tombstone WHERE device_id = $1::uuid;", fixture.CameraId));
    var newGeneration = Guid.NewGuid();
    var newIncarnation = initialContent with
    {
      Generation = purgeArtifact.Descriptor.Generation + 20,
      Devices = initialContent.Devices.Select(d => d.Id == fixture.CameraId
        ? d with { Generation = newGeneration } : d).ToList(),
      Cameras = initialContent.Cameras.Select(c => c.CameraId == fixture.CameraId
        ? c with { ServerId = NodeId, AssignmentRevision = 3 } : c).ToList(),
    };
    var applied = await oldNode.ApplyAsync(Seal(newIncarnation, publicKey));
    Assert.Equal(NodeConfigApplyOutcome.Applied, applied.Outcome);
    Assert.Equal(0L, await oldNodeDb.CountAsync(
      "SELECT count(*) FROM node_device_purge_tombstone WHERE device_id = $1::uuid;", fixture.CameraId));
    var revived = await oldRegistry.GetAsync(fixture.CameraId, CancellationToken.None);
    Assert.NotNull(revived);
    Assert.Equal(newGeneration, revived!.Generation);
  }

  [PostgresFact]
  public async Task Startup_inspection_rechecks_saved_copy_bytes_after_corruption_and_recovers_with_a_new_apply()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);

    var first = await fixture.PrepareAsync();
    Assert.Equal(NodeConfigApplyOutcome.Applied, (await nodeFixture.ApplyAsync(first)).Outcome);
    var recordedSha = await node.ScalarAsync(
      "SELECT active_sha256 FROM node_config_state WHERE id = 1;");
    Assert.Equal(first.Descriptor.Sha256, recordedSha);

    // Corruption of the saved ciphertext without touching either recorded SHA column: the
    // recorded hash fields still agree, so only checking the copy's actual bytes can catch it.
    await node.ExecAsync("""
      UPDATE node_config_copy
      SET ciphertext = set_byte(ciphertext, 0, (get_byte(ciphertext, 0) + 1) % 256)
      WHERE server_id = $1 AND generation = $2;
      """, NodeId, first.Descriptor.Generation);
    Assert.Equal(first.Descriptor.Sha256, await node.ScalarAsync(
      "SELECT sha256 FROM node_config_copy WHERE server_id = $1 AND generation = $2;",
      NodeId, first.Descriptor.Generation));
    Assert.Equal(recordedSha, await node.ScalarAsync(
      "SELECT active_sha256 FROM node_config_state WHERE id = 1;"));

    // Restart: startup inspection decrypts and verifies the stored copy bytes themselves.
    var reopened = NodeFixture.Reopen(node, fixture.Identity, privateKey);
    var corrupt = await reopened.InspectAsync();
    Assert.Equal(NodeConfigApplyStatuses.Corrupt, corrupt.Status);
    Assert.Equal(first.Descriptor.Generation, corrupt.ActiveGeneration);
    Assert.Contains("corrupt", corrupt.Detail, StringComparison.OrdinalIgnoreCase);
    var cfg = NodeConsumerCfg(reopened, new NodeConfigConsumerStorage(node.Factory));
    var rpcState = await cfg.GetNodeConfigApplyState(new Empty(), TestServerCallContext.Default);
    Assert.Equal(NodeConfigApplyStatuses.Corrupt, rpcState.Status);
    Assert.False(string.IsNullOrWhiteSpace(rpcState.Detail));
    Assert.Equal(0UL, await reopened.GenerationStorage().GetGenerationAsync(
      NodeId, CancellationToken.None));
    // Materialized tables are not an alternative permission while the active copy is corrupt.
    Assert.Equal("entrance", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));

    // A later verified generation is applied normally and clears the corruption diagnostic.
    await site.ExecAsync("UPDATE camera_setup SET name = 'recovered' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var second = await fixture.PrepareAsync();
    var report = await reopened.ApplyAsync(second);
    Assert.Equal(NodeConfigApplyOutcome.Applied, report.Outcome);
    var recovered = await reopened.InspectAsync();
    Assert.Equal(NodeConfigApplyStatuses.Applied, recovered.Status);
    Assert.Equal(second.Descriptor.Generation, recovered.ActiveGeneration);
    Assert.Equal(string.Empty, recovered.Detail);
    Assert.Equal("recovered", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
  }

  [PostgresFact]
  public async Task Missing_write_admission_row_does_not_admit_a_node()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);
    var first = await fixture.PrepareAsync();
    await nodeFixture.ApplyAsync(first);

    await node.ExecAsync("DELETE FROM node_write_admission;");
    var service = new NodeBackupService(
      node.Factory, NullLogger<NodeBackupService>.Instance, DeploymentProfile.FromRole("node", null));
    var admission = await service.GetWriteAdmissionAsync(CancellationToken.None);
    Assert.Equal("read_only", admission.State);
    Assert.Contains("missing", admission.Detail, StringComparison.OrdinalIgnoreCase);
    Assert.Equal("read_only", await service.GetWriteAdmissionStateStringAsync(CancellationToken.None));

    await site.ExecAsync("UPDATE camera_setup SET name = 'next' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var second = await fixture.PrepareAsync();
    await AssertRejected(() => nodeFixture.ApplyAsync(second), "write admission is read-only");
    Assert.Equal("entrance", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));

    // An explicit admitted row is what lets the next generation apply.
    await node.ExecAsync("INSERT INTO node_write_admission (id, state) VALUES (1, 'admitted');");
    var restored = await service.GetWriteAdmissionAsync(CancellationToken.None);
    Assert.Equal("admitted", restored.State);
    var applied = await nodeFixture.ApplyAsync(second);
    Assert.Equal(NodeConfigApplyOutcome.Applied, applied.Outcome);
    Assert.Equal("next", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
  }

  private static CfgServiceImpl NodeAssignmentCfg(NodeCameraAssignmentService assignments)
  {
    var dapr = new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build();
    return new CfgServiceImpl(
      null!, null!, null!, null!, null!, null!, null!, dapr,
      new VmsCfgBusSettings("orderpubsub", "statestore"),
      null!, null!, null!, null!, null!, null!, null!,
      NullLogger<CfgServiceImpl>.Instance,
      profile: DeploymentProfile.FromRole("node", null),
      nodeAssignments: assignments);
  }

  private static CfgServiceImpl NodePurgeCfg(NodeDevicePurgeService purges)
  {
    var dapr = new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build();
    return new CfgServiceImpl(
      null!, null!, null!, null!, null!, null!, null!, dapr,
      new VmsCfgBusSettings("orderpubsub", "statestore"),
      null!, null!, null!, null!, null!, null!, null!,
      NullLogger<CfgServiceImpl>.Instance,
      profile: DeploymentProfile.FromRole("node", null),
      nodeDevicePurges: purges);
  }

  private static CfgServiceImpl NodeConsumerCfg(
    NodeFixture nodeFixture, NodeConfigConsumerStorage consumers)
  {
    var dapr = new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build();
    return new CfgServiceImpl(
      null!, null!, null!, null!, null!, null!, null!, dapr,
      new VmsCfgBusSettings("orderpubsub", "statestore"),
      null!, null!, null!, null!, null!, null!, null!,
      NullLogger<CfgServiceImpl>.Instance,
      profile: DeploymentProfile.FromRole("node", null),
      nodeConsumers: consumers,
      nodeApply: nodeFixture.ApplyService());
  }

  private sealed class RecordingPublisher : INodeConfigBusPublisher
  {
    public bool Fail { get; set; }
    public List<string> VersionKeys { get; } = [];
    public List<(string Topic, string Payload)> Published { get; } = [];

    public Task WriteVersionKeyAsync(string key, CancellationToken ct)
    {
      if (Fail)
        throw new InvalidOperationException("bus down");
      VersionKeys.Add(key);
      return Task.CompletedTask;
    }

    public Task PublishAsync(string topic, JsonElement payload, CancellationToken ct)
    {
      if (Fail)
        throw new InvalidOperationException("bus down");
      Published.Add((topic, payload.GetRawText()));
      return Task.CompletedTask;
    }
  }

  private static async Task<NodeConfigApplyRejectedException> AssertRejected(
    Func<Task<NodeConfigApplyReport>> action, string messagePart)
  {
    var exception = await Assert.ThrowsAsync<NodeConfigApplyRejectedException>(action);
    Assert.Contains(messagePart, exception.Message, StringComparison.OrdinalIgnoreCase);
    return exception;
  }

  private static NodeConfigArtifactDownload WithCiphertext(
    NodeConfigArtifactDownload source, Action<byte[]> mutate)
  {
    var bytes = (byte[])source.Ciphertext.Clone();
    mutate(bytes);
    return new NodeConfigArtifactDownload(source.Descriptor, bytes);
  }

  private static NodeConfigArtifactDownload Seal(
    NodeConfigArtifactContent content, string recipientPublicKey)
  {
    var plaintext = JsonSerializer.SerializeToUtf8Bytes(content);
    var sha = Convert.ToHexString(SHA256.HashData(plaintext)).ToLowerInvariant();
    var aad = NodeConfigArtifactCipher.AssociatedData(
      content.AuthorityId, content.MembershipId, content.ServerId, content.Generation,
      content.SchemaVersion, plaintext.LongLength, sha);
    var envelope = NodeConfigArtifactCipher.Encrypt(plaintext, recipientPublicKey, aad);
    var descriptor = new NodeConfigArtifactInfo(
      content.AuthorityId, content.MembershipId, content.ServerId, content.Generation,
      content.SchemaVersion, plaintext.LongLength, sha,
      envelope.WrappedKey, envelope.Nonce, envelope.Ciphertext.LongLength);
    return new NodeConfigArtifactDownload(descriptor, envelope.Ciphertext);
  }

  private static async Task<byte[]> DecryptPlaintextAsync(
    NodeConfigArtifactDownload artifact, string privateKey)
  {
    var d = artifact.Descriptor;
    var aad = NodeConfigArtifactCipher.AssociatedData(
      d.AuthorityId, d.MembershipId, d.ServerId, d.Generation, d.SchemaVersion, d.Length, d.Sha256);
    return NodeConfigArtifactCipher.Decrypt(d.WrappedKey, d.Nonce, artifact.Ciphertext, aad, privateKey);
  }

  private static (string PublicKey, string PrivateKey) NewRsaKey()
  {
    using var rsa = RSA.Create(2048);
    return (rsa.ExportSubjectPublicKeyInfoPem(), rsa.ExportPkcs8PrivateKeyPem());
  }

  private sealed class TestServerCallContext(Metadata? headers = null, string peer = LoopbackPeer)
    : ServerCallContext
  {
    public static TestServerCallContext Default { get; } = new();
    protected override string MethodCore => "test";
    protected override string HostCore => "localhost";
    protected override string PeerCore => peer;
    protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(1);
    protected override Metadata RequestHeadersCore { get; } = headers ?? [];
    protected override CancellationToken CancellationTokenCore => default;
    protected override Metadata ResponseTrailersCore { get; } = [];
    protected override Status StatusCore { get; set; }
    protected override WriteOptions? WriteOptionsCore { get; set; }
    protected override AuthContext AuthContextCore => null!;
    protected override ContextPropagationToken CreatePropagationTokenCore(
      ContextPropagationOptions? options) => throw new NotSupportedException();
    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
  }

  private sealed class ListStreamReader<T>(IReadOnlyList<T> items) : IAsyncStreamReader<T>
  {
    private int _index = -1;

    public T Current => items[_index];

    public Task<bool> MoveNext(CancellationToken cancellationToken)
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (_index + 1 >= items.Count)
        return Task.FromResult(false);
      _index++;
      return Task.FromResult(true);
    }
  }

  private static Vms.Cfg.NodeConfigArtifactDescriptor ToCfgDescriptor(NodeConfigArtifactInfo d) => new()
  {
    AuthorityId = d.AuthorityId,
    MembershipId = d.MembershipId,
    ServerId = d.ServerId,
    Generation = (ulong)d.Generation,
    SchemaVersion = (uint)d.SchemaVersion,
    Length = (ulong)d.Length,
    Sha256 = d.Sha256,
    WrappedKey = ByteString.CopyFrom(d.WrappedKey),
    Nonce = ByteString.CopyFrom(d.Nonce),
    CiphertextLength = (ulong)d.CiphertextLength,
  };

  private static IAsyncStreamReader<ApplyNodeConfigArtifactRequest> ApplyStream(
    NodeConfigArtifactDownload artifact, ulong sessionNumber, int chunkSize)
  {
    var messages = new List<ApplyNodeConfigArtifactRequest>
    {
      new()
      {
        Header = new ApplyNodeConfigArtifactHeader
        {
          Artifact = ToCfgDescriptor(artifact.Descriptor),
          SessionNumber = sessionNumber,
        },
      },
    };
    var ciphertext = artifact.Ciphertext;
    for (var offset = 0; offset < ciphertext.Length; offset += chunkSize)
    {
      var count = Math.Min(chunkSize, ciphertext.Length - offset);
      messages.Add(new ApplyNodeConfigArtifactRequest
      {
        Chunk = new NodeConfigArtifactChunk
        {
          Data = ByteString.CopyFrom(ciphertext, offset, count),
          Offset = (ulong)offset,
          TotalLength = (ulong)ciphertext.Length,
        },
      });
    }
    return new ListStreamReader<ApplyNodeConfigArtifactRequest>(messages);
  }

  private static Task<NodeConfigApplyResult> ApplyRpcAsync(
    CfgServiceImpl service, NodeConfigArtifactDownload artifact, ulong sessionNumber,
    string? caller = LocalSingletonAppId, string peer = LoopbackPeer,
    int chunkSize = 256)
  {
    var headers = new Metadata();
    if (caller is not null)
      headers.Add(CallerAppIdHeader, caller);
    return service.ApplyNodeConfigArtifact(
      ApplyStream(artifact, sessionNumber, chunkSize),
      new TestServerCallContext(headers, peer));
  }

  private static CfgServiceImpl NodeApplyCfg(
    NodeFixture nodeFixture, NodeLocalApplyCaller? caller,
    DeploymentProfile? profile = null)
  {
    var dapr = new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build();
    return new CfgServiceImpl(
      null!, null!, null!, null!, null!, null!, null!, dapr,
      new VmsCfgBusSettings("orderpubsub", "statestore"),
      null!, null!, null!, null!, null!, null!, null!,
      NullLogger<CfgServiceImpl>.Instance,
      profile: profile ?? DeploymentProfile.FromRole("node", null),
      nodeGenerations: nodeFixture.GenerationStorage(),
      nodeConsumers: new NodeConfigConsumerStorage(nodeFixture.Db.Factory),
      nodeApply: nodeFixture.ApplyService(),
      localApplyCaller: caller);
  }

  private sealed class TempDirectory : IDisposable
  {
    public TempDirectory()
    {
      Path = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "ta-node-cfg-" + Guid.NewGuid().ToString("N"));
      Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
      try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
  }

  [PostgresFact]
  public async Task Backup_settings_travel_in_the_artifact_and_node_report_drives_site_enable()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);

    await nodeFixture.ApplyAsync(await fixture.PrepareAsync());
    Assert.Equal(false, await node.ScalarAsync("SELECT enabled FROM backup_settings WHERE id = 1;"));
    Assert.Equal(7L, await node.CountAsync("SELECT period_days FROM backup_settings WHERE id = 1;"));
    Assert.Equal("", await node.ScalarAsync("SELECT target_path FROM backup_settings WHERE id = 1;"));

    // The Site stores the desired schedule/target per Node; a write bumps that node's generation
    // and the next artifact materializes it into the local backup_settings row.
    await site.ExecAsync("""
      INSERT INTO node_backup_settings (server_id, enabled, period_days, target_path)
      VALUES ($1, true, 1, '/mnt/node-backups');
      """, NodeId);
    var withSettings = await fixture.PrepareAsync();
    await nodeFixture.ApplyAsync(withSettings);
    Assert.Equal(true, await node.ScalarAsync("SELECT enabled FROM backup_settings WHERE id = 1;"));
    Assert.Equal(1L, await node.CountAsync("SELECT period_days FROM backup_settings WHERE id = 1;"));
    Assert.Equal("/mnt/node-backups", await node.ScalarAsync("SELECT target_path FROM backup_settings WHERE id = 1;"));
    Assert.Equal("unverified", await node.ScalarAsync("SELECT target_state FROM backup_settings WHERE id = 1;"));

    // Changing the target clears the previous verification: another path proves nothing.
    await node.ExecAsync("""
      UPDATE backup_settings SET verified_path = '/mnt/node-backups', target_state = 'verified',
        target_verified_at = now() WHERE id = 1;
      """);
    await site.ExecAsync(
      "UPDATE node_backup_settings SET target_path = '/mnt/other' WHERE server_id = $1;", NodeId);
    await nodeFixture.ApplyAsync(await fixture.PrepareAsync());
    Assert.Equal("/mnt/other", await node.ScalarAsync("SELECT target_path FROM backup_settings WHERE id = 1;"));
    Assert.Equal("unverified", await node.ScalarAsync("SELECT target_state FROM backup_settings WHERE id = 1;"));
    Assert.Equal("", await node.ScalarAsync("SELECT verified_path FROM backup_settings WHERE id = 1;"));
    Assert.Equal(false, await node.ScalarAsync("SELECT target_verified_at IS NOT NULL FROM backup_settings WHERE id = 1;"));

    // Site side: enabling requires the node's own report to have verified exactly this target.
    var service = new NodeBackupService(site.Factory, NullLogger<NodeBackupService>.Instance);
    await Assert.ThrowsAsync<RpcException>(() => service.UpdateSettingsAsync(
      NodeId, enabled: true, periodDays: 1, targetPath: "/mnt/other", CancellationToken.None));
    var report = new Vms.Cfg.NodeBackupExecutionState
    {
      Enabled = true,
      PeriodDays = 1,
      TargetPath = "/mnt/other",
      TargetVerifiedPath = "/mnt/other",
      TargetVerifiedAt = Timestamp.FromDateTime(DateTime.UtcNow),
      ExecutorState = "ready",
      TargetState = "verified",
      Ready = true,
    };
    Assert.True((await service.ReportStatusAsync(NodeId, report, CancellationToken.None)).Success);
    var updated = await service.UpdateSettingsAsync(
      NodeId, enabled: true, periodDays: 1, targetPath: "/mnt/other", CancellationToken.None);
    Assert.True(updated.Enabled);
    Assert.Equal("/mnt/other", updated.TargetPath);
    Assert.True(updated.Report.Ready);
    var state = await service.GetSettingsAsync(NodeId, CancellationToken.None);
    Assert.Equal(1, state.PeriodDays);
    Assert.Equal("/mnt/other", state.Report.TargetVerifiedPath);
  }

  [PostgresFact]
  public async Task Read_only_write_admission_blocks_configuration_apply_until_admitted()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);

    var first = await fixture.PrepareAsync();
    await nodeFixture.ApplyAsync(first);
    await node.ExecAsync("""
      UPDATE node_write_admission SET state = 'read_only',
        detail = 'operator confirmation required' WHERE id = 1;
      """);
    await site.ExecAsync("UPDATE camera_setup SET name = 'newer' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var second = await fixture.PrepareAsync();
    await AssertRejected(() => nodeFixture.ApplyAsync(second), "write admission is read-only");
    Assert.Equal("entrance", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));

    await node.ExecAsync("UPDATE node_write_admission SET state = 'admitted' WHERE id = 1;");
    var applied = await nodeFixture.ApplyAsync(second);
    Assert.Equal(NodeConfigApplyOutcome.Applied, applied.Outcome);
    Assert.Equal("newer", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
  }

  [PostgresFact]
  public async Task Local_apply_rpc_requires_local_singleton_node_profile_and_current_session()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);
    var artifact = await fixture.PrepareAsync();
    var rpc = NodeApplyCfg(nodeFixture, new NodeLocalApplyCaller(LocalSingletonAppId));
    var siteRpc = NodeApplyCfg(
      nodeFixture, new NodeLocalApplyCaller(LocalSingletonAppId),
      DeploymentProfile.FromRole("site", "standalone"));

    var siteError = await Assert.ThrowsAsync<RpcException>(() =>
      ApplyRpcAsync(siteRpc, artifact, SessionNumber));
    Assert.Equal(StatusCode.FailedPrecondition, siteError.StatusCode);

    var missingCaller = await Assert.ThrowsAsync<RpcException>(() =>
      ApplyRpcAsync(rpc, artifact, SessionNumber, caller: null));
    Assert.Equal(StatusCode.PermissionDenied, missingCaller.StatusCode);

    var foreignCaller = await Assert.ThrowsAsync<RpcException>(() =>
      ApplyRpcAsync(rpc, artifact, SessionNumber, caller: "web-vms"));
    Assert.Equal(StatusCode.PermissionDenied, foreignCaller.StatusCode);

    var remoteCaller = await Assert.ThrowsAsync<RpcException>(() =>
      ApplyRpcAsync(rpc, artifact, SessionNumber, peer: RemotePeer));
    Assert.Equal(StatusCode.PermissionDenied, remoteCaller.StatusCode);

    var staleSession = await Assert.ThrowsAsync<RpcException>(() =>
      ApplyRpcAsync(rpc, artifact, SessionNumber + 1));
    Assert.Equal(StatusCode.FailedPrecondition, staleSession.StatusCode);
    Assert.Equal(0L, await node.CountAsync("SELECT count(*) FROM node_config_copy;"));
    Assert.Equal(
      0UL, await nodeFixture.GenerationStorage().GetGenerationAsync(NodeId, CancellationToken.None));

    var applied = await ApplyRpcAsync(rpc, artifact, SessionNumber);
    Assert.Equal("applied", applied.Outcome);
    Assert.Equal(NodeId, applied.ServerId);
    Assert.Equal(artifact.Descriptor.Generation, (long)applied.Generation);
    Assert.Equal(artifact.Descriptor.Sha256, applied.Sha256);
    Assert.Equal("entrance", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));

    var state = await rpc.GetNodeConfigApplyState(new Empty(), new TestServerCallContext());
    Assert.Equal(NodeConfigApplyStatuses.Applied, state.Status);
    Assert.Equal(NodeId, state.ServerId);
    Assert.Equal((ulong)artifact.Descriptor.Generation, state.Generation);

    var replay = await ApplyRpcAsync(rpc, artifact, SessionNumber);
    Assert.Equal("already_applied", replay.Outcome);
    Assert.Equal(1L, await node.CountAsync("SELECT count(*) FROM node_config_copy;"));
  }

  [PostgresFact]
  public async Task Empty_node_receives_first_camera_then_profile_change_without_driver_and_keeps_old_slice_on_rejection()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);
    var rpc = NodeApplyCfg(nodeFixture, new NodeLocalApplyCaller(LocalSingletonAppId));
    Assert.Equal(
      0UL, await nodeFixture.GenerationStorage().GetGenerationAsync(NodeId, CancellationToken.None));

    var first = await fixture.PrepareAsync();
    var firstResult = await ApplyRpcAsync(rpc, first, SessionNumber);
    Assert.Equal("applied", firstResult.Outcome);
    Assert.Equal("entrance", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));

    const int newSegmentSeconds = 30;
    await site.ExecAsync(
      "UPDATE recording_profile SET segment_seconds = $1 WHERE id = $2::uuid;",
      newSegmentSeconds, fixture.ManualProfileId);
    var second = await fixture.PrepareAsync();
    Assert.True(second.Descriptor.Generation > first.Descriptor.Generation);
    var secondResult = await ApplyRpcAsync(rpc, second, SessionNumber);
    Assert.Equal("applied", secondResult.Outcome);
    Assert.Equal(
      (long)newSegmentSeconds,
      Convert.ToInt64(await node.ScalarAsync(
        "SELECT segment_seconds FROM recording_profile WHERE id = $1::uuid;", fixture.ManualProfileId)));

    // A corrupted newer generation is rejected by the local apply RPC; the active pointer and the
    // previously working slice stay untouched and the diagnostic detail records the refusal.
    await site.ExecAsync(
      "UPDATE camera_setup SET name = 'changed' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var third = await fixture.PrepareAsync();
    Assert.True(third.Descriptor.Generation > second.Descriptor.Generation);
    var corrupted = WithCiphertext(third, bytes => bytes[^1] ^= 0xff);
    var rejected = await Assert.ThrowsAsync<RpcException>(() =>
      ApplyRpcAsync(rpc, corrupted, SessionNumber));
    Assert.Equal(StatusCode.FailedPrecondition, rejected.StatusCode);
    Assert.Equal("entrance", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(
      (long)newSegmentSeconds,
      Convert.ToInt64(await node.ScalarAsync(
        "SELECT segment_seconds FROM recording_profile WHERE id = $1::uuid;", fixture.ManualProfileId)));
    var state = await rpc.GetNodeConfigApplyState(new Empty(), new TestServerCallContext());
    Assert.Equal(NodeConfigApplyStatuses.Applied, state.Status);
    Assert.Equal((ulong)second.Descriptor.Generation, state.Generation);
    Assert.False(string.IsNullOrWhiteSpace(state.Detail));
    Assert.Equal(2L, await node.CountAsync("SELECT count(*) FROM node_config_copy;"));
  }

  [PostgresFact]
  public async Task Local_apply_rpc_rechecks_session_and_membership_before_commit()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);
    var rpc = NodeApplyCfg(nodeFixture, new NodeLocalApplyCaller(LocalSingletonAppId));
    var first = await fixture.PrepareAsync();
    Assert.Equal("applied", (await ApplyRpcAsync(rpc, first, SessionNumber)).Outcome);

    await site.ExecAsync(
      "UPDATE camera_setup SET name = 'second' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var second = await fixture.PrepareAsync();
    // A newer link session was accepted while the artifact still carries the older session.
    await node.ExecAsync(
      "UPDATE link_membership SET accepted_session_number = 2 WHERE member_id = $1;", NodeId);
    var staleSession = await Assert.ThrowsAsync<RpcException>(() =>
      ApplyRpcAsync(rpc, second, SessionNumber));
    Assert.Equal(StatusCode.FailedPrecondition, staleSession.StatusCode);
    Assert.Contains("session", staleSession.Status.Detail, StringComparison.OrdinalIgnoreCase);
    Assert.Equal("entrance", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));

    var applied = await ApplyRpcAsync(rpc, second, SessionNumber + 1);
    Assert.Equal("applied", applied.Outcome);
    Assert.Equal("second", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));

    await site.ExecAsync(
      "UPDATE camera_setup SET name = 'third' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var third = await fixture.PrepareAsync();
    await node.ExecAsync("UPDATE link_membership SET active = false WHERE member_id = $1;", NodeId);
    var revoked = await Assert.ThrowsAsync<RpcException>(() =>
      ApplyRpcAsync(rpc, third, SessionNumber + 1));
    Assert.Equal(StatusCode.FailedPrecondition, revoked.StatusCode);
    Assert.Contains("not active", revoked.Status.Detail, StringComparison.OrdinalIgnoreCase);
    Assert.Equal("second", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    var state = await rpc.GetNodeConfigApplyState(new Empty(), new TestServerCallContext());
    Assert.Equal(NodeConfigApplyStatuses.Applied, state.Status);
    Assert.Equal((ulong)second.Descriptor.Generation, state.Generation);
  }

  [PostgresFact]
  public async Task Local_apply_rpc_is_idempotent_after_a_lost_response_and_across_restart()
  {
    PostgresFactAttribute.RequireDsn();
    using var root = new TempDirectory();
    await using var site = await TempDatabase.CreateAsync();
    await using var node = await TempDatabase.CreateAsync();
    var (publicKey, privateKey) = NewRsaKey();
    var fixture = await SiteFixture.CreateAsync(site, root.Path, publicKey);
    await using var nodeFixture = await NodeFixture.CreateAsync(node, fixture.Identity, privateKey);
    var rpc = NodeApplyCfg(nodeFixture, new NodeLocalApplyCaller(LocalSingletonAppId));
    var first = await fixture.PrepareAsync();
    Assert.Equal("applied", (await ApplyRpcAsync(rpc, first, SessionNumber)).Outcome);

    // The response was lost after commit: the retry presents the same artifact and the committed
    // copy answers already_applied without creating a second copy.
    var retried = await ApplyRpcAsync(rpc, first, SessionNumber);
    Assert.Equal("already_applied", retried.Outcome);
    Assert.Equal(1L, await node.CountAsync("SELECT count(*) FROM node_config_copy;"));

    await using var reopened = NodeFixture.Reopen(node, fixture.Identity, privateKey);
    var reopenedRpc = NodeApplyCfg(reopened, new NodeLocalApplyCaller(LocalSingletonAppId));
    var state = await reopenedRpc.GetNodeConfigApplyState(new Empty(), new TestServerCallContext());
    Assert.Equal(NodeConfigApplyStatuses.Applied, state.Status);
    Assert.Equal((ulong)first.Descriptor.Generation, state.Generation);
    Assert.Equal(
      (ulong)first.Descriptor.Generation,
      await reopened.GenerationStorage().GetGenerationAsync(NodeId, CancellationToken.None));

    await site.ExecAsync(
      "UPDATE camera_setup SET name = 'after restart' WHERE camera_id = $1::uuid;", fixture.CameraId);
    var second = await fixture.PrepareAsync();
    await node.ExecAsync(
      "UPDATE link_membership SET accepted_session_number = 2 WHERE member_id = $1;", NodeId);
    var afterRestart = await ApplyRpcAsync(reopenedRpc, second, SessionNumber + 1);
    Assert.Equal("applied", afterRestart.Outcome);
    Assert.Equal("after restart", await node.ScalarAsync(
      "SELECT name FROM camera_setup WHERE camera_id = $1::uuid;", fixture.CameraId));
    Assert.Equal(2L, await node.CountAsync("SELECT count(*) FROM node_config_copy;"));
  }

  private static CameraMoveService CreateMoves(TempDatabase site) => new(
    site.Factory, new NoopDeviceConfigNotifier(), NullLogger<CameraMoveService>.Instance);

  private static DeviceLifecycleService CreateDevices(TempDatabase site)
  {
    var integrations = new IntegrationRegistry(
      site.Source, site.Factory, NullLogger<IntegrationRegistry>.Instance);
    return new DeviceLifecycleService(
      new DeviceRegistryStorage(site.Source, site.Factory),
      site.Factory,
      integrations,
      [],
      new NoopDeviceConfigNotifier(),
      new NoopDevicePurgeNotifier(),
      NullLogger<DeviceLifecycleService>.Instance,
      DeploymentProfile.FromRole("site", null));
  }

  private static async Task<Guid> AddTargetNodeAsync(
    TempDatabase site, string serverId, string publicKey, string rootPath)
  {
    await site.ExecAsync("""
      INSERT INTO media_server_node (
        server_id, fs_id, onvif_id, logger_id, roi_id, analytics_id, name, active, configured)
      VALUES ($1, $2, $3, $4, '', '', $1, true, false);
      """, serverId, serverId + "-fs", serverId + "-onvif", serverId + "-logger");
    await site.ExecAsync("""
      INSERT INTO link_membership (
        authority_id, member_id, membership_id, link_id, active, next_session_number,
        accepted_session_number, recipient_public_key)
      VALUES ($1, $2, $3, $4, true, 1, 0, $5);
      """, AuthorityId, serverId, MembershipId, LinkId, publicKey);
    var storageId = Guid.NewGuid();
    await site.ExecAsync("""
      INSERT INTO storage (
        storage_id, root_path, reserved_bytes, disabled, owner_server_id, local_storage_id)
      VALUES ($1::uuid, $2, 1000, false, $3, $4::uuid);
      """, storageId.ToString("D"), rootPath, serverId, Guid.NewGuid().ToString("D"));
    return storageId;
  }

  private static async Task AddOnvifInstanceAsync(
    TempDatabase site, string integrationId, string appId, string displayName,
    string? placementNode)
  {
    await site.ExecAsync("""
      INSERT INTO integration_instance (
        integration_id, app_id, display_name, desired_state, managed_by)
      VALUES ($1, $2, $3, 'running', 'builtin');
      """, integrationId, appId, displayName);
    if (placementNode is not null)
    {
      await site.ExecAsync("""
        INSERT INTO integration_instance_placement (app_id, deployment_node)
        VALUES ($1, $2);
        """, appId, placementNode);
    }
  }

  private static Task BindCameraAsync(TempDatabase site, string cameraId, string instanceAppId) =>
    site.ExecAsync(
      "UPDATE device SET instance_app_id = $1 WHERE id = $2::uuid;",
      instanceAppId, cameraId);

  private static async Task<string> AddOtherCameraAsync(
    TempDatabase site, string serverId, string name)
  {
    var id = Guid.NewGuid().ToString("D");
    await site.ExecAsync("""
      INSERT INTO device (id, kind, integration, name, enabled, generation)
      VALUES ($1::uuid, 'camera', 'onvif', $2, true, $3::uuid);
      """, id, name, Guid.NewGuid().ToString("D"));
    await site.ExecAsync("""
      INSERT INTO camera_setup (
        camera_id, server_id, name, cred_user, cred_pass, onvif_ip, onvif_port, onvif_xaddr)
      VALUES ($1::uuid, $2, $3, 'user', 'pass', '10.0.0.21', 80, 'http://10.0.0.21/onvif');
      """, id, serverId, name);
    return id;
  }

  private static async Task InsertActiveMoveAsync(
    NpgsqlConnection connection, NpgsqlTransaction transaction, Guid moveId,
    string cameraId, string fromServerId, string toServerId)
  {
    await using var insert = new NpgsqlCommand("""
      INSERT INTO camera_move_operation
        (move_id, camera_id, from_server_id, to_server_id, assignment_revision, phase)
      VALUES ($1::uuid, $2::uuid, $3, $4, 2, 'stopping_old');
      """, connection, transaction);
    insert.Parameters.AddWithValue(moveId.ToString("D"));
    insert.Parameters.AddWithValue(cameraId);
    insert.Parameters.AddWithValue(fromServerId);
    insert.Parameters.AddWithValue(toServerId);
    await insert.ExecuteNonQueryAsync();
  }

  private static async Task<bool> WaitUntilBlockedOnLockAsync(
    TempDatabase site, string lockClass, string lockKey, Task operation)
  {
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
    while (DateTime.UtcNow < deadline)
    {
      if (operation.IsCompleted)
        return false;
      await using var command = site.Source.CreateCommand("""
        SELECT EXISTS (
          SELECT 1
          FROM pg_locks l
          WHERE l.locktype = 'advisory'
            AND NOT l.granted
            AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database())
            AND l.classid = hashtext($1)::oid
            AND l.objid = hashtext($2)::oid
            AND l.objsubid = 2);
        """);
      command.Parameters.AddWithValue(lockClass);
      command.Parameters.AddWithValue(lockKey);
      if (await command.ExecuteScalarAsync() is true)
        return true;
      await Task.Delay(TimeSpan.FromMilliseconds(20));
    }
    return false;
  }

  private static CameraAssignmentStopReport CompleteStopReport(CameraMoveSnapshot move) => new(
    move.MoveId,
    move.CameraId,
    move.AssignmentRevision,
    true,
    move.RequiredExecutors
      .Select(executorId => new CameraAssignmentExecutorStopReport(executorId, string.Empty, null))
      .ToList());

  private static async Task<NodeConfigArtifactContent> ValidatedArtifactContentAsync(
    TempDatabase site, SiteFixture fixture, string serverId,
    NodeConfigLocalIdentity identity, string privateKey)
  {
    var artifact = await site.ArtifactsForSite()
      .PrepareDownloadAsync(serverId, CancellationToken.None);
    var content = await fixture.ContentAsync(artifact, privateKey);
    await NodeConfigValidator.ValidateContentAsync(
      content, artifact.Descriptor, identity, new LocalNodeStorageAccessProbe(),
      CancellationToken.None);
    return content;
  }

  private sealed class MutatingStorageProbe(Action afterFirstValidation)
    : INodeStorageAccessProbe
  {
    private readonly LocalNodeStorageAccessProbe _inner = new();
    private int _calls;

    public async Task ValidateAsync(string rootPath, bool disabled, CancellationToken ct)
    {
      await _inner.ValidateAsync(rootPath, disabled, ct);
      if (Interlocked.Increment(ref _calls) == 1)
        afterFirstValidation();
    }
  }

  private sealed class NodeFixture : IAsyncDisposable
  {
    private NodeFixture(TempDatabase db, NodeConfigLocalIdentity identity, string privateKey)
    {
      Db = db;
      Identity = identity;
      PrivateKey = privateKey;
    }

    public TempDatabase Db { get; }
    public NodeConfigLocalIdentity Identity { get; }
    public string PrivateKey { get; }

    public static async Task<NodeFixture> CreateAsync(
      TempDatabase db, NodeConfigLocalIdentity identity, string privateKey)
    {
      await db.ExecAsync("""
        INSERT INTO link_membership (
          authority_id, member_id, membership_id, link_id, active, next_session_number,
          accepted_session_number, recipient_public_key)
        VALUES ($1, $2, $3, $4, true, 1, 1, '');
        """, AuthorityId, identity.ServerId, MembershipId, LinkId);
      return new NodeFixture(db, identity, privateKey);
    }

    public static NodeFixture Reopen(
      TempDatabase db, NodeConfigLocalIdentity identity, string privateKey) =>
      new(db, identity, privateKey);

    public Task<NodeConfigApplyReport> ApplyAsync(
      NodeConfigArtifactDownload artifact, NodeConfigInvalidationDispatcher? dispatcher = null,
      NodeConfigProcessExporter? exporter = null, INodeStorageAccessProbe? storageProbe = null) =>
      Service(dispatcher, exporter, storageProbe).ApplyAsync(artifact, CancellationToken.None);

    public NodeConfigInvalidationDispatcher Dispatcher(INodeConfigBusPublisher publisher) =>
      new(Db.Factory, Db.Source, publisher, NullLogger<NodeConfigInvalidationDispatcher>.Instance);

    public NodeConfigGenerationStorage GenerationStorage() =>
      new(Db.Factory, DeploymentProfile.FromRole("node", null));

    public Task<NodeConfigApplyState> InspectAsync(NodeConfigProcessExporter? exporter = null) =>
      Service(processExporter: exporter).InspectAsync(CancellationToken.None);

    public Task<NodeConfigApplyState> GetStateAsync() =>
      Service().GetStateAsync(CancellationToken.None);

    public NodeConfigApplyService ApplyService(
      NodeConfigProcessExporter? exporter = null, INodeStorageAccessProbe? storageProbe = null) =>
      Service(processExporter: exporter, storageProbe: storageProbe);

    public IntegrationRegistry LocalRegistry() => new(
      Db.Source, Db.Factory, NullLogger<IntegrationRegistry>.Instance,
      DeploymentProfile.FromRole("node", null));

    private NodeConfigApplyService Service(
      NodeConfigInvalidationDispatcher? dispatcher = null,
      NodeConfigProcessExporter? processExporter = null,
      INodeStorageAccessProbe? storageProbe = null) => new(
      Db.Factory, Db.Source, NullLogger<NodeConfigApplyService>.Instance,
      DeploymentProfile.FromRole("node", null), Identity, () => PrivateKey,
      storageProbe: storageProbe,
      invalidationDispatcher: dispatcher,
      processExporter: processExporter);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }

  private sealed class SiteFixture
  {
    private SiteFixture(TempDatabase db, string rootPath, string publicKey, string privateKey)
    {
      Db = db;
      RootPath = rootPath;
      PublicKey = publicKey;
      PrivateKey = privateKey;
      Identity = new NodeConfigLocalIdentity(
        NodeId, NodeId + "-fs", NodeId + "-onvif", NodeId + "-logger", string.Empty, string.Empty);
      CameraId = Guid.NewGuid().ToString();
      CameraMasterId = Guid.NewGuid().ToString();
      MediaMtxId = Guid.NewGuid().ToString();
      ManualProfileId = Guid.NewGuid().ToString();
      ScheduleId = Guid.NewGuid().ToString();
      LogicalStorageId = Guid.NewGuid().ToString();
      LocalStorageId = Guid.NewGuid().ToString();
    }

    public TempDatabase Db { get; }
    public string RootPath { get; }
    public string PublicKey { get; }
    public string PrivateKey { get; }
    public NodeConfigLocalIdentity Identity { get; }
    public string CameraId { get; }
    public string CameraMasterId { get; }
    public string MediaMtxId { get; }
    public string ManualProfileId { get; }
    public string ScheduleId { get; }
    public string LogicalStorageId { get; }
    public string LocalStorageId { get; }

    public static async Task<SiteFixture> CreateAsync(
      TempDatabase db, string rootPath, string publicKey)
    {
      var fixture = new SiteFixture(db, rootPath, publicKey, string.Empty);
      await fixture.PopulateAsync();
      return fixture;
    }

    public Task<NodeConfigArtifactDownload> PrepareAsync() => Db.ArtifactsForSite()
      .PrepareDownloadAsync(NodeId, CancellationToken.None);

    public async Task<NodeConfigArtifactContent> ContentAsync(
      NodeConfigArtifactDownload artifact, string privateKey)
    {
      var plaintext = await DecryptPlaintextAsync(artifact, privateKey);
      return JsonSerializer.Deserialize<NodeConfigArtifactContent>(plaintext)
        ?? throw new InvalidOperationException("artifact payload is empty");
    }

    private async Task PopulateAsync()
    {
      await Db.ExecAsync("""
        INSERT INTO media_server_node (
          server_id, fs_id, onvif_id, logger_id, roi_id, analytics_id, name, active, configured)
        VALUES ($1, $2, $3, $4, '', '', $1, true, false);
        """, NodeId, Identity.FsId, Identity.OnvifId, Identity.LoggerId);
      await Db.ExecAsync("""
        INSERT INTO link_membership (
          authority_id, member_id, membership_id, link_id, active, next_session_number,
          accepted_session_number, recipient_public_key)
        VALUES ($1, $2, $3, $4, true, 1, 0, $5);
        """, AuthorityId, NodeId, MembershipId, LinkId, PublicKey);

      await Db.ExecAsync("""
        INSERT INTO media_mtx_server (
          id, name, host, webrtc_host, rtsp_port, webrtc_port, api_port, stun_url, server_id,
          publish_user, publish_pass, read_user, read_pass, transcode_hevc)
        VALUES ($1::uuid, 'mtx-local', '10.0.0.5', '10.0.0.5', 8554, 8889, 9997,
          'stun:stun.l.google.com:19302', $2, 'pub-user', 'pub-secret', 'read-user', 'read-secret', false);
        """, MediaMtxId, NodeId);
      await Db.ExecAsync(
        "UPDATE media_server_node SET media_mtx_server_id = $1::uuid WHERE server_id = $2;",
        MediaMtxId, NodeId);

      await Db.ExecAsync("""
        INSERT INTO recording_profile (
          id, name, mode, pre_record_seconds, post_record_seconds, segment_seconds,
          is_override_preset, is_builtin)
        VALUES ($1::uuid, 'manual-alarm', 'prealarm', 5, 5, 5, true, false);
        """, ManualProfileId);

      await Db.ExecAsync("""
        INSERT INTO recording_schedule (id, name, timezone, lead_in_seconds)
        VALUES ($1::uuid, 'night', 'Europe/Berlin', 5);
        """, ScheduleId);
      await Db.ExecAsync("""
        INSERT INTO recording_schedule_window (
          id, schedule_id, kind, day_of_week, date_value, start_second, end_second)
        VALUES (gen_random_uuid(), $1::uuid, 'weekly', 1, NULL, 0, 3600),
               (gen_random_uuid(), $1::uuid, 'date', NULL, '2026-12-31', 82800, 3600);
        """, ScheduleId);

      await Db.ExecAsync("""
        INSERT INTO storage (
          storage_id, root_path, reserved_bytes, disabled, owner_server_id, local_storage_id)
        VALUES ($1::uuid, $2, 1000, false, $3, $4::uuid);
        """, LogicalStorageId, RootPath, NodeId, LocalStorageId);

      await Db.ExecAsync("""
        INSERT INTO integration_manifest (integration_id, api_version, manifest)
        VALUES ('onvif', 1, $1::jsonb), ('adapter_a', 1, $2::jsonb);
        """, OnvifManifest, AdapterManifest);
      await Db.ExecAsync("""
        INSERT INTO integration_instance (
          integration_id, app_id, display_name, config, desired_state, managed_by, version, last_seen_at)
        VALUES ($1, $2, 'Adapter A', '{"endpoint":"local-a"}'::jsonb, 'running', 'defined', '1.0.0', now());
        INSERT INTO integration_instance_placement (app_id, deployment_node) VALUES ($2, $3);
        """, AdapterIntegration, AdapterAppId, NodeId);

      await AddCameraAsync(CameraId, "entrance", "camera-user", "camera-secret", withStreams: true);
      await AddCameraAsync(CameraMasterId, "master", "master-user", "master-secret", withStreams: false);
      await Db.ExecAsync("""
        INSERT INTO camera_stream (
          camera_id, stream_name, profile_token, path, web_rtc, recording_profile_id,
          override_profile_id, override_revision, recordable, declared_width, declared_height)
        VALUES ($1::uuid, 'main', 'token-main', 'rtsp://10.0.0.11/main', true, $2::uuid,
                $3::uuid, 1, true, 1920, 1080),
               ($1::uuid, 'alarm', 'token-alarm', 'rtsp://10.0.0.11/alarm', true, $2::uuid,
                NULL, 0, true, 640, 360);
        """, CameraId, ContinuousProfileId, ManualProfileId);
      await Db.ExecAsync(
        "INSERT INTO camera_states (camera_id, armed) VALUES ($1::uuid, true);", CameraId);
      await Db.ExecAsync("""
        INSERT INTO onvif_alarm_filter (id, camera_id, filter_text, timeout_seconds, text_filter)
        VALUES (gen_random_uuid(), $1::uuid, 'RuleEngine/Motion', 30, 'text-a');
        """, CameraId);
      await Db.ExecAsync("""
        INSERT INTO onvif_event_subscription (camera_id, subscribed, poll_timeout_seconds, message_limit)
        VALUES ($1::uuid, true, 7, 512);
        """, CameraId);
      await Db.ExecAsync("""
        INSERT INTO device_settings (camera_id, kind, token, name)
        VALUES ($1::uuid, 'digital_input', 'in1', 'Door');
        """, CameraId);
      await Db.ExecAsync("""
        INSERT INTO analytics_watch (
          camera_id, stream_name, enabled, classes, min_confidence, sample_fps,
          attach_debug_crops, timeout_seconds, store_embeddings)
        VALUES ($1::uuid, 'main', true, 'person', 0.7, 2, true, 15, true);
        """, CameraId);
      await Db.ExecAsync("""
        INSERT INTO ptz_calibration (
          camera_id, pan_dx, pan_dy, tilt_dx, tilt_dy, confidence, method)
        VALUES ($1::uuid, 0.1, 0.2, 0.3, 0.4, 0.9, 'auto');
        """, CameraId);
      await Db.ExecAsync("""
        INSERT INTO ptz_tracking_policy (camera_id, enabled, kinds, sources)
        VALUES ($1::uuid, true, 'person', 'cv,onvif');
        """, CameraId);
      await Db.ExecAsync("""
        INSERT INTO ptz_slave_binding (slave_camera_id, master_camera_id, method)
        VALUES ($1::uuid, $2::uuid, 'presets');
        INSERT INTO ptz_slave_binding_point (
          slave_camera_id, ordinal, master_x, master_y, pan, tilt, preset_token, preset_name)
        VALUES ($1::uuid, 0, 0.5, 0.5, 1.5, -2.5, 'p1', 'Entrance');
        """, CameraId, CameraMasterId);
      await Db.ExecAsync(
        "INSERT INTO camera_schedule (camera_id, schedule_id) VALUES ($1::uuid, $2::uuid);",
        CameraId, ScheduleId);
      await Db.ExecAsync(
        "INSERT INTO camera_storage (camera_id, storage_id, priority) VALUES ($1::uuid, $2::uuid, 0);",
        CameraId, LogicalStorageId);

      var adapterDevice = Guid.NewGuid().ToString();
      await Db.ExecAsync("""
        INSERT INTO device (id, kind, integration, name, enabled, generation, instance_app_id)
        VALUES ($1::uuid, 'sensor', $2, 'Adapter A device', true, $3::uuid, $4);
        """, adapterDevice, AdapterIntegration, Guid.NewGuid().ToString(), AdapterAppId);
      await Db.ExecAsync("""
        INSERT INTO device_config (device_id, schema_version, config)
        VALUES ($1::uuid, 1, '{"zone":"north","token":"adapter-secret"}'::jsonb);
        """, adapterDevice);
    }

    private async Task AddCameraAsync(
      string cameraId, string name, string user, string pass, bool withStreams)
    {
      await Db.ExecAsync("""
        INSERT INTO device (id, kind, integration, name, enabled, generation)
        VALUES ($1::uuid, 'camera', 'onvif', $2, true, $3::uuid);
        """, cameraId, name, Guid.NewGuid().ToString());
      await Db.ExecAsync("""
        INSERT INTO camera_setup (
          camera_id, server_id, name, cred_user, cred_pass, onvif_ip, onvif_port, onvif_xaddr)
        VALUES ($1::uuid, $2, $3, $4, $5, '10.0.0.11', 80, 'http://10.0.0.11/onvif');
        """, cameraId, NodeId, name, user, pass);
      if (!withStreams)
      {
        await Db.ExecAsync("""
          INSERT INTO camera_stream (
            camera_id, stream_name, profile_token, path, web_rtc, recording_profile_id, recordable)
          VALUES ($1::uuid, 'main', 'token-master', 'rtsp://10.0.0.12/main', true, $2::uuid, true);
          """, cameraId, ContinuousProfileId);
      }
    }
  }

  private sealed class TempDatabase : IAsyncDisposable
  {
    private TempDatabase(string name, string connectionString, NpgsqlDataSource source,
      IDbContextFactory<VmsCfgDbContext> factory)
    {
      Name = name;
      ConnectionString = connectionString;
      Source = source;
      Factory = factory;
    }

    public string Name { get; }
    public string ConnectionString { get; }
    public NpgsqlDataSource Source { get; }
    public IDbContextFactory<VmsCfgDbContext> Factory { get; }

    public NodeConfigArtifactService ArtifactsForSite() =>
      new(Factory, Source, NullLogger<NodeConfigArtifactService>.Instance);

    public static async Task<TempDatabase> CreateAsync()
    {
      var builder = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN")!);
      var name = "ta_apply_test_" + Guid.NewGuid().ToString("N")[..12];
      var adminBuilder = new NpgsqlConnectionStringBuilder(builder.ConnectionString)
      {
        Database = "postgres", Pooling = false,
      };
      await using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
      {
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {name};", admin);
        await create.ExecuteNonQueryAsync();
      }
      var dbBuilder = new NpgsqlConnectionStringBuilder(builder.ConnectionString)
      {
        Database = name, Pooling = false,
      };
      await using (var migrationSource = new NpgsqlDataSourceBuilder(dbBuilder.ConnectionString).Build())
      {
        await new VmsDbMigrator(migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
          "hashtext('ta_vms_schema_migrations')").MigrateAsync();
      }
      var source = new NpgsqlDataSourceBuilder(dbBuilder.ConnectionString).Build();
      var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
      return new TempDatabase(name, dbBuilder.ConnectionString, source,
        new PooledDbContextFactory<VmsCfgDbContext>(options));
    }

    public async Task ExecAsync(string sql, params object[] values)
    {
      foreach (var statement in sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
      {
        await using var command = Source.CreateCommand(statement);
        foreach (var value in values)
          command.Parameters.AddWithValue(value);
        await command.ExecuteNonQueryAsync();
      }
    }

    public async Task<object?> ScalarAsync(string sql, params object[] values)
    {
      await using var command = Source.CreateCommand(sql);
      foreach (var value in values)
        command.Parameters.AddWithValue(value);
      return await command.ExecuteScalarAsync();
    }

    public async Task<object?[]> SingleRowAsync(string sql, params object[] values)
    {
      await using var command = Source.CreateCommand(sql);
      foreach (var value in values)
        command.Parameters.AddWithValue(value);
      await using var reader = await command.ExecuteReaderAsync();
      if (!await reader.ReadAsync())
        throw new InvalidOperationException("expected one row");
      var row = new object?[reader.FieldCount];
      for (var i = 0; i < row.Length; i++)
        row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
      return row;
    }

    public async Task<long> CountAsync(string sql, params object[] values)
    {
      var value = await ScalarAsync(sql, values);
      return value is long count ? count : Convert.ToInt64(value);
    }

    public async Task<DbNodeConfigCopy> CopyAsync(NodeConfigArtifactDownload artifact)
    {
      await using var db = await Factory.CreateDbContextAsync();
      return await db.NodeConfigCopies.AsNoTracking().SingleAsync(c =>
        c.ServerId == artifact.Descriptor.ServerId &&
        c.Generation == artifact.Descriptor.Generation);
    }

    public async ValueTask DisposeAsync()
    {
      await Source.DisposeAsync();
      var builder = new NpgsqlConnectionStringBuilder(ConnectionString)
      {
        Database = "postgres", Pooling = false,
      };
      await using var admin = new NpgsqlConnection(builder.ConnectionString);
      await admin.OpenAsync();
      await using var terminate = new NpgsqlCommand(
        "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = $1 AND pid <> pg_backend_pid();",
        admin);
      terminate.Parameters.AddWithValue(Name);
      await terminate.ExecuteNonQueryAsync();
      await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {Name};", admin);
      await drop.ExecuteNonQueryAsync();
    }
  }
}

internal static class NodeConfigArtifactServiceTestExtensions
{
  public static async Task<NodeConfigArtifactDownload> PrepareDownloadAsync(
    this NodeConfigArtifactService service, string serverId, CancellationToken ct)
  {
    var descriptor = await service.PrepareAsync(serverId, ct);
    return await service.OpenDownloadAsync(
      descriptor.AuthorityId, descriptor.MembershipId, descriptor.ServerId,
      descriptor.Generation, ct);
  }
}
