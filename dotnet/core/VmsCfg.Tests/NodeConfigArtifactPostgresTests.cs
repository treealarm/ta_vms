using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsJournal;
using VmsDb;

namespace VmsCfg.Tests;

/// <summary>
/// Plan 47d §1 node configuration artifacts: one repeatable-read snapshot of ta_cfg, only the
/// addressed node's declarative slice and own secrets, no runtime fields or neighbor secrets,
/// immutable CAS storage, and envelope encryption for the active membership (at rest and in
/// transit). Needs PostgreSQL; runs when VMS_CFG_TEST_DSN is set.
/// </summary>
[Collection("VmsCfgPostgres")]
public sealed class NodeConfigArtifactPostgresTests
{
  private const string AuthorityId = "site-artifact-1";
  private const string CameraKind = "camera";
  private const string ContinuousProfileId = "00000000-0000-0000-0000-000000000001";
  private const string SecretCameraA = "camera-a-secret";
  private const string SecretCameraB = "camera-b-secret";
  private const string SecretPublishOwn = "publish-own-secret";
  private const string SecretPublishShared = "publish-shared-secret";
  private const string SecretReadOwn = "read-own-secret";
  private const string SecretAdapterB = "adapter-b-secret";

  [PostgresFact]
  public async Task Artifact_carries_the_addressed_node_slice_without_runtime_or_neighbor_secrets()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var service = db.Artifacts();
    var nodeA = "node-a";
    var nodeB = "node-b";
    var (publicA, privateA) = NewRsaKey();
    var (publicB, _) = NewRsaKey();
    await db.AddNodeAsync(nodeA);
    await db.AddNodeAsync(nodeB);
    await db.AddMembershipAsync(nodeA, "membership-a", publicA);
    await db.AddMembershipAsync(nodeB, "membership-b", publicB);

    var mtxOwnA = Guid.NewGuid().ToString();
    var mtxShared = Guid.NewGuid().ToString();
    var mtxB = Guid.NewGuid().ToString();
    await db.AddMediaMtxAsync(mtxOwnA, "mtx-own-a", nodeA, "pub-a", SecretPublishOwn, "read-a", SecretReadOwn);
    await db.AddMediaMtxAsync(mtxShared, "mtx-shared", null, "pub-s", SecretPublishShared, "read-s", "read-shared-secret");
    await db.AddMediaMtxAsync(mtxB, "mtx-b", nodeB, "pub-b", "publish-b-secret", "read-b", "read-b-secret");
    await db.SetNodeDefaultMediaMtxAsync(nodeA, mtxOwnA);
    await db.SetNodeDefaultMediaMtxAsync(nodeB, mtxB);

    var manualProfile = Guid.NewGuid();
    var alarmProfile = Guid.NewGuid();
    await db.AddProfileAsync(manualProfile, "manual-profile", "continuous");
    await db.AddProfileAsync(alarmProfile, "alarm-profile", "prealarm");

    var schedule = Guid.NewGuid();
    await db.AddScheduleAsync(schedule, "night-schedule", "Europe/Berlin", 5);
    await db.AddScheduleWindowAsync(schedule, "weekly", 1, null, 0, 3600);
    await db.AddScheduleWindowAsync(schedule, "date", null, "2026-12-31", 82800, 3600);

    var storageA = await db.AddStorageAsync(nodeA, "/data/a", 1_000);
    var storageB = await db.AddStorageAsync(nodeB, "/data/b-secret", 1_000);

    var cameraA1 = Guid.NewGuid().ToString();
    var cameraA2 = Guid.NewGuid().ToString();
    var cameraB = Guid.NewGuid().ToString();
    await db.AddCameraAsync(cameraA1, nodeA, "camera-a1", "user-a", SecretCameraA,
      mediaMtxServerId: null, onvifIp: "10.0.0.11", onvifPort: 80, onvifXaddr: "http://10.0.0.11/onvif");
    await db.AddCameraAsync(cameraA2, nodeA, "camera-a2", "user-a2", "camera-a2-secret",
      mediaMtxServerId: mtxShared, onvifIp: null, onvifPort: null, onvifXaddr: null);
    await db.AddCameraAsync(cameraB, nodeB, "camera-b", "user-b", SecretCameraB,
      mediaMtxServerId: null, onvifIp: null, onvifPort: null, onvifXaddr: null);

    await db.AddStreamAsync(cameraA1, "main", "token-main", "rtsp://10.0.0.11/main",
      recordingProfileId: ContinuousProfileId, overrideProfileId: manualProfile, alarmUntil: null,
      declaredWidth: 1920, declaredHeight: 1080);
    await db.AddStreamAsync(cameraA1, "alarm", "token-alarm", "rtsp://10.0.0.11/alarm",
      recordingProfileId: ContinuousProfileId, overrideProfileId: null,
      alarmUntil: DateTime.UtcNow.AddHours(1), declaredWidth: 640, declaredHeight: 360);
    await db.AddStreamAsync(cameraB, "main", "token-b", "rtsp://10.0.0.99/main",
      recordingProfileId: ContinuousProfileId, overrideProfileId: null, alarmUntil: null);

    await db.AddCameraStorageAsync(cameraA1, storageA, 0);
    await db.AddCameraStorageAsync(cameraA2, storageB, 1); // foreign storage: excluded from this node's slice
    await db.AssignScheduleAsync(cameraA1, schedule);
    await db.AddCameraStatesAsync(cameraA1, armed: true);
    await db.AddOnvifFilterAsync(cameraA1, "RuleEngine/Motion", 30, "text-a");
    await db.AddOnvifSubscriptionAsync(cameraA1, true, 7, 512);
    await db.AddDeviceSettingAsync(cameraA1, "digital_input", "in1", "Door");
    await db.AddWatchAsync(cameraA1, "main", true, "person", 0.7f, 2, true, 15, true);
    await db.AddPtzCalibrationAsync(cameraA1, 0.1f, 0.2f, 0.3f, 0.4f, 0.9f, "auto");
    await db.ExecAsync("""
      INSERT INTO ptz_tracking_policy (camera_id, enabled, kinds, sources)
      VALUES ($1::uuid, true, 'person', 'cv,onvif');
      """, cameraA1);
    await db.ExecAsync("""
      INSERT INTO ptz_slave_binding (slave_camera_id, master_camera_id, method)
      VALUES ($1::uuid, $2::uuid, 'presets');
      """, cameraA1, cameraA2);
    await db.ExecAsync("""
      INSERT INTO ptz_slave_binding_point (slave_camera_id, ordinal, master_x, master_y, pan, tilt, preset_token, preset_name)
      VALUES ($1::uuid, 0, 0.5, 0.5, 1.5, -2.5, 'p1', 'Entrance');
      """, cameraA1);

    var adapterA = "adapter_a";
    var adapterB = "adapter_b";
    await db.AddAdapterStackAsync(adapterA, nodeA, """{"endpoint":"local-a","token":"adapter-a-secret"}""",
      "adapter-a-1", "Adapter A");
    await db.AddAdapterStackAsync(adapterB, nodeB, $$"""{"endpoint":"remote-b","token":"{{SecretAdapterB}}"}""",
      "adapter-b-1", "Adapter B");

    var descriptor = await service.PrepareAsync(nodeA, CancellationToken.None);
    var (plaintext, json) = await DecryptAndParseAsync(service, descriptor, privateA);

    Assert.Equal(AuthorityId, descriptor.AuthorityId);
    Assert.Equal("membership-a", descriptor.MembershipId);
    Assert.Equal(nodeA, descriptor.ServerId);
    Assert.Equal(1, descriptor.SchemaVersion);
    Assert.Equal(plaintext.LongLength, descriptor.Length);
    Assert.Equal(Convert.ToHexString(SHA256.HashData(plaintext)).ToLowerInvariant(), descriptor.Sha256);

    using var doc = JsonDocument.Parse(plaintext);
    var root = doc.RootElement;
    Assert.Equal(nodeA, root.GetProperty("server_id").GetString());
    Assert.Equal(1, root.GetProperty("schema_version").GetInt32());
    var node = root.GetProperty("node");
    Assert.Equal(nodeA, node.GetProperty("server_id").GetString());
    Assert.Equal(nodeA + "-fs", node.GetProperty("fs_id").GetString());
    Assert.Equal(mtxOwnA, node.GetProperty("media_mtx_server_id").GetString());

    var cameras = root.GetProperty("cameras").EnumerateArray().ToList();
    Assert.Equal(2, cameras.Count);
    Assert.Equal(new[] { cameraA1, cameraA2 }.OrderBy(x => x), cameras.Select(c => c.GetProperty("camera_id").GetString()!).OrderBy(x => x));
    Assert.DoesNotContain(cameraB, plaintextText(plaintext));
    Assert.DoesNotContain(SecretCameraB, plaintextText(plaintext));
    Assert.DoesNotContain("/data/b-secret", plaintextText(plaintext));
    Assert.DoesNotContain("adapter-b-secret", plaintextText(plaintext));

