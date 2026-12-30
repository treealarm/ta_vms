using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapr.Client;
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
public sealed class NodeConfigApplyPostgresTests
{
  private const string AuthorityId = "authority-apply";
  private const string NodeId = "node-apply";
  private const string MembershipId = "membership-apply";
  private const string LinkId = "link-apply";
  private const string ContinuousProfileId = "00000000-0000-0000-0000-000000000001";
  private const string CameraKind = "camera";
  private const string OnvifIntegration = "onvif";
  private const string AdapterIntegration = "adapter_a";
  private const string AdapterAppId = "adapter-a-1";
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
        NullLogger<CameraStorage>.Instance);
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
    await AssertRejected(() => nodeFixture.ApplyAsync(missingRoot), "does not exist");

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

  private sealed class TestServerCallContext : ServerCallContext
  {
    public static TestServerCallContext Default { get; } = new();
    protected override string MethodCore => "test";
    protected override string HostCore => "localhost";
    protected override string PeerCore => "ipv4:127.0.0.1:1";
    protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(1);
    protected override Metadata RequestHeadersCore { get; } = [];
    protected override CancellationToken CancellationTokenCore => default;
    protected override Metadata ResponseTrailersCore { get; } = [];
    protected override Status StatusCore { get; set; }
    protected override WriteOptions? WriteOptionsCore { get; set; }
    protected override AuthContext AuthContextCore => null!;
    protected override ContextPropagationToken CreatePropagationTokenCore(
      ContextPropagationOptions? options) => throw new NotSupportedException();
    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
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

    public Task<NodeConfigApplyReport> ApplyAsync(
      NodeConfigArtifactDownload artifact, NodeConfigInvalidationDispatcher? dispatcher = null,
      NodeConfigProcessExporter? exporter = null) =>
      Service(dispatcher, exporter).ApplyAsync(artifact, CancellationToken.None);

    public NodeConfigInvalidationDispatcher Dispatcher(INodeConfigBusPublisher publisher) =>
      new(Db.Factory, Db.Source, publisher, NullLogger<NodeConfigInvalidationDispatcher>.Instance);

    public NodeConfigGenerationStorage GenerationStorage() =>
      new(Db.Factory, DeploymentProfile.FromRole("node", null));

    public Task<NodeConfigApplyState> InspectAsync(NodeConfigProcessExporter? exporter = null) =>
      Service(processExporter: exporter).InspectAsync(CancellationToken.None);

    public Task<NodeConfigApplyState> GetStateAsync() =>
      Service().GetStateAsync(CancellationToken.None);

    public NodeConfigApplyService ApplyService(NodeConfigProcessExporter? exporter = null) =>
      Service(processExporter: exporter);

    public IntegrationRegistry LocalRegistry() => new(
      Db.Source, Db.Factory, NullLogger<IntegrationRegistry>.Instance,
      DeploymentProfile.FromRole("node", null));

    private NodeConfigApplyService Service(
      NodeConfigInvalidationDispatcher? dispatcher = null,
      NodeConfigProcessExporter? processExporter = null) => new(
      Db.Factory, Db.Source, NullLogger<NodeConfigApplyService>.Instance,
      DeploymentProfile.FromRole("node", null), Identity, () => PrivateKey,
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
