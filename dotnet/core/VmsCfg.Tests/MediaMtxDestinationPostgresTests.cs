using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsCfg.Tests;

/// <summary>
/// Plan 47d §1 MediaMTX destination model: the catalog server_id is only the allowed-node
/// restriction, a camera override and a node default must be allowed for their node, the effective
/// destination is explicit camera -> node default -> none, and narrowing a server's scope while
/// references remain is refused. Needs PostgreSQL; runs when VMS_CFG_TEST_DSN is set.
/// </summary>
[Collection("VmsCfgPostgres")]
public sealed class MediaMtxDestinationPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");

  [Fact]
  public async Task Camera_override_must_be_allowed_for_its_node_and_is_rechecked_on_move()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.OpenAsync();
    var nodeA = Unique("node-a");
    var nodeB = Unique("node-b");
    await fixture.AddNodeAsync(nodeA);
    await fixture.AddNodeAsync(nodeB);
    var shared = await fixture.AddServerAsync(null);
    var ownA = await fixture.AddServerAsync(nodeA);
    var ownB = await fixture.AddServerAsync(nodeB);
    var camera = Guid.NewGuid().ToString();

    await fixture.Camera.SetupCameraAsync(new CameraSetup
    {
      CameraId = camera, ServerId = nodeA, MediaMtxServerId = shared, Name = "camera-1",
    }, CancellationToken.None);
    Assert.Equal(shared, await fixture.ExplicitMediaMtxAsync(camera));

    var wrongNode = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      fixture.Camera.SetupCameraAsync(new CameraSetup
      {
        CameraId = camera, ServerId = nodeA, MediaMtxServerId = ownB, Name = "camera-1",
      }, CancellationToken.None));
    Assert.Contains(ownB, wrongNode.Message);
    Assert.Contains(nodeA, wrongNode.Message);
    Assert.Contains(nodeB, wrongNode.Message);

    var missing = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      fixture.Camera.SetupCameraAsync(new CameraSetup
      {
        CameraId = camera, ServerId = nodeA, MediaMtxServerId = Guid.NewGuid().ToString(), Name = "camera-1",
      }, CancellationToken.None));
    Assert.Contains("does not exist", missing.Message);

    var malformed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      fixture.Camera.SetupCameraAsync(new CameraSetup
      {
        CameraId = camera, ServerId = nodeA, MediaMtxServerId = "not-a-uuid", Name = "camera-1",
      }, CancellationToken.None));
    Assert.Contains("UUID", malformed.Message);

    await fixture.Camera.SetupCameraAsync(new CameraSetup
    {
      CameraId = camera, ServerId = nodeA, MediaMtxServerId = ownA, Name = "camera-1",
    }, CancellationToken.None);
    Assert.Equal(ownA, await fixture.ExplicitMediaMtxAsync(camera));

    var moveRefused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      fixture.Camera.SetupCameraAsync(new CameraSetup
      {
        CameraId = camera, ServerId = nodeB, MediaMtxServerId = ownA, Name = "camera-1",
      }, CancellationToken.None));
    Assert.Contains(ownA, moveRefused.Message);
    Assert.Contains(nodeB, moveRefused.Message);

    // Clearing the explicit override lets the camera inherit its new node's default.
    await fixture.Camera.SetupCameraAsync(new CameraSetup
    {
      CameraId = camera, ServerId = nodeB, MediaMtxServerId = string.Empty, Name = "camera-1",
    }, CancellationToken.None);
    Assert.Null(await fixture.ExplicitMediaMtxAsync(camera));
    Assert.Equal(nodeB, await fixture.CameraServerAsync(camera));

    await fixture.Camera.SetupCameraAsync(new CameraSetup
    {
      CameraId = camera, ServerId = nodeB, MediaMtxServerId = ownB, Name = "camera-1",
    }, CancellationToken.None);
    Assert.Equal(ownB, await fixture.ExplicitMediaMtxAsync(camera));
  }

  [Fact]
  public async Task Node_default_is_explicit_and_resolution_is_explicit_then_node_then_none()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.OpenAsync();
    var nodeA = Unique("node-a");
    var nodeB = Unique("node-b");
    await fixture.AddNodeAsync(nodeA);
    await fixture.AddNodeAsync(nodeB);
    var ownA = await fixture.AddServerAsync(nodeA);
    var ownB = await fixture.AddServerAsync(nodeB);
    var shared = await fixture.AddServerAsync(null);

    // A catalog server restricted to this node is not a default selector by itself.
    Assert.Null(await fixture.NodeDefaultAsync(nodeA));
    Assert.Null(MediaMtxDestination.ResolveEffectiveServerId(null, await fixture.NodeDefaultAsync(nodeA)));

    await fixture.Nodes.SetMediaMtxServerAsync(nodeA, ownA, CancellationToken.None);
    Assert.Equal(ownA, await fixture.NodeDefaultAsync(nodeA));

    var foreign = await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Nodes.SetMediaMtxServerAsync(nodeA, ownB, CancellationToken.None));
    Assert.Equal(StatusCode.FailedPrecondition, foreign.StatusCode);

    var unknown = await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Nodes.SetMediaMtxServerAsync(nodeA, Guid.NewGuid().ToString(), CancellationToken.None));
    Assert.Equal(StatusCode.FailedPrecondition, unknown.StatusCode);

    await fixture.Nodes.SetMediaMtxServerAsync(nodeA, shared, CancellationToken.None);
    Assert.Equal(shared, await fixture.NodeDefaultAsync(nodeA));

    Assert.Equal(ownA, MediaMtxDestination.ResolveEffectiveServerId(ownA, await fixture.NodeDefaultAsync(nodeA)));
    Assert.Equal(shared, MediaMtxDestination.ResolveEffectiveServerId(null, await fixture.NodeDefaultAsync(nodeA)));
    Assert.Equal(shared, MediaMtxDestination.ResolveEffectiveServerId("", await fixture.NodeDefaultAsync(nodeA)));
    // A disallowed explicit choice resolves to no live destination, never to another server.
    Assert.Null(MediaMtxDestination.ResolveEffectiveServerId(ownB, shared, id => id != ownB));

    await fixture.Nodes.SetMediaMtxServerAsync(nodeA, string.Empty, CancellationToken.None);
    Assert.Null(await fixture.NodeDefaultAsync(nodeA));
    Assert.Null(MediaMtxDestination.ResolveEffectiveServerId(null, await fixture.NodeDefaultAsync(nodeA)));

    var missingNode = await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Nodes.SetMediaMtxServerAsync(Unique("missing-node"), ownA, CancellationToken.None));
    Assert.Equal(StatusCode.NotFound, missingNode.StatusCode);
  }

  [Fact]
  public async Task Server_scope_narrowing_is_refused_until_camera_and_node_references_are_replaced()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.OpenAsync();
    var nodeA = Unique("node-a");
    var nodeB = Unique("node-b");
    await fixture.AddNodeAsync(nodeA);
    await fixture.AddNodeAsync(nodeB);
    var shared = await fixture.AddServerAsync(null);
    var camera = Guid.NewGuid().ToString();
    await fixture.Camera.SetupCameraAsync(new CameraSetup
    {
      CameraId = camera, ServerId = nodeA, MediaMtxServerId = shared, Name = "camera-1",
    }, CancellationToken.None);
    await fixture.Nodes.SetMediaMtxServerAsync(nodeA, shared, CancellationToken.None);

    var unknownNode = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      fixture.Camera.UpsertMediaMtxServerAsync(Server(shared, "scope-server", "media.example", Unique("missing-node")), CancellationToken.None));
    Assert.Contains("unknown node", unknownNode.Message);

    var cameraRef = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      fixture.Camera.UpsertMediaMtxServerAsync(Server(shared, "scope-server", "media.example", nodeB), CancellationToken.None));
    Assert.Contains(camera, cameraRef.Message);
    Assert.Contains(nodeB, cameraRef.Message);

    await fixture.Camera.SetupCameraAsync(new CameraSetup
    {
      CameraId = camera, ServerId = nodeA, MediaMtxServerId = string.Empty, Name = "camera-1",
    }, CancellationToken.None);
    var nodeRef = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      fixture.Camera.UpsertMediaMtxServerAsync(Server(shared, "scope-server", "media.example", nodeB), CancellationToken.None));
    Assert.Contains(nodeA, nodeRef.Message);
    Assert.Contains(nodeB, nodeRef.Message);

    await fixture.Nodes.SetMediaMtxServerAsync(nodeA, string.Empty, CancellationToken.None);
    await fixture.Camera.UpsertMediaMtxServerAsync(
      Server(shared, "scope-server", "media.example", nodeB), CancellationToken.None);
    Assert.Equal(nodeB, await fixture.ServerNodeAsync(shared));

    // Broadening back to shared is accepted; existing references remain allowed.
    await fixture.Camera.UpsertMediaMtxServerAsync(
      Server(shared, "scope-server", "media.example", string.Empty), CancellationToken.None);
    Assert.Null(await fixture.ServerNodeAsync(shared));
  }

  [Fact]
  public async Task Camera_read_and_resolution_expose_explicit_and_effective_without_inference()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.OpenAsync();
    var nodeA = Unique("node-a");
    await fixture.AddNodeAsync(nodeA);
    var ownA = await fixture.AddServerAsync(nodeA, "stun:own-a:3478");
    var shared = await fixture.AddServerAsync(null, "stun:shared:3478");
    var camera = Guid.NewGuid().ToString();

    await fixture.Camera.SetupCameraAsync(new CameraSetup
    {
      CameraId = camera, ServerId = nodeA, Name = "camera-1",
    }, CancellationToken.None);
    var (_, initial) = await fixture.Camera.GetCameraConfigAsync(camera, CancellationToken.None);
    Assert.NotNull(initial);
    Assert.False(initial!.HasMediaMtxServerId);
    Assert.False(initial.HasEffectiveMediaMtxServerId);
    Assert.Null(await fixture.Camera.ResolveMediaMtxServerAsync(camera, CancellationToken.None));

    // The node default is an explicit node choice; a catalog server restricted to the node is not
    // inferred as one, and resolution never writes over the camera's NULL override.
    await fixture.Nodes.SetMediaMtxServerAsync(nodeA, ownA, CancellationToken.None);
    var (_, inherited) = await fixture.Camera.GetCameraConfigAsync(camera, CancellationToken.None);
    Assert.False(inherited!.HasMediaMtxServerId);
    Assert.True(inherited.HasEffectiveMediaMtxServerId);
    Assert.Equal(ownA, inherited.EffectiveMediaMtxServerId);
    Assert.Equal("stun:own-a:3478", inherited.EffectiveWebrtcStunUrl);
    var resolved = await fixture.Camera.ResolveMediaMtxServerAsync(camera, CancellationToken.None);
    Assert.Equal(ownA, resolved?.Id);
    Assert.Null(await fixture.ExplicitMediaMtxAsync(camera));

    await fixture.Camera.SetupCameraAsync(new CameraSetup
    {
      CameraId = camera, ServerId = nodeA, MediaMtxServerId = shared, Name = "camera-1",
    }, CancellationToken.None);
    var (_, overridden) = await fixture.Camera.GetCameraConfigAsync(camera, CancellationToken.None);
    Assert.True(overridden!.HasMediaMtxServerId);
    Assert.Equal(shared, overridden.MediaMtxServerId);
    Assert.Equal(shared, overridden.EffectiveMediaMtxServerId);
    Assert.Equal("stun:shared:3478", overridden.EffectiveWebrtcStunUrl);
    Assert.Equal(shared, (await fixture.Camera.ResolveMediaMtxServerAsync(camera, CancellationToken.None))?.Id);

    await fixture.Camera.SetupCameraAsync(new CameraSetup
    {
      CameraId = camera, ServerId = nodeA, MediaMtxServerId = string.Empty, Name = "camera-1",
    }, CancellationToken.None);
    var (_, returned) = await fixture.Camera.GetCameraConfigAsync(camera, CancellationToken.None);
    Assert.False(returned!.HasMediaMtxServerId);
    Assert.Equal(ownA, returned.EffectiveMediaMtxServerId);
    Assert.Equal(ownA, (await fixture.Camera.ResolveMediaMtxServerAsync(camera, CancellationToken.None))?.Id);

    await fixture.Nodes.SetMediaMtxServerAsync(nodeA, string.Empty, CancellationToken.None);
    var (_, none) = await fixture.Camera.GetCameraConfigAsync(camera, CancellationToken.None);
    Assert.False(none!.HasEffectiveMediaMtxServerId);
    Assert.Null(await fixture.Camera.ResolveMediaMtxServerAsync(camera, CancellationToken.None));
  }

  [Fact]
  public async Task Removing_a_referenced_mediatx_is_refused_and_the_database_fk_is_restrict()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.OpenAsync();
    var node = Unique("node-remove");
    await fixture.AddNodeAsync(node);
    var server = await fixture.AddServerAsync(null);
    var camera = Guid.NewGuid().ToString();
    await fixture.Camera.SetupCameraAsync(new CameraSetup
    {
      CameraId = camera, ServerId = node, MediaMtxServerId = server, Name = "camera-1",
    }, CancellationToken.None);
    await fixture.Nodes.SetMediaMtxServerAsync(node, server, CancellationToken.None);

    var cameraRef = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      fixture.Camera.RemoveMediaMtxServerAsync(server, CancellationToken.None));
    Assert.Contains(camera, cameraRef.Message);
    Assert.Equal(server, await fixture.ExplicitMediaMtxAsync(camera));

    await fixture.Camera.SetupCameraAsync(new CameraSetup
    {
      CameraId = camera, ServerId = node, MediaMtxServerId = string.Empty, Name = "camera-1",
    }, CancellationToken.None);
    var nodeRef = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      fixture.Camera.RemoveMediaMtxServerAsync(server, CancellationToken.None));
    Assert.Contains(node, nodeRef.Message);

    // The database foreign key is RESTRICT too: an implicit ON DELETE SET NULL can never clear a
    // remaining reference.
    await using (var direct = fixture.Source.CreateCommand(
      "DELETE FROM media_mtx_server WHERE id = $1::uuid;"))
    {
      direct.Parameters.AddWithValue(server);
      var fk = await Assert.ThrowsAsync<PostgresException>(() => direct.ExecuteNonQueryAsync());
      Assert.Equal(PostgresErrorCodes.RestrictViolation, fk.SqlState);
    }

    await fixture.Nodes.SetMediaMtxServerAsync(node, string.Empty, CancellationToken.None);
    Assert.True(await fixture.Camera.RemoveMediaMtxServerAsync(server, CancellationToken.None));
  }

  [Fact]
  public async Task Shared_mediatx_is_external_has_own_credentials_and_gets_the_site_prefix()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.OpenAsync();
    var node = Unique("node-shared");
    await fixture.AddNodeAsync(node);
    var siteId = (string)(await fixture.SourceCommandScalarAsync(
      "SELECT site_id::text FROM deployment WHERE id = 1;"))!;

    var dedicatedId = Guid.NewGuid().ToString();
    var dedicated = Server(dedicatedId, "dedicated", "media.example", node);
    await fixture.Camera.UpsertMediaMtxServerAsync(dedicated, CancellationToken.None);
    var listedDedicated = (await fixture.Camera.ListMediaMtxServersAsync(CancellationToken.None))
      .Single(s => s.Id == dedicatedId);
    Assert.False(listedDedicated.External);
    Assert.False(listedDedicated.SharedAcrossSites);
    Assert.Equal(string.Empty, listedDedicated.SitePrefix);

    var sharedId = Guid.NewGuid().ToString();
    var shared = Server(sharedId, "shared", "shared.example", string.Empty);
    shared.SharedAcrossSites = true;
    var notExternal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      fixture.Camera.UpsertMediaMtxServerAsync(shared, CancellationToken.None));
    Assert.Contains("external", notExternal.Message);

    shared.External = true;
    var noCredentials = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      fixture.Camera.UpsertMediaMtxServerAsync(shared, CancellationToken.None));
    Assert.Contains("credentials", noCredentials.Message);

    shared.PublishUser = "publish-site-a";
    shared.PublishPass = "publish-pass-a";
    shared.ReadUser = "read-site-a";
    shared.ReadPass = "read-pass-a";
    await fixture.Camera.UpsertMediaMtxServerAsync(shared, CancellationToken.None);
    var listedShared = (await fixture.Camera.ListMediaMtxServersAsync(CancellationToken.None))
      .Single(s => s.Id == sharedId);
    Assert.True(listedShared.External);
    Assert.True(listedShared.SharedAcrossSites);
    Assert.Equal(siteId, listedShared.SitePrefix);
    Assert.Equal("publish-site-a", listedShared.PublishUser);
    Assert.Equal("read-site-a", listedShared.ReadUser);

    var camera = Guid.NewGuid().ToString();
    await fixture.Camera.SetupCameraAsync(new CameraSetup
    {
      CameraId = camera, ServerId = node, MediaMtxServerId = sharedId, Name = "camera-1",
    }, CancellationToken.None);
    var resolved = await fixture.Camera.ResolveMediaMtxServerAsync(camera, CancellationToken.None);
    Assert.Equal(siteId, resolved?.SitePrefix);
    Assert.Equal(
      $"{siteId}/{camera}/main",
      VmsLog.MediaMtxPaths.PhysicalPath(resolved?.SitePrefix, camera, "main"));

    // Returning to a dedicated row clears the prefix instead of leaving the shared one behind.
    await fixture.Camera.UpsertMediaMtxServerAsync(shared, CancellationToken.None);
    await fixture.Camera.SetupCameraAsync(new CameraSetup
    {
      CameraId = camera, ServerId = node, MediaMtxServerId = dedicatedId, Name = "camera-1",
    }, CancellationToken.None);
    var dedicatedResolved = await fixture.Camera.ResolveMediaMtxServerAsync(camera, CancellationToken.None);
    Assert.Equal(string.Empty, dedicatedResolved?.SitePrefix);
    Assert.Equal($"{camera}/main",
      VmsLog.MediaMtxPaths.PhysicalPath(dedicatedResolved?.SitePrefix, camera, "main"));
  }

  private static MediaMtxServer Server(string id, string name, string host, string serverId) => new()
  {
    Id = id, Name = name, Host = host, RtspPort = 8554, WebrtcPort = 8889, ApiPort = 9997,
    ServerId = serverId,
  };

  private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

  private sealed class Fixture : IAsyncDisposable
  {
    private readonly NpgsqlDataSource _source;

    private Fixture(NpgsqlDataSource source, IDbContextFactory<VmsCfgDbContext> factory)
    {
      _source = source;
      Factory = factory;
      Camera = new CameraStorage(source, factory, null!, null!, NullLogger<CameraStorage>.Instance, DeploymentProfile.FromRole("site", null));
      Nodes = new NodeRegistry(factory, Camera, NullLogger<NodeRegistry>.Instance);
    }

    public IDbContextFactory<VmsCfgDbContext> Factory { get; }
    public NpgsqlDataSource Source => _source;
    public CameraStorage Camera { get; }
    public NodeRegistry Nodes { get; }

    public static async Task<Fixture> OpenAsync()
    {
      await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn!).Build())
      {
        await new VmsDbMigrator(
          migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
          "hashtext('ta_vms_schema_migrations')").MigrateAsync();
      }
      var source = new NpgsqlDataSourceBuilder(Dsn!).Build();
      var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
      return new Fixture(source, new PooledDbContextFactory<VmsCfgDbContext>(options));
    }

    public async Task AddNodeAsync(string serverId)
    {
      await using var command = _source.CreateCommand("""
        INSERT INTO media_server_node (server_id, fs_id, onvif_id, logger_id, name)
        VALUES ($1, $1 || '-fs', $1 || '-onvif', $1 || '-logger', $1);
        """);
      command.Parameters.AddWithValue(serverId);
      await command.ExecuteNonQueryAsync();
    }

    public async Task<string> AddServerAsync(string? serverNodeId, string stunUrl = "")
    {
      var id = Guid.NewGuid().ToString();
      await using var command = _source.CreateCommand("""
        INSERT INTO media_mtx_server (id, name, host, stun_url, server_id)
        VALUES ($1::uuid, $2, 'media.example', $4, $3);
        """);
      command.Parameters.AddWithValue(id);
      command.Parameters.AddWithValue("mtx-" + id[..8]);
      command.Parameters.AddWithValue((object?)serverNodeId ?? DBNull.Value);
      command.Parameters.AddWithValue(stunUrl);
      await command.ExecuteNonQueryAsync();
      return id;
    }

    public async Task<object?> SourceCommandScalarAsync(string sql)
    {
      await using var command = _source.CreateCommand(sql);
      return await command.ExecuteScalarAsync();
    }

    public async Task<string?> ExplicitMediaMtxAsync(string cameraId)
    {
      await using var command = _source.CreateCommand(
        "SELECT media_mtx_server_id::text FROM camera_setup WHERE camera_id = $1::uuid;");
      command.Parameters.AddWithValue(cameraId);
      return await command.ExecuteScalarAsync() as string;
    }

    public async Task<string?> CameraServerAsync(string cameraId)
    {
      await using var command = _source.CreateCommand(
        "SELECT server_id FROM camera_setup WHERE camera_id = $1::uuid;");
      command.Parameters.AddWithValue(cameraId);
      return await command.ExecuteScalarAsync() as string;
    }

    public async Task<string?> NodeDefaultAsync(string serverId)
    {
      await using var command = _source.CreateCommand(
        "SELECT media_mtx_server_id::text FROM media_server_node WHERE server_id = $1;");
      command.Parameters.AddWithValue(serverId);
      return await command.ExecuteScalarAsync() as string;
    }

    public async Task<string?> ServerNodeAsync(string id)
    {
      await using var command = _source.CreateCommand(
        "SELECT server_id FROM media_mtx_server WHERE id = $1::uuid;");
      command.Parameters.AddWithValue(id);
      return await command.ExecuteScalarAsync() as string;
    }

    public async ValueTask DisposeAsync() => await _source.DisposeAsync();
  }
}