    var camera1 = cameras.Single(c => c.GetProperty("camera_id").GetString() == cameraA1);
    Assert.Equal(SecretCameraA, camera1.GetProperty("cred_pass").GetString());
    Assert.Equal("10.0.0.11", camera1.GetProperty("onvif_ip").GetString());
    Assert.Equal(80, camera1.GetProperty("onvif_port").GetInt32());
    Assert.True(camera1.GetProperty("armed").GetBoolean());
    Assert.Equal(JsonValueKind.Null, camera1.GetProperty("media_mtx_server_id").ValueKind);
    Assert.Equal(mtxOwnA, camera1.GetProperty("effective_media_mtx_server_id").GetString());
    var streams = camera1.GetProperty("streams").EnumerateArray().ToList();
    var main = streams.Single(s => s.GetProperty("stream_name").GetString() == "main");
    var alarm = streams.Single(s => s.GetProperty("stream_name").GetString() == "alarm");
    Assert.Equal(manualProfile.ToString(), main.GetProperty("override_profile_id").GetString());
    Assert.Equal(JsonValueKind.Null, alarm.GetProperty("override_profile_id").ValueKind);
    Assert.Equal(1920, main.GetProperty("declared_width").GetInt32());
    Assert.Equal("RuleEngine/Motion", camera1.GetProperty("onvif_filters")[0].GetProperty("filter_text").GetString());
    Assert.Equal(7, camera1.GetProperty("onvif_subscription").GetProperty("poll_timeout_seconds").GetInt32());
    Assert.Equal("Door", root.GetProperty("parts")[0].GetProperty("name").GetString());
    Assert.Equal("main", camera1.GetProperty("watch").GetProperty("stream_name").GetString());
    Assert.Equal(0.9, camera1.GetProperty("ptz_calibration").GetProperty("confidence").GetSingle(), 4);
    Assert.Equal("presets", camera1.GetProperty("ptz_slave_binding").GetProperty("method").GetString());
    Assert.Equal("Entrance", camera1.GetProperty("ptz_slave_binding").GetProperty("points")[0].GetProperty("preset_name").GetString());
    Assert.Equal(schedule.ToString(), camera1.GetProperty("schedule_ids")[0].GetString());
    var assignment = Assert.Single(camera1.GetProperty("storage_assignments").EnumerateArray());
    Assert.Equal(storageA, assignment.GetProperty("storage_id").GetString());
    Assert.DoesNotContain(camera1.GetProperty("storage_assignments").EnumerateArray(), a => a.GetProperty("storage_id").GetString() == storageB);

    var camera2 = cameras.Single(c => c.GetProperty("camera_id").GetString() == cameraA2);
    Assert.Equal(mtxShared, camera2.GetProperty("media_mtx_server_id").GetString());
    Assert.Equal(mtxShared, camera2.GetProperty("effective_media_mtx_server_id").GetString());
    Assert.False(camera2.GetProperty("armed").GetBoolean());

    var schedules = root.GetProperty("recording_schedules").EnumerateArray().ToList();
    var scheduleJson = Assert.Single(schedules);
    Assert.Equal("Europe/Berlin", scheduleJson.GetProperty("timezone").GetString());
    Assert.Equal(2, scheduleJson.GetProperty("windows").GetArrayLength());
    Assert.Equal("2026-12-31", scheduleJson.GetProperty("windows").EnumerateArray()
      .Single(w => w.GetProperty("kind").GetString() == "date").GetProperty("date").GetString());

    var profileIds = root.GetProperty("recording_profiles").EnumerateArray()
      .Select(p => p.GetProperty("id").GetString()).ToList();
    Assert.Contains(manualProfile.ToString(), profileIds);
    Assert.Contains(ContinuousProfileId, profileIds);
    Assert.DoesNotContain(alarmProfile.ToString(), profileIds);

    var storages = root.GetProperty("storages").EnumerateArray().ToList();
    var storageJson = Assert.Single(storages);
    Assert.Equal(storageA, storageJson.GetProperty("storage_id").GetString());
    Assert.Equal(storageA, storageJson.GetProperty("local_storage_id").GetString());

    var mtxServers = root.GetProperty("media_mtx_servers").EnumerateArray().ToList();
    Assert.Equal(new[] { mtxOwnA, mtxShared }.OrderBy(x => x), mtxServers.Select(m => m.GetProperty("id").GetString()!).OrderBy(x => x));
    Assert.DoesNotContain(mtxServers, m => m.GetProperty("id").GetString() == mtxB);
    var mtxOwnJson = mtxServers.Single(m => m.GetProperty("id").GetString() == mtxOwnA);
    Assert.Equal(SecretPublishOwn, mtxOwnJson.GetProperty("publish_pass").GetString());
    // Read credentials travel only inside the addressee-encrypted artifact so the owner Node
    // executes WHEP without the Site web ever holding the read account.
    Assert.Equal("read-a", mtxOwnJson.GetProperty("read_user").GetString());
    Assert.Equal(SecretReadOwn, mtxOwnJson.GetProperty("read_pass").GetString());
    Assert.Equal(string.Empty, mtxOwnJson.GetProperty("site_prefix").GetString());
    Assert.False(mtxOwnJson.GetProperty("shared_across_sites").GetBoolean());
    Assert.DoesNotContain("read-b-secret", plaintextText(plaintext));
    Assert.DoesNotContain("publish-b-secret", plaintextText(plaintext));

    var devices = root.GetProperty("devices").EnumerateArray().ToList();
    Assert.Contains(devices, d => d.GetProperty("id").GetString() == cameraA1);
    Assert.Contains(devices, d => d.GetProperty("instance_app_id").GetString() == "adapter-a-1");
    Assert.DoesNotContain(devices, d => d.GetProperty("id").GetString() == cameraB);
    Assert.DoesNotContain(devices, d => d.GetProperty("instance_app_id").GetString() == "adapter-b-1");
    var adapterDevice = devices.Single(d => d.GetProperty("kind").GetString() != CameraKind);
    Assert.Equal("adapter_a", adapterDevice.GetProperty("integration").GetString());
    var configs = root.GetProperty("device_configs").EnumerateArray().ToList();
    var configJson = Assert.Single(configs);
    Assert.Equal(JsonValueKind.Object, configJson.GetProperty("config").ValueKind);
    Assert.Equal("north", configJson.GetProperty("config").GetProperty("zone").GetString());

    var manifests = root.GetProperty("integration_manifests").EnumerateArray().ToList();
    Assert.Contains(manifests, m => m.GetProperty("integration_id").GetString() == adapterA);
    Assert.DoesNotContain(manifests, m => m.GetProperty("integration_id").GetString() == adapterB);
    var instances = root.GetProperty("integration_instances").EnumerateArray().ToList();
    var instance = Assert.Single(instances);
    Assert.Equal("adapter-a-1", instance.GetProperty("app_id").GetString());
    Assert.Equal("local-a", instance.GetProperty("config").GetProperty("endpoint").GetString());
    Assert.Equal("running", instance.GetProperty("desired_state").GetString());

    // Runtime-only facts and neighbor/infrastructure secrets never appear as artifact fields.
    Assert.False(HasProperty(root, "schedule_active"));
    Assert.False(HasProperty(root, "alarm_override_until"));
    Assert.False(HasProperty(root, "last_seen_at"));
    Assert.False(HasProperty(root, "version"));
    Assert.DoesNotContain("alarm_override", plaintextText(plaintext));
    var database = await db.ReadArtifactBytesAsync(descriptor);
    Assert.False(ContainsBytes(database, Encoding.UTF8.GetBytes(SecretCameraA)));
    Assert.False(ContainsBytes(database, Encoding.UTF8.GetBytes(SecretPublishOwn)));
    Assert.False(Encoding.UTF8.GetString(database).Contains("camera-a-secret", StringComparison.Ordinal));
  }

  [PostgresFact]
  public async Task Artifact_uses_one_consistent_snapshot_and_immutable_cas_per_generation()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var service = db.Artifacts();
    var node = "node-snapshot";
    var (publicKey, privateKey) = NewRsaKey();
    await db.AddNodeAsync(node);
    await db.AddMembershipAsync(node, "membership-snapshot", publicKey);
    var camera = Guid.NewGuid().ToString();
    await db.AddCameraAsync(camera, node, "before-write", "u", "before-secret",
      null, null, null, null);
    var generationBefore = await db.GenerationAsync(node);

    NodeConfigArtifactInfo? snapshot = null;
    var addedCamera = Guid.NewGuid().ToString();
    snapshot = await service.PrepareAsync(node, async ct =>
    {
      // Committed concurrently after the snapshot was established at the generation count query.
      await using var connection = await db.Source.OpenConnectionAsync(ct);
      await using (var insert = new NpgsqlCommand("""
        INSERT INTO device (id, kind, integration, name, enabled, generation)
        VALUES ($1::uuid, 'camera', 'onvif', 'concurrent', true, gen_random_uuid());
        """, connection))
      {
        insert.Parameters.AddWithValue(addedCamera);
        await insert.ExecuteNonQueryAsync(ct);
      }
      await using (var setup = new NpgsqlCommand("""
        INSERT INTO camera_setup (camera_id, server_id, name, cred_pass)
        VALUES ($1::uuid, $2, 'concurrent-camera', 'concurrent-secret');
        """, connection))
      {
        setup.Parameters.AddWithValue(addedCamera);
        setup.Parameters.AddWithValue(node);
        await setup.ExecuteNonQueryAsync(ct);
      }
    }, CancellationToken.None);
    Assert.NotNull(snapshot);
    var first = snapshot!;
    Assert.Equal((long)generationBefore, first.Generation);
    Assert.True((long)(await db.GenerationAsync(node)) > first.Generation);

    var (plaintext, json) = await DecryptAndParseAsync(service, first, privateKey);
    using var doc = JsonDocument.Parse(plaintext);
    var cameras = doc.RootElement.GetProperty("cameras").EnumerateArray().ToList();
    var only = Assert.Single(cameras);
    Assert.Equal(camera, only.GetProperty("camera_id").GetString());
    Assert.Equal("before-write", only.GetProperty("name").GetString());
    Assert.DoesNotContain("concurrent-camera", plaintextText(plaintext));

    // A second build reads the new generation with the concurrent camera, while repeating the
    // same generation returns exactly the previously saved bytes (immutable CAS).
    var second = await service.PrepareAsync(node, CancellationToken.None);
    Assert.True(second.Generation > first.Generation);
    var secondPlain = await DecryptAsync(service, second, privateKey);
    Assert.Contains("concurrent-camera", plaintextText(secondPlain));
    var repeated = await service.PrepareAsync(node, CancellationToken.None);
    Assert.Equal(second.Sha256, repeated.Sha256);
    Assert.True(second.WrappedKey.SequenceEqual(repeated.WrappedKey));
    Assert.True(second.Nonce.SequenceEqual(repeated.Nonce));
    var download1 = await service.OpenDownloadAsync(second.AuthorityId, second.MembershipId, second.ServerId, second.Generation, CancellationToken.None);
    var download2 = await service.OpenDownloadAsync(second.AuthorityId, second.MembershipId, second.ServerId, second.Generation, CancellationToken.None);
    Assert.Equal(download1.Ciphertext, download2.Ciphertext);
    Assert.Equal(second.CiphertextLength, download1.Ciphertext.LongLength);

    // Concurrent builders for one generation converge on one byte set.
    var sameGeneration = await Task.WhenAll(Enumerable.Range(0, 4)
      .Select(_ => service.PrepareAsync(node, CancellationToken.None)));
    Assert.Single(sameGeneration.Select(d => d.Sha256).Distinct());
    Assert.Equal(1, await db.ArtifactCountAsync(node, second.Generation));
  }

  [PostgresFact]
  public async Task Artifact_requires_active_membership_and_recipient_key_and_streams_ciphertext_chunks()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var service = db.Artifacts();
    var node = "node-chunks";
    var (publicKey, privateKey) = NewRsaKey();
    var (_, wrongPrivateKey) = NewRsaKey();
    await db.AddNodeAsync(node);
    await db.AddMembershipAsync(node, "membership-chunks", recipientPublicKey: string.Empty);
    var padding = new string('x', 1_000);
    var firstCamera = Guid.NewGuid().ToString();
    await db.AddCameraAsync(firstCamera, node, "camera-0", "u", "chunk-secret", null, null, null, null);
    for (var i = 1; i < 700; i++)
      await db.AddCameraAsync(Guid.NewGuid().ToString(), node, $"camera-{i}-{padding}", "u", "p", null, null, null, null);

    var noKey = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      service.PrepareAsync(node, CancellationToken.None));
    Assert.Contains("recipient public key", noKey.Message);

    await db.SetRecipientKeyAsync(node, publicKey);
    var descriptor = await service.PrepareAsync(node, CancellationToken.None);
    Assert.True(descriptor.CiphertextLength > NodeConfigArtifactService.MaxChunkBytes);
    var plaintext = await DecryptAsync(service, descriptor, privateKey);
    Assert.Equal(descriptor.Length, plaintext.LongLength);
    var download = await service.OpenDownloadAsync(
      descriptor.AuthorityId, descriptor.MembershipId, descriptor.ServerId,
      descriptor.Generation, CancellationToken.None);
    var aad = NodeConfigArtifactCipher.AssociatedData(
      descriptor.AuthorityId, descriptor.MembershipId, descriptor.ServerId,
      descriptor.Generation, descriptor.SchemaVersion, descriptor.Length, descriptor.Sha256);
    Assert.ThrowsAny<CryptographicException>(() =>
      NodeConfigArtifactCipher.Decrypt(
        descriptor.WrappedKey, descriptor.Nonce, download.Ciphertext, aad, wrongPrivateKey));

    var tamperedAad = NodeConfigArtifactCipher.AssociatedData(
      descriptor.AuthorityId, descriptor.MembershipId, descriptor.ServerId,
      descriptor.Generation + 1, descriptor.SchemaVersion, descriptor.Length, descriptor.Sha256);
    Assert.ThrowsAny<CryptographicException>(() =>
      NodeConfigArtifactCipher.Decrypt(
        descriptor.WrappedKey, descriptor.Nonce, download.Ciphertext, tamperedAad, privateKey));

    var cfg = CfgForArtifacts(service);
    var reply = await cfg.PrepareNodeConfigArtifact(
      new PrepareNodeConfigArtifactRequest { ServerId = node }, TestServerCallContext.Default);
    Assert.Equal(descriptor.Sha256, reply.Sha256);
    var writer = new CollectingStreamWriter<NodeConfigArtifactChunk>();
    await cfg.FetchNodeConfigArtifact(new FetchNodeConfigArtifactRequest
    {
      AuthorityId = descriptor.AuthorityId,
      MembershipId = descriptor.MembershipId,
      ServerId = descriptor.ServerId,
      Generation = (ulong)descriptor.Generation,
    }, writer, TestServerCallContext.Default);
    Assert.True(writer.Messages.Count >= 2);
    Assert.All(writer.Messages, chunk =>
    {
      Assert.True(chunk.Data.Length <= NodeConfigArtifactService.MaxChunkBytes);
      Assert.Equal((ulong)descriptor.CiphertextLength, chunk.TotalLength);
    });
    Assert.Equal(Enumerable.Range(0, writer.Messages.Count).Select(i => (ulong)((long)i * NodeConfigArtifactService.MaxChunkBytes)),
      writer.Messages.Select(c => c.Offset));
    var concatenated = writer.Messages.SelectMany(c => c.Data.ToByteArray()).ToArray();
    Assert.Equal(download.Ciphertext, concatenated);

    await db.SetMembershipActiveAsync(node, false);
    var inactive = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      service.PrepareAsync(node, CancellationToken.None));
    Assert.Contains("active link membership", inactive.Message);
    var fetchRefused = await Assert.ThrowsAsync<RpcException>(() =>
      cfg.FetchNodeConfigArtifact(new FetchNodeConfigArtifactRequest
      {
        AuthorityId = descriptor.AuthorityId,
        MembershipId = descriptor.MembershipId,
        ServerId = descriptor.ServerId,
        Generation = (ulong)descriptor.Generation,
      }, new CollectingStreamWriter<NodeConfigArtifactChunk>(), TestServerCallContext.Default));
    Assert.Equal(StatusCode.FailedPrecondition, fetchRefused.StatusCode);
  }

  [PostgresFact]
  public async Task Artifact_rejects_disallowed_or_missing_mediatx_and_does_not_infer_a_default()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var service = db.Artifacts();
    var nodeA = "node-mtx-a";
    var nodeB = "node-mtx-b";
    var (publicA, privateA) = NewRsaKey();
    await db.AddNodeAsync(nodeA);
    await db.AddNodeAsync(nodeB);
    await db.AddMembershipAsync(nodeA, "membership-mtx-a", publicA);
    var ownA = Guid.NewGuid().ToString();
    var ownB = Guid.NewGuid().ToString();
    await db.AddMediaMtxAsync(ownA, "mtx-own-a", nodeA, "pub-a", "pass-a", "", "");
    await db.AddMediaMtxAsync(ownB, "mtx-own-b", nodeB, "pub-b", "pass-b", "", "");
    var camera = Guid.NewGuid().ToString();
    await db.AddCameraAsync(camera, nodeA, "camera", "u", "p", mediaMtxServerId: ownB,
      onvifIp: null, onvifPort: null, onvifXaddr: null);

    var disallowed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      service.PrepareAsync(nodeA, CancellationToken.None));
    Assert.Contains(ownB, disallowed.Message);
    Assert.Contains(nodeB, disallowed.Message);

    await db.ExecuteUpdateAsync("UPDATE camera_setup SET media_mtx_server_id = NULL WHERE camera_id = $1::uuid;", camera);
    var noDefault = await service.PrepareAsync(nodeA, CancellationToken.None);
    var noDefaultJson = await DecryptAndParseJsonAsync(service, noDefault, privateA);
    var noDefaultCamera = noDefaultJson.GetProperty("cameras").EnumerateArray().Single();
    Assert.Equal(JsonValueKind.Null, noDefaultCamera.GetProperty("media_mtx_server_id").ValueKind);
    Assert.Equal(JsonValueKind.Null, noDefaultCamera.GetProperty("effective_media_mtx_server_id").ValueKind);
    Assert.Empty(noDefaultJson.GetProperty("media_mtx_servers").EnumerateArray());
    Assert.False(HasProperty(noDefaultJson, "schedule_active"));

    await db.SetNodeDefaultMediaMtxAsync(nodeA, ownB);
    var disallowedDefault = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      service.PrepareAsync(nodeA, CancellationToken.None));
    Assert.Contains(ownB, disallowedDefault.Message);
    Assert.Contains(nodeA, disallowedDefault.Message);
  }

  [PostgresFact]
  public async Task Artifact_cas_refuses_a_second_different_byte_set_for_the_same_generation()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var service = db.Artifacts();
    var node = "node-conflict";
    var (publicKey, _) = NewRsaKey();
    await db.AddNodeAsync(node);
    await db.AddMembershipAsync(node, "membership-conflict", publicKey);
    var camera = Guid.NewGuid().ToString();
    await db.AddCameraAsync(camera, node, "camera", "u", "p", null, null, null, null);
    var generation = await db.GenerationAsync(node);
    var membership = await db.MembershipIdAsync(node);
    await db.InsertConflictingArtifactAsync(node, membership, generation);

    var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      service.PrepareAsync(node, CancellationToken.None));
    Assert.Contains("already exists with different content", conflict.Message);
  }

  [PostgresFact]
  public async Task Artifact_compiles_only_local_reactions_for_the_nodes_own_cameras()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var nodeA = "node-a";
    var nodeB = "node-b";
    var (publicA, privateA) = NewRsaKey();
    var (publicB, _) = NewRsaKey();
    await db.AddNodeAsync(nodeA);
    await db.AddNodeAsync(nodeB);
    await db.AddMembershipAsync(nodeA, "membership-a", publicA);
    await db.AddMembershipAsync(nodeB, "membership-b", publicB);
    var camA = Guid.NewGuid().ToString();
    var camB = Guid.NewGuid().ToString();
    await db.AddCameraAsync(camA, nodeA, "camera-a", "u", "p", null, null, null, null);
    await db.AddCameraAsync(camB, nodeB, "camera-b", "u", "p", null, null, null, null);

    var inputObject = Guid.NewGuid().ToString();
    var zoneObject = Guid.NewGuid().ToString();
    var panelId = Guid.NewGuid().ToString();
    var mapDocument = new MapSliceDocument
    {
      ServerId = nodeA,
      Parts =
      [
        new MapSliceDevicePart
        {
          ObjectId = inputObject,
          SourceKind = "camera",
          SourceId = camA,
          PartKind = "digital_input",
          PartToken = "input1",
        },
        new MapSliceDevicePart
        {
          ObjectId = zoneObject,
          SourceKind = "fire_panel",
          SourceId = panelId,
          PartKind = "zone",
          PartToken = "zone-1",
        },
      ],
      Arming = new MapSliceArmingPlan
      {
        Subjects =
        [
          new MapSliceArmingSubject
          {
            ObjectId = inputObject,
            SourceKind = "camera",
            SourceId = camA,
            PartKind = "digital_input",
            PartToken = "input1",
            Armed = true,
            AlarmEnabled = true,
            TriggerOn = "closed",
          },
        ],
      },
    };
    MapSliceCodec.Validate(mapDocument);
    var payload = MapSliceCodec.Serialize(mapDocument);
    var source = new FakeMapSource
    {
      Payload = payload,
      OnGet = (serverId, inputs, ct) =>
        Task.FromResult(Descriptor(serverId, 1, inputs, payload)),
    };
    var service = new NodeConfigArtifactService(
      db.Factory, db.Source, NullLogger<NodeConfigArtifactService>.Instance, source,
      new MapSliceStagingBudget());

    var retain = JsonSerializer.Serialize(new { cameras = new[] { camA }, timeout_seconds = 30 });
    var retainB = JsonSerializer.Serialize(new { cameras = new[] { camB }, timeout_seconds = 30 });
    var selectorA = JsonSerializer.Serialize(new { camera_ids = new[] { camA } });
    var selectorB = JsonSerializer.Serialize(new { camera_ids = new[] { camB } });
    var localSensor = await db.AddSubscriptionAsync(
      "local-sensor", true, "sensor", selectorA, "armed", 0,
      [(0, "retain_recording", retain)]);
    var localPanel = await db.AddSubscriptionAsync(
      "local-panel", true, "device_state",
      JsonSerializer.Serialize(new
      {
        object_ids = new[] { zoneObject },
        props = new { state = "FIRE_ALARM" },
      }), "any", 0,
      [(0, "retain_recording", retain)]);
    await db.AddSubscriptionAsync(
      "foreign-camera", true, "sensor", selectorB, "any", 0,
      [(0, "retain_recording", retainB)]);
    await db.AddSubscriptionAsync(
      "mixed-action", true, "sensor", selectorA, "any", 0,
      [(0, "retain_recording", retain),
       (1, "set_relay", JsonSerializer.Serialize(new { camera_id = camA, token = "relay1", active = true }))]);
    await db.AddSubscriptionAsync(
      "foreign-target", true, "sensor", selectorA, "any", 0,
      [(0, "retain_recording", retainB)]);
    await db.AddSubscriptionAsync(
      "panel-source-camera", true, "device_state",
      JsonSerializer.Serialize(new { props = new { source_kind = "fire_panel" } }), "any", 0,
      [(0, "retain_recording",
        JsonSerializer.Serialize(new { cameras = new[] { "source_camera" }, timeout_seconds = 30 }))]);

    var descriptor = await service.PrepareAsync(nodeA, CancellationToken.None);
    var json = await DecryptAndParseJsonAsync(service, descriptor, privateA);
    var compiled = json.GetProperty("local_reactions").EnumerateArray()
      .Select(r => r.GetProperty("subscription_id").GetString())
      .ToList();
    Assert.Equal(
      new[] { localSensor.ToString("D"), localPanel.ToString("D") }.OrderBy(x => x),
      compiled.OrderBy(x => x));

    // What the admin GUI shows as local for this node is exactly what the artifact carries: an
    // unsupported local subscription is marked site_only with a reason, never left silently
    // "local" while the compiler skips it.
    var storage = new EventSubscriptionStorage(
      db.Factory, DeploymentProfile.FromRole("site", null));
    var markedLocal = (await storage.ListAsync(CancellationToken.None))
      .Where(s => string.Equals(s.ExecutionScope, EventSubscriptionAvailability.Local,
                    StringComparison.Ordinal) &&
                  (string.Equals(s.ExecutionDetail, "any_node", StringComparison.Ordinal) ||
                   string.Equals(s.ExecutionDetail, $"node:{nodeA}", StringComparison.Ordinal)))
      .Select(s => s.Id)
      .OrderBy(x => x)
      .ToList();
    Assert.Equal(markedLocal, compiled.OrderBy(x => x).Select(x => x!).ToList());
  }

  [PostgresFact]
  public async Task MapSliceInputsIncludeDevicesOfIntegrationInstancesPlacedOnTheNode()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var node = "node-placed-device";
    var (publicKey, privateKey) = NewRsaKey();
    await db.AddNodeAsync(node);
    await db.AddMembershipAsync(node, "membership-placed-device", publicKey);
    await db.AddAdapterStackAsync("bacnet", node, """{"poll_interval_seconds":5}""",
      "vmsbacnet-1", "Fire panel");
    var deviceId = (string)(await db.ScalarAsync(
      "SELECT id::text FROM device WHERE instance_app_id = 'vmsbacnet-1';"))!;
    var payload = MapSliceCodec.Serialize(new MapSliceDocument { ServerId = node });
    var seenInputs = new List<IReadOnlyList<MapInputVersion>>();
    var source = new FakeMapSource
    {
      Payload = payload,
      OnGet = (serverId, inputs, ct) =>
      {
        seenInputs.Add(inputs);
        return Task.FromResult(Descriptor(serverId, 1, inputs, payload));
      },
    };
    var service = new NodeConfigArtifactService(
      db.Factory, db.Source, NullLogger<NodeConfigArtifactService>.Instance, source,
      new MapSliceStagingBudget());

    var descriptor = await service.PrepareAsync(node, CancellationToken.None);
    var json = await DecryptAndParseJsonAsync(service, descriptor, privateKey);

    var deviceInput = Assert.Single(seenInputs, inputs =>
      inputs.Any(v => v.Name == $"device:{deviceId}"));
    Assert.Equal("1", deviceInput.Single(v => v.Name == $"device:{deviceId}").Version);
    var device = Assert.Single(json.GetProperty("devices").EnumerateArray(),
      d => d.GetProperty("id").GetString() == deviceId);
    Assert.Equal("vmsbacnet-1", device.GetProperty("instance_app_id").GetString());
  }

  [PostgresFact]
  public async Task Map_slice_retries_when_ta_cfg_inputs_change_during_the_network_read()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var node = "node-map-inputs";
    var (publicKey, privateKey) = NewRsaKey();
    await db.AddNodeAsync(node);
    await db.AddMembershipAsync(node, "membership-map-inputs", publicKey);
    var camera = Guid.NewGuid().ToString();
    await db.AddCameraAsync(camera, node, "camera", "u", "p", null, null, null, null);

    var payloads = new Dictionary<ulong, byte[]>
    {
      [1] = Encoding.UTF8.GetBytes("{\"map_revision\":1,\"rules\":\"old\"}"),
      [2] = Encoding.UTF8.GetBytes("{\"map_revision\":2,\"rules\":\"new\"}"),
    };
    var seenInputs = new List<IReadOnlyList<MapInputVersion>>();
    var source = new FakeMapSource
    {
      OnGet = async (serverId, inputs, ct) =>
      {
        seenInputs.Add(inputs);
        var revision = (ulong)seenInputs.Count;
        if (seenInputs.Count == 1)
        {
          // A declaration write commits while the map is answering; the old inputs must not be
          // mixed with the new ta_cfg state.
          await db.ExecAsync(
            "UPDATE device SET config_revision = config_revision + 1 WHERE id = $1::uuid;", camera);
        }
        return Descriptor(serverId, revision, inputs, payloads[revision]);
      },
      OnFetch = (serverId, revision, ct) => Parts(payloads[revision], ct),
    };
    var service = new NodeConfigArtifactService(
      db.Factory, db.Source, NullLogger<NodeConfigArtifactService>.Instance, source,
      new MapSliceStagingBudget());

    var descriptor = await service.PrepareAsync(node, CancellationToken.None);
    var json = await DecryptAndParseJsonAsync(service, descriptor, privateKey);
    var mapSlice = json.GetProperty("map_slice");
    Assert.Equal(2, seenInputs.Count);
    var firstDevice = seenInputs[0].Single(v => v.Name == $"device:{camera}").Version;
    var secondDevice = seenInputs[1].Single(v => v.Name == $"device:{camera}").Version;
    Assert.Equal("1", firstDevice);
    Assert.Equal("2", secondDevice);
    Assert.Equal(2UL, mapSlice.GetProperty("revision").GetUInt64());
    Assert.Equal(payloads[2], Convert.FromBase64String(mapSlice.GetProperty("payload_base64").GetString()!));
    Assert.DoesNotContain("old", plaintextText(Encoding.UTF8.GetBytes(mapSlice.GetRawText())));
    Assert.Equal(2L, await db.MapReferenceRevisionAsync(node));
    Assert.Equal((long)descriptor.Generation, (long)await db.GenerationAsync(node));
  }

  [PostgresFact]
  public async Task Map_slice_restarts_with_new_revision_when_the_old_one_disappears_mid_download()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var node = "node-map-missing";
    var (publicKey, privateKey) = NewRsaKey();
    await db.AddNodeAsync(node);
    await db.AddMembershipAsync(node, "membership-map-missing", publicKey);
    var camera = Guid.NewGuid().ToString();
    await db.AddCameraAsync(camera, node, "camera", "u", "p", null, null, null, null);

    var payloadOld = Encoding.UTF8.GetBytes("{\"slice\":\"vanished\"}");
    var payloadNew = Encoding.UTF8.GetBytes("{\"slice\":\"replacement\"}");
    var gets = 0;
    var source = new FakeMapSource
    {
      OnGet = (serverId, inputs, ct) =>
      {
        gets++;
        var revision = gets == 1 ? 5UL : 6UL;
        return Task.FromResult(Descriptor(
          serverId, revision, inputs, revision == 5 ? payloadOld : payloadNew));
      },
      OnFetch = (serverId, revision, ct) =>
        MissingFetch(payloadOld, payloadNew, revision, ct),
    };
    var service = new NodeConfigArtifactService(
      db.Factory, db.Source, NullLogger<NodeConfigArtifactService>.Instance, source,
      new MapSliceStagingBudget());

    var descriptor = await service.PrepareAsync(node, CancellationToken.None);
    var json = await DecryptAndParseJsonAsync(service, descriptor, privateKey);
    Assert.Equal(2, gets);
    Assert.Equal(6UL, json.GetProperty("map_slice").GetProperty("revision").GetUInt64());
    Assert.Equal(payloadNew,
      Convert.FromBase64String(json.GetProperty("map_slice").GetProperty("payload_base64").GetString()!));
    Assert.Equal(6L, await db.MapReferenceRevisionAsync(node));
  }

  [PostgresFact]
  public async Task Map_slice_reference_change_bumps_generation_and_revision_is_immutable()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var node = "node-map-revisions";
    var (publicKey, privateKey) = NewRsaKey();
    await db.AddNodeAsync(node);
    await db.AddMembershipAsync(node, "membership-map-revisions", publicKey);
    var camera = Guid.NewGuid().ToString();
    await db.AddCameraAsync(camera, node, "camera", "u", "p", null, null, null, null);

    var source = new FakeMapSource
    {
      Revision = 1,
      Payload = Encoding.UTF8.GetBytes("{\"slice\":1}"),
    };
    var service = new NodeConfigArtifactService(
      db.Factory, db.Source, NullLogger<NodeConfigArtifactService>.Instance, source,
      new MapSliceStagingBudget());

    var first = await service.PrepareAsync(node, CancellationToken.None);
    var generation1 = await db.GenerationAsync(node);
    Assert.Equal((long)generation1, first.Generation);
    Assert.Equal(1L, await db.MapReferenceRevisionAsync(node));
    var json1 = await DecryptAndParseJsonAsync(service, first, privateKey);
    Assert.Equal(1UL, json1.GetProperty("map_slice").GetProperty("revision").GetUInt64());

    source.Revision = 2;
    source.Payload = Encoding.UTF8.GetBytes("{\"slice\":2}");
    var second = await service.PrepareAsync(node, CancellationToken.None);
    var generation2 = await db.GenerationAsync(node);
    Assert.True(generation2 > generation1);
    Assert.Equal((long)generation2, second.Generation);
    Assert.Equal(2L, await db.MapReferenceRevisionAsync(node));
    var json2 = await DecryptAndParseJsonAsync(service, second, privateKey);
    Assert.Equal(2UL, json2.GetProperty("map_slice").GetProperty("revision").GetUInt64());
    Assert.Equal(source.Payload,
      Convert.FromBase64String(json2.GetProperty("map_slice").GetProperty("payload_base64").GetString()!));

    // Same map revision/inputs: the reference is not rewritten, the generation does not move and
    // the CAS slot returns the already saved artifact bytes.
    var repeated = await service.PrepareAsync(node, CancellationToken.None);
    Assert.Equal(generation2, await db.GenerationAsync(node));
    Assert.Equal(second.Sha256, repeated.Sha256);
    Assert.Equal(second.Generation, repeated.Generation);

    // Periodic revision comparison catches a missed map-config signal without waiting for the
    // next artifact issuance, saves the new reference and raises the node generation.
    source.Revision = 3;
    source.Payload = Encoding.UTF8.GetBytes("{\"slice\":3}");
    var refresh = new NodeMapSliceRefreshService(
      service, db.Factory, NullLogger<NodeMapSliceRefreshService>.Instance, TimeSpan.FromSeconds(1));
    Assert.Equal(1, await refresh.RefreshOnceAsync(CancellationToken.None));
    var generation3 = await db.GenerationAsync(node);
    Assert.True(generation3 > generation2);
    Assert.Equal(3L, await db.MapReferenceRevisionAsync(node));

    var third = await service.PrepareAsync(node, CancellationToken.None);
    Assert.Equal((long)generation3, third.Generation);
    var json3 = await DecryptAndParseJsonAsync(service, third, privateKey);
    Assert.Equal(3UL, json3.GetProperty("map_slice").GetProperty("revision").GetUInt64());
  }

  [PostgresFact]
  public async Task Map_slice_enforces_free_staging_budget_and_one_megabyte_parts()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var node = "node-map-budget";
    var (publicKey, _) = NewRsaKey();
    await db.AddNodeAsync(node);
    await db.AddMembershipAsync(node, "membership-map-budget", publicKey);
    var camera = Guid.NewGuid().ToString();
    await db.AddCameraAsync(camera, node, "camera", "u", "p", null, null, null, null);

    var payload = new byte[1024];
    var source = new FakeMapSource { Revision = 1, Payload = payload };
    var tooSmall = new NodeConfigArtifactService(
      db.Factory, db.Source, NullLogger<NodeConfigArtifactService>.Instance, source,
      new MapSliceStagingBudget(payload.Length - 1));
    var budgetRefused = await Assert.ThrowsAsync<MapSliceStagingBudgetExceededException>(() =>
      tooSmall.PrepareAsync(node, CancellationToken.None));
    Assert.Contains(payload.Length.ToString(), budgetRefused.Message);
    Assert.Null(await db.MapReferenceRevisionAsync(node));

    source.OnFetch = (serverId, revision, ct) => OversizedPart(ct);
    var normalBudget = new NodeConfigArtifactService(
      db.Factory, db.Source, NullLogger<NodeConfigArtifactService>.Instance, source,
      new MapSliceStagingBudget());
    var oversized = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      normalBudget.PrepareAsync(node, CancellationToken.None));
    Assert.Contains("exceeds", oversized.Message);
    Assert.Null(await db.MapReferenceRevisionAsync(node));
  }

  [PostgresFact]
  public async Task Manual_override_revision_round_trips_against_a_fake_local_alarm_runtime()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var node = "node-override-roundtrip";
    var (publicKey, privateKey) = NewRsaKey();
    await db.AddNodeAsync(node);
    await db.AddMembershipAsync(node, "membership-override-roundtrip", publicKey);
    var camera = Guid.NewGuid().ToString();
    await db.AddCameraAsync(camera, node, "camera", "u", "p", null, null, null, null);
    // The baseline migration already seeds builtins; creating the camera stream against the
    // built-in off profile keeps recordable=true and leaves both overrides empty.
    await db.AddStreamAsync(camera, "main", "token", "rtsp://camera/main",
      recordingProfileId: "00000000-0000-0000-0000-000000000003",
      overrideProfileId: null, alarmUntil: null, declaredWidth: 1280, declaredHeight: 720);
    var manualProfile = Guid.NewGuid();
    await db.AddProfileAsync(manualProfile, "manual-override", "continuous");
    var storage = new CameraStorage(
      db.Source, db.Factory, null!, null!, NullLogger<CameraStorage>.Instance,
      DeploymentProfile.FromRole("site", null));
    var service = new NodeConfigArtifactService(
      db.Factory, db.Source, NullLogger<NodeConfigArtifactService>.Instance);

    // Fake local runtime: manual override revision + local alarm lease per stream. Only a newer
    // manual revision clears the alarm lease; an equal revision (repeat or unrelated edit) keeps it.
    var runtime = new Dictionary<string, (ulong Revision, string? Override, DateTime? AlarmUntil)>(
      StringComparer.Ordinal);
    async Task ApplyArtifactAsync()
    {
      var descriptor = await service.PrepareAsync(node, CancellationToken.None);
      var json = await DecryptAndParseJsonAsync(service, descriptor, privateKey);
      foreach (var cam in json.GetProperty("cameras").EnumerateArray())
      foreach (var stream in cam.GetProperty("streams").EnumerateArray())
      {
        var name = stream.GetProperty("stream_name").GetString()!;
        var revision = stream.GetProperty("override_revision").GetUInt64();
        var profile = stream.GetProperty("override_profile_id").ValueKind == JsonValueKind.Null
          ? null
          : stream.GetProperty("override_profile_id").GetString();
        runtime.TryGetValue(name, out var state);
        if (revision > state.Revision)
          state = (revision, profile, null);
        else if (state == default)
          state = (revision, profile, null);
        runtime[name] = state;
      }
    }

    await ApplyArtifactAsync();
    Assert.Equal((0UL, (string?)null, (DateTime?)null), runtime["main"]);
    runtime["main"] = (0, null, DateTime.UtcNow.AddMinutes(5));

    // Unrelated manual profile edits keep the override revision and the local alarm lease.
    await storage.SetStreamRecordingProfileAsync(
      camera, "main", "00000000-0000-0000-0000-000000000001", CancellationToken.None);
    await storage.SetCameraContinuousRecordingAsync(camera, true, CancellationToken.None);
    Assert.Equal(0L, await db.OverrideRevisionAsync(camera, "main"));
    await ApplyArtifactAsync();
    Assert.NotNull(runtime["main"].AlarmUntil);

    // A new manual Set advances the revision and clears the local alarm lease on apply.
    await storage.SetStreamOverrideAsync(
      camera, "main", manualProfile.ToString(), CancellationToken.None);
    Assert.Equal(1L, await db.OverrideRevisionAsync(camera, "main"));
    await ApplyArtifactAsync();
    Assert.Equal(1UL, runtime["main"].Revision);
    Assert.Equal(manualProfile.ToString(), runtime["main"].Override);
    Assert.Null(runtime["main"].AlarmUntil);

    runtime["main"] = runtime["main"] with { AlarmUntil = DateTime.UtcNow.AddMinutes(5) };
    await storage.SetStreamOverrideAsync(
      camera, "main", manualProfile.ToString(), CancellationToken.None);
    Assert.Equal(1L, await db.OverrideRevisionAsync(camera, "main"));
    await storage.SetStreamRecordingProfileAsync(
      camera, "main", "00000000-0000-0000-0000-000000000003", CancellationToken.None);
    Assert.Equal(1L, await db.OverrideRevisionAsync(camera, "main"));
    await ApplyArtifactAsync();
    Assert.NotNull(runtime["main"].AlarmUntil);

    // An explicit Clear is a new manual command: revision advances even with NULL override.
    await storage.ClearStreamOverrideAsync(camera, "main", CancellationToken.None);
    Assert.Equal(2L, await db.OverrideRevisionAsync(camera, "main"));
    await ApplyArtifactAsync();
    Assert.Equal(2UL, runtime["main"].Revision);
    Assert.Null(runtime["main"].Override);
    Assert.Null(runtime["main"].AlarmUntil);

    runtime["main"] = runtime["main"] with { AlarmUntil = DateTime.UtcNow.AddMinutes(5) };
    await storage.ClearStreamOverrideAsync(camera, "main", CancellationToken.None);
    Assert.Equal(2L, await db.OverrideRevisionAsync(camera, "main"));
    await ApplyArtifactAsync();
    Assert.NotNull(runtime["main"].AlarmUntil);

    // Built-in profiles and the stream's recordable flag survive the split; a Site alarm lease
    // does not overwrite the manual override field.
    await storage.ActivateAlarmOverrideAsync(
      camera, "main", DateTime.UtcNow.AddMinutes(5), CancellationToken.None);
    Assert.Null(await db.OverrideProfileIdAsync(camera, "main"));
    Assert.True(await db.StreamRecordableAsync(camera, "main"));
    Assert.Equal(3L, await db.BuiltinProfileCountAsync());

    // Site manual override and Site alarm deadline are independent too: a manual Set does not
    // wipe the alarm lease field, and alarm expiry clears only the deadline, not the manual choice.
    await storage.SetStreamOverrideAsync(
      camera, "main", manualProfile.ToString(), CancellationToken.None);
    Assert.Equal(3L, await db.OverrideRevisionAsync(camera, "main"));
    Assert.Equal(manualProfile.ToString(), await db.OverrideProfileIdAsync(camera, "main"));
    Assert.True(await db.AlarmOverrideUntilPresentAsync(camera, "main"));
    await db.ExecAsync("""
      UPDATE camera_stream SET alarm_override_until = now() - interval '1 minute'
      WHERE camera_id = $1::uuid AND stream_name = $2;
      """, camera, "main");
    Assert.True(await storage.ClearAlarmOverrideAsync(camera, "main", CancellationToken.None));
    Assert.Equal(manualProfile.ToString(), await db.OverrideProfileIdAsync(camera, "main"));
    Assert.False(await db.AlarmOverrideUntilPresentAsync(camera, "main"));
    Assert.Equal(3L, await db.OverrideRevisionAsync(camera, "main"));
  }

  private static MapExecutableSliceInfo Descriptor(
    string serverId, ulong revision, IReadOnlyList<MapInputVersion> inputs, byte[] payload) =>
    new(serverId, revision, inputs, payload.LongLength,
      Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant());

  private static async IAsyncEnumerable<MapExecutableSlicePart> Parts(
    byte[] payload,
    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
  {
    const int chunk = 1024 * 1024;
    for (long offset = 0; offset < payload.LongLength; offset += chunk)
    {
      ct.ThrowIfCancellationRequested();
      var count = (int)Math.Min(chunk, payload.LongLength - offset);
      yield return new MapExecutableSlicePart(
        offset, payload.LongLength, payload.AsSpan((int)offset, count).ToArray());
      await Task.Yield();
    }
  }

  private static async IAsyncEnumerable<MapExecutableSlicePart> MissingFetch(
    byte[] oldPayload, byte[] newPayload, ulong revision,
    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
  {
    if (revision == 5)
    {
      yield return new MapExecutableSlicePart(0, oldPayload.Length, oldPayload[..4]);
      throw new MapSliceVersionMissingException("revision 5 was pruned");
    }
    await foreach (var part in Parts(newPayload, ct))
      yield return part;
  }

  private static async IAsyncEnumerable<MapExecutableSlicePart> OversizedPart(
    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
  {
    await Task.Yield();
    yield return new MapExecutableSlicePart(0, 1024, new byte[1024 * 1024 + 1]);
  }

  private sealed class FakeMapSource : IMapExecutableSliceSource
  {
    public ulong Revision { get; set; } = 1;
    public byte[] Payload { get; set; } = Encoding.UTF8.GetBytes("{}");
    public Func<string, IReadOnlyList<MapInputVersion>, CancellationToken, Task<MapExecutableSliceInfo>>? OnGet { get; set; }
    public Func<string, ulong, CancellationToken, IAsyncEnumerable<MapExecutableSlicePart>>? OnFetch { get; set; }

    public Task<MapExecutableSliceInfo> GetSliceAsync(
      string serverId, IReadOnlyList<MapInputVersion> inputVersions, CancellationToken ct) =>
      OnGet is not null
        ? OnGet(serverId, inputVersions, ct)
        : Task.FromResult(Descriptor(serverId, Revision, inputVersions, Payload));

    public IAsyncEnumerable<MapExecutableSlicePart> FetchAsync(
      string serverId, ulong revision, CancellationToken ct) =>
      OnFetch is not null ? OnFetch(serverId, revision, ct) : Parts(Payload, ct);
  }

  private static (string PublicKey, string PrivateKey) NewRsaKey()
  {
    using var rsa = RSA.Create(2048);
    return (rsa.ExportSubjectPublicKeyInfoPem(), rsa.ExportPkcs8PrivateKeyPem());
  }

  private static async Task<byte[]> DecryptAsync(
    NodeConfigArtifactService service, NodeConfigArtifactInfo descriptor, string privateKey)
  {
    var download = await service.OpenDownloadAsync(
      descriptor.AuthorityId, descriptor.MembershipId, descriptor.ServerId,
      descriptor.Generation, CancellationToken.None);
    var aad = NodeConfigArtifactCipher.AssociatedData(
      descriptor.AuthorityId, descriptor.MembershipId, descriptor.ServerId,
      descriptor.Generation, descriptor.SchemaVersion, descriptor.Length, descriptor.Sha256);
    return NodeConfigArtifactCipher.Decrypt(
      descriptor.WrappedKey, descriptor.Nonce, download.Ciphertext, aad, privateKey);
  }

  private static async Task<(byte[] Plaintext, JsonDocument Document)> DecryptAndParseAsync(
    NodeConfigArtifactService service, NodeConfigArtifactInfo descriptor, string privateKey)
  {
    var plaintext = await DecryptAsync(service, descriptor, privateKey);
    return (plaintext, JsonDocument.Parse(plaintext));
  }

  private static async Task<JsonElement> DecryptAndParseJsonAsync(
    NodeConfigArtifactService service, NodeConfigArtifactInfo descriptor, string privateKey)
  {
    var plaintext = await DecryptAsync(service, descriptor, privateKey);
    using var doc = JsonDocument.Parse(plaintext);
    return doc.RootElement.Clone();
  }

  private static string plaintextText(byte[] plaintext) => Encoding.UTF8.GetString(plaintext);

  private static bool ContainsBytes(byte[] haystack, byte[] needle) =>
    haystack.AsSpan().IndexOf(needle) >= 0;

  private static bool HasProperty(JsonElement element, string name)
  {
    if (element.ValueKind == JsonValueKind.Object)
    {
      foreach (var property in element.EnumerateObject())
      {
        if (property.Name == name || HasProperty(property.Value, name))
          return true;
      }
    }
    else if (element.ValueKind == JsonValueKind.Array)
    {
      foreach (var item in element.EnumerateArray())
      {
        if (HasProperty(item, name))
          return true;
      }
    }
    return false;
  }

  private static CfgServiceImpl CfgForArtifacts(NodeConfigArtifactService artifacts) => new(
    null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
    null!, null!, null!, null!, NullLogger<CfgServiceImpl>.Instance, artifacts: artifacts);

  private sealed class CollectingStreamWriter<T> : IServerStreamWriter<T>
  {
    public List<T> Messages { get; } = [];
    public WriteOptions? WriteOptions { get; set; }
    public Task WriteAsync(T message)
    {
      Messages.Add(message);
      return Task.CompletedTask;
    }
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

    public NodeConfigArtifactService Artifacts() =>
      new(Factory, Source, NullLogger<NodeConfigArtifactService>.Instance);

    public static async Task<TempDatabase> CreateAsync()
    {
      var builder = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN")!);
      var name = "ta_artifact_test_" + Guid.NewGuid().ToString("N")[..12];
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
      await using var command = Source.CreateCommand(sql);
      foreach (var value in values)
        command.Parameters.AddWithValue(value);
      await command.ExecuteNonQueryAsync();
    }

    public Task ExecuteUpdateAsync(string sql, params object[] values) => ExecAsync(sql, values);

    public async Task<object?> ScalarAsync(string sql, params object[] values)
    {
      await using var command = Source.CreateCommand(sql);
      foreach (var value in values)
        command.Parameters.AddWithValue(value);
      return await command.ExecuteScalarAsync();
    }

    public async Task<Guid> AddSubscriptionAsync(
      string name, bool enabled, string eventName, string sourceFilter, string armedCondition,
      int cooldownMs, IReadOnlyList<(int Position, string Kind, string Params)> actions)
    {
      var id = Guid.NewGuid();
      await ExecAsync("""
        INSERT INTO event_subscriptions (id, name, enabled, event_name, source_filter, armed_condition, cooldown_ms)
        VALUES ($1::uuid, $2, $3, $4, $5::jsonb, $6, $7);
        """, id.ToString(), name, enabled, eventName, sourceFilter, armedCondition, cooldownMs);
      foreach (var action in actions)
      {
        await ExecAsync("""
          INSERT INTO subscription_actions (subscription_id, position, kind, params)
          VALUES ($1::uuid, $2, $3, $4::jsonb);
          """, id.ToString(), action.Position, action.Kind, action.Params);
      }
      return id;
    }

    public async Task AddNodeAsync(string serverId)
    {
      await ExecAsync("""
        INSERT INTO media_server_node (server_id, fs_id, onvif_id, logger_id, name)
        VALUES ($1, $1 || '-fs', $1 || '-onvif', $1 || '-logger', $1);
        """, serverId);
    }

    public Task AddMembershipAsync(string memberId, string membershipId, string recipientPublicKey) =>
      ExecAsync("""
        INSERT INTO link_membership (authority_id, member_id, membership_id, link_id, active, recipient_public_key)
        VALUES ($1, $2, $3, $5, true, $4);
        """, AuthorityId, memberId, membershipId, recipientPublicKey, "link-" + membershipId);

    public Task SetRecipientKeyAsync(string memberId, string publicKey) =>
      ExecAsync("UPDATE link_membership SET recipient_public_key = $2 WHERE member_id = $1;", memberId, publicKey);

    public Task SetMembershipActiveAsync(string memberId, bool active) =>
      ExecAsync("UPDATE link_membership SET active = $2 WHERE member_id = $1;", memberId, active);

    public Task AddMediaMtxAsync(string id, string name, string? nodeId, string publishUser,
      string publishPass, string readUser, string readPass) =>
      ExecAsync("""
        INSERT INTO media_mtx_server (id, name, host, server_id, publish_user, publish_pass, read_user, read_pass)
        VALUES ($1::uuid, $2, 'media.example', $3, $4, $5, $6, $7);
        """, id, name, (object?)nodeId ?? DBNull.Value, publishUser, publishPass, readUser, readPass);

    public Task SetNodeDefaultMediaMtxAsync(string nodeId, string? mediaMtxId) =>
      ExecAsync("UPDATE media_server_node SET media_mtx_server_id = $2::uuid WHERE server_id = $1;",
        nodeId, mediaMtxId);

    public Task AddProfileAsync(Guid id, string name, string mode) =>
      ExecAsync("""
        INSERT INTO recording_profile (id, name, mode, pre_record_seconds, post_record_seconds, segment_seconds)
        VALUES ($1::uuid, $2, $3, 2, 3, 60);
        """, id.ToString(), name, mode);

    public Task AddScheduleAsync(Guid id, string name, string timezone, int leadIn) =>
      ExecAsync("""
        INSERT INTO recording_schedule (id, name, timezone, lead_in_seconds)
        VALUES ($1::uuid, $2, $3, $4);
        """, id.ToString(), name, timezone, leadIn);

    public Task AddScheduleWindowAsync(Guid scheduleId, string kind, short? dayOfWeek,
      string? date, int start, int end) =>
      ExecAsync("""
        INSERT INTO recording_schedule_window (schedule_id, kind, day_of_week, date_value, start_second, end_second)
        VALUES ($1::uuid, $2, $3, $4::date, $5, $6);
        """, scheduleId.ToString(), kind, (object?)dayOfWeek ?? DBNull.Value,
        (object?)date ?? DBNull.Value, start, end);

    public async Task<string> AddStorageAsync(string owner, string root, long reservedBytes)
    {
      var id = Guid.NewGuid().ToString();
      await ExecAsync("""
        INSERT INTO storage (storage_id, root_path, reserved_bytes, disabled, owner_server_id, local_storage_id)
        VALUES ($1::uuid, $2, $3, false, $4, $1::uuid);
        """, id, root, reservedBytes, owner);
      return id;
    }

    public async Task AddCameraAsync(string cameraId, string serverId, string name,
      string user, string pass, string? mediaMtxServerId, string? onvifIp, int? onvifPort, string? onvifXaddr)
    {
      await ExecAsync("""
        INSERT INTO device (id, kind, integration, name, enabled, generation)
        VALUES ($1::uuid, 'camera', 'onvif', $2, true, gen_random_uuid());
        """, cameraId, name);
      await ExecAsync("""
        INSERT INTO camera_setup (camera_id, server_id, name, cred_user, cred_pass, media_mtx_server_id,
          onvif_ip, onvif_port, onvif_xaddr)
        VALUES ($1::uuid, $2, $3, $4, $5, $6::uuid, $7, $8, $9);
        """, cameraId, serverId, name, user, pass,
        (object?)mediaMtxServerId ?? DBNull.Value,
        (object?)onvifIp ?? DBNull.Value,
        (object?)onvifPort ?? DBNull.Value,
        (object?)onvifXaddr ?? DBNull.Value);
    }

    public Task AddStreamAsync(string cameraId, string streamName, string token, string path,
      string recordingProfileId, Guid? overrideProfileId, DateTime? alarmUntil,
      int declaredWidth = 0, int declaredHeight = 0) =>
      ExecAsync("""
        INSERT INTO camera_stream (camera_id, stream_name, profile_token, path, web_rtc,
          recording_profile_id, override_profile_id, alarm_override_until, recordable, declared_width, declared_height)
        VALUES ($1::uuid, $2, $3, $4, true, $5::uuid, $6::uuid, $7, true, $8, $9);
        """, cameraId, streamName, token, path, recordingProfileId,
        (object?)overrideProfileId?.ToString() ?? DBNull.Value,
        (object?)alarmUntil ?? DBNull.Value, declaredWidth, declaredHeight);

    public Task AddCameraStorageAsync(string cameraId, string storageId, int priority) =>
      ExecAsync("INSERT INTO camera_storage (camera_id, storage_id, priority) VALUES ($1::uuid, $2::uuid, $3);",
        cameraId, storageId, priority);

    public Task AssignScheduleAsync(string cameraId, Guid scheduleId) =>
      ExecAsync("INSERT INTO camera_schedule (camera_id, schedule_id) VALUES ($1::uuid, $2::uuid);",
        cameraId, scheduleId.ToString());

    public Task AddCameraStatesAsync(string cameraId, bool armed) =>
      ExecAsync("INSERT INTO camera_states (camera_id, armed) VALUES ($1::uuid, $2);", cameraId, armed);

    public Task AddOnvifFilterAsync(string cameraId, string filter, int timeout, string textFilter) =>
      ExecAsync("""
        INSERT INTO onvif_alarm_filter (camera_id, filter_text, timeout_seconds, text_filter)
        VALUES ($1::uuid, $2, $3, $4);
        """, cameraId, filter, timeout, textFilter);

    public Task AddOnvifSubscriptionAsync(string cameraId, bool subscribed, int pollTimeout, int limit) =>
      ExecAsync("""
        INSERT INTO onvif_event_subscription (camera_id, subscribed, poll_timeout_seconds, message_limit)
        VALUES ($1::uuid, $2, $3, $4);
        """, cameraId, subscribed, pollTimeout, limit);

    public Task AddDeviceSettingAsync(string cameraId, string kind, string token, string name) =>
      ExecAsync("INSERT INTO device_settings (camera_id, kind, token, name) VALUES ($1::uuid, $2, $3, $4);",
        cameraId, kind, token, name);

    public Task AddWatchAsync(string cameraId, string streamName, bool enabled, string classes,
      float confidence, int fps, bool debugCrops, int timeout, bool embeddings) =>
      ExecAsync("""
        INSERT INTO analytics_watch (camera_id, stream_name, enabled, classes, min_confidence,
          sample_fps, attach_debug_crops, timeout_seconds, store_embeddings)
        VALUES ($1::uuid, $2, $3, $4, $5, $6, $7, $8, $9);
        """, cameraId, streamName, enabled, classes, confidence, fps, debugCrops, timeout, embeddings);

    public Task AddPtzCalibrationAsync(string cameraId, float panDx, float panDy, float tiltDx, float tiltDy,
      float confidence, string method) =>
      ExecAsync("""
        INSERT INTO ptz_calibration (camera_id, pan_dx, pan_dy, tilt_dx, tilt_dy, confidence, method)
        VALUES ($1::uuid, $2, $3, $4, $5, $6, $7);
        """, cameraId, panDx, panDy, tiltDx, tiltDy, confidence, method);

    public async Task AddAdapterStackAsync(string integrationId, string nodeId, string configJson,
      string appId, string displayName)
    {
      await ExecAsync("""
        INSERT INTO integration_manifest (integration_id, api_version, manifest)
        VALUES ($1, 1, '{"api_version":1,"kinds":[]}'::jsonb);
        """, integrationId);
      await ExecAsync("""
        INSERT INTO integration_instance (integration_id, app_id, display_name, config,
          desired_state, managed_by, version, last_seen_at)
        VALUES ($1, $2, $3, $4::jsonb, 'running', 'defined', '9.9.9', now());
        """, integrationId, appId, displayName, configJson);
      await ExecAsync("INSERT INTO integration_instance_placement (app_id, deployment_node) VALUES ($1, $2);",
        appId, nodeId);
      var deviceId = Guid.NewGuid().ToString();
      await ExecAsync("""
        INSERT INTO device (id, kind, integration, name, enabled, generation, instance_app_id)
        VALUES ($1::uuid, 'sensor', $2, $3, true, gen_random_uuid(), $4);
        """, deviceId, integrationId, displayName + " device", appId);
      await ExecAsync("""
        INSERT INTO device_config (device_id, schema_version, config)
        VALUES ($1::uuid, 1, '{"zone":"north"}'::jsonb);
        """, deviceId);
      return;
    }

    public async Task<ulong> GenerationAsync(string serverId)
    {
      var value = await ScalarAsync(
        "SELECT count(*) FROM node_config_generation WHERE server_id = $1;", serverId);
      return value is long count && count > 0 ? (ulong)count : 0UL;
    }

    public async Task<string> MembershipIdAsync(string memberId) =>
      (await ScalarAsync(
        "SELECT membership_id FROM link_membership WHERE member_id = $1 AND active ORDER BY membership_id LIMIT 1;",
        memberId)) as string ?? string.Empty;

    public async Task<bool> AlarmOverrideUntilPresentAsync(string cameraId, string streamName) =>
      await ScalarAsync(
        "SELECT alarm_override_until IS NOT NULL FROM camera_stream WHERE camera_id = $1::uuid AND stream_name = $2;",
        cameraId, streamName) is true;

    public async Task<long> OverrideRevisionAsync(string cameraId, string streamName) =>
      Convert.ToInt64(await ScalarAsync(
        "SELECT override_revision FROM camera_stream WHERE camera_id = $1::uuid AND stream_name = $2;",
        cameraId, streamName));

    public async Task<string?> OverrideProfileIdAsync(string cameraId, string streamName) =>
      await ScalarAsync(
        "SELECT override_profile_id::text FROM camera_stream WHERE camera_id = $1::uuid AND stream_name = $2;",
        cameraId, streamName) as string;

    public async Task<bool> StreamRecordableAsync(string cameraId, string streamName) =>
      (bool)(await ScalarAsync(
        "SELECT recordable FROM camera_stream WHERE camera_id = $1::uuid AND stream_name = $2;",
        cameraId, streamName))!;

    public async Task<long> BuiltinProfileCountAsync() =>
      Convert.ToInt64(await ScalarAsync(
        "SELECT count(*) FROM recording_profile WHERE is_builtin = true;"));

    public async Task<long?> MapReferenceRevisionAsync(string serverId)
    {
      var value = await ScalarAsync(
        "SELECT revision FROM node_map_slice_reference WHERE server_id = $1;", serverId);
      return value is null or DBNull ? null : Convert.ToInt64(value);
    }

    public async Task<long> ArtifactCountAsync(string serverId, long generation)
    {
      var value = await ScalarAsync(
        "SELECT count(*) FROM node_config_artifact WHERE server_id = $1 AND generation = $2;",
        serverId, generation);
      return (long)value!;
    }

    public async Task<byte[]> ReadArtifactBytesAsync(NodeConfigArtifactInfo descriptor)
    {
      await using var command = Source.CreateCommand(
        "SELECT ciphertext FROM node_config_artifact WHERE authority_id = $1 AND membership_id = $2 AND server_id = $3 AND generation = $4;");
      command.Parameters.AddWithValue(descriptor.AuthorityId);
      command.Parameters.AddWithValue(descriptor.MembershipId);
      command.Parameters.AddWithValue(descriptor.ServerId);
      command.Parameters.AddWithValue(descriptor.Generation);
      return (byte[])(await command.ExecuteScalarAsync())!;
    }

    public Task InsertConflictingArtifactAsync(string serverId, string membershipId, ulong generation) =>
      ExecAsync("""
        INSERT INTO node_config_artifact (authority_id, membership_id, server_id, generation,
          schema_version, length, sha256, wrapped_key, nonce, ciphertext)
        VALUES ($1, $2, $3, $4, 1, 1, repeat('0', 64), '\x01'::bytea, '\x000000000000000000000000'::bytea, '\x01'::bytea);
        """, AuthorityId, membershipId, serverId, (long)generation);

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
