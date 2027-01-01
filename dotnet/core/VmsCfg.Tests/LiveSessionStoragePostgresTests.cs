using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsCfg.Tests;

/// <summary>
/// Plan 47g §4 owner-side live session leases: pending is written before MediaMTX is touched,
/// completion requires a verified Location inside the assigned path, renewal refuses a changed
/// assignment, and close records both confirmed and unconfirmed outcomes. Needs PostgreSQL.
/// </summary>
public sealed class LiveSessionStoragePostgresTests
{
  private const string NodeId = "vms-live";
  private const string StreamName = "main";
  private const string PublishUser = "publish-site-a";
  private const string ReadUser = "read-site-a";

  private sealed class ManualTime : TimeProvider
  {
    public DateTimeOffset Now { get; set; } = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
  }

  private sealed class Fixture : IAsyncDisposable
  {
    private Fixture(Db db, string siteId, string serverId, Guid cameraId, ManualTime time)
    {
      Db = db;
      SiteId = siteId;
      ServerId = serverId;
      CameraId = cameraId;
      Time = time;
      Storage = new LiveSessionStorage(db.Factory, time);
    }

    public Db Db { get; }
    public string SiteId { get; }
    public string ServerId { get; }
    public Guid CameraId { get; }
    public ManualTime Time { get; }
    public LiveSessionStorage Storage { get; }

    public static async Task<Fixture> OpenAsync()
    {
      var db = await Db.CreateAsync();
      var siteId = (string)(await db.ScalarAsync("SELECT site_id::text FROM deployment WHERE id = 1;"))!;
      await db.AddNodeAsync(NodeId);
      var serverId = Guid.NewGuid().ToString();
      await db.ExecAsync("""
        INSERT INTO media_mtx_server (
          id, name, host, webrtc_port, server_id, publish_user, publish_pass, read_user, read_pass,
          external, shared_across_sites, site_prefix)
        VALUES ($1::uuid, 'shared-media', 'media.example', 8889, NULL, $2, 'publish-pass',
          $3, 'read-pass', true, true, $4);
        """, serverId, PublishUser, ReadUser, siteId);
      await db.ExecAsync(
        "UPDATE media_server_node SET media_mtx_server_id = $1::uuid WHERE server_id = $2;",
        serverId, NodeId);
      var cameraId = Guid.NewGuid();
      await db.ExecAsync("""
        INSERT INTO device (id, kind, integration, name, enabled, generation)
        VALUES ($1::uuid, 'camera', 'onvif', 'camera-1', true, gen_random_uuid());
        """, cameraId);
      await db.ExecAsync("""
        INSERT INTO camera_setup (camera_id, server_id, name, assignment_revision)
        VALUES ($1::uuid, $2, 'camera-1', 2);
        """, cameraId, NodeId);
      await db.ExecAsync("""
        INSERT INTO camera_stream (camera_id, stream_name, profile_token, path, web_rtc)
        VALUES ($1::uuid, $3, 'profile-1', 'rtsp://10.0.0.10/main', true);
        """, cameraId, NodeId, StreamName);
      await db.ExecAsync("""
        INSERT INTO camera_stream (camera_id, stream_name, profile_token, path, web_rtc, disabled)
        VALUES ($1::uuid, 'disabled', 'profile-2', 'rtsp://10.0.0.10/sub', true, true);
        """, cameraId, NodeId);
      await db.ExecAsync("""
        INSERT INTO camera_stream (camera_id, stream_name, profile_token, path, web_rtc)
        VALUES ($1::uuid, 'no-webrtc', 'profile-3', 'rtsp://10.0.0.10/sub', false);
        """, cameraId, NodeId);
      return new Fixture(db, siteId, serverId, cameraId, new ManualTime());
    }

    public BeginLiveSessionRequest BeginRequest(
      string sessionId = "session-0001", ulong revision = 2, string? expectedMtx = null,
      string stream = StreamName, string owner = NodeId) => new()
    {
      SessionId = sessionId,
      OwnerServerId = owner,
      CameraId = CameraId.ToString("D"),
      StreamName = stream,
      Owner = "operator",
      ExpectedMediaMtxServerId = expectedMtx ?? ServerId,
      ExpectedAssignmentRevision = revision,
      LeaseSeconds = 30,
    };

    public async ValueTask DisposeAsync() => await Db.DisposeAsync();
  }

  [PostgresFact]
  public async Task Pending_complete_renew_close_and_rejected_inputs()
  {
    await using var fixture = await Fixture.OpenAsync();
    var expectedPath = $"{fixture.SiteId}/{fixture.CameraId:D}/{StreamName}";

    var pending = await fixture.Storage.BeginAsync(fixture.BeginRequest(), CancellationToken.None);
    Assert.True(pending.Found);
    Assert.Equal("pending", pending.State);
    Assert.Equal(expectedPath, pending.PhysicalPath);
    Assert.Equal("http://media.example:8889", pending.ServerOrigin);
    Assert.Equal(fixture.Time.Now.AddSeconds(30).UtcDateTime,
      pending.ExpiresAt.ToDateTime());

    // A second Begin with the same session id is rejected by the primary key: pending must be unique.
    await Assert.ThrowsAnyAsync<Exception>(() =>
      fixture.Storage.BeginAsync(fixture.BeginRequest(), CancellationToken.None));

    foreach (var (request, expected) in new[]
             {
               (fixture.BeginRequest("session-0002", revision: 3), "revision"),
               (fixture.BeginRequest("session-0003", expectedMtx: Guid.NewGuid().ToString()), "MediaMTX"),
               (fixture.BeginRequest("session-0004", owner: "other-node"), "owned"),
               (fixture.BeginRequest("session-0005", stream: "no-webrtc"), "WebRTC"),
               (fixture.BeginRequest("session-0006", stream: "disabled"), "WebRTC"),
               (fixture.BeginRequest("session-0007", stream: "missing"), "stream not found"),
             })
    {
      var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
        fixture.Storage.BeginAsync(request, CancellationToken.None));
      Assert.Contains(expected, error.Message);
    }

    // Complete refuses missing or outsider Locations before it can become open.
    var missingLocation = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      fixture.Storage.CompleteAsync(new CompleteLiveSessionRequest
      {
        SessionId = pending.SessionId,
        OwnerServerId = NodeId,
        LocationPath = string.Empty,
      }, CancellationToken.None));
    Assert.Contains("Location", missingLocation.Message);
    var foreignLocation = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      fixture.Storage.CompleteAsync(new CompleteLiveSessionRequest
      {
        SessionId = pending.SessionId,
        OwnerServerId = NodeId,
        LocationPath = $"/{fixture.SiteId}/{fixture.CameraId:D}/other/whep/sess",
      }, CancellationToken.None));
    Assert.Contains("outside", foreignLocation.Message);

    var location = $"/{expectedPath}/whep/sess-1?token=abc";
    var opened = await fixture.Storage.CompleteAsync(new CompleteLiveSessionRequest
    {
      SessionId = pending.SessionId,
      OwnerServerId = NodeId,
      LocationPath = location,
      LeaseSeconds = 60,
    }, CancellationToken.None);
    Assert.Equal("open", opened.State);
    Assert.Equal(location, opened.LocationPath);
    Assert.Equal(fixture.Time.Now.AddSeconds(60).UtcDateTime, opened.ExpiresAt.ToDateTime());

    // Renew extends only while the camera assignment and channel are unchanged.
    fixture.Time.Now = fixture.Time.Now.AddSeconds(20);
    var renewed = await fixture.Storage.RenewAsync(new RenewLiveSessionRequest
    {
      SessionId = pending.SessionId,
      OwnerServerId = NodeId,
      ExpectedMediaMtxServerId = fixture.ServerId,
      ExpectedAssignmentRevision = 2,
      LeaseSeconds = 60,
    }, CancellationToken.None);
    Assert.True(renewed.StillCurrent);
    Assert.Equal(fixture.Time.Now.AddSeconds(60).UtcDateTime, renewed.Session.ExpiresAt.ToDateTime());

    await fixture.Db.ExecAsync(
      "UPDATE camera_setup SET assignment_revision = 3 WHERE camera_id = $1::uuid;",
      fixture.CameraId);
    var stale = await fixture.Storage.RenewAsync(new RenewLiveSessionRequest
    {
      SessionId = pending.SessionId,
      OwnerServerId = NodeId,
      ExpectedMediaMtxServerId = fixture.ServerId,
      ExpectedAssignmentRevision = 2,
      LeaseSeconds = 60,
    }, CancellationToken.None);
    Assert.False(stale.StillCurrent);
    Assert.Contains("revision", stale.Detail);
    Assert.Equal("open", stale.Session.State);
    Assert.Equal(renewed.Session.ExpiresAt, stale.Session.ExpiresAt);

    var unconfirmed = await fixture.Storage.CloseAsync(new CloseLiveSessionRequest
    {
      SessionId = pending.SessionId,
      OwnerServerId = NodeId,
      State = "close_unconfirmed",
      Detail = "DELETE timed out",
    }, CancellationToken.None);
    Assert.Equal("close_unconfirmed", unconfirmed.State);
    Assert.Equal("DELETE timed out", unconfirmed.CloseDetail);

    var listed = await fixture.Storage.ListAsync(new ListLiveSessionsRequest
    {
      State = "close_unconfirmed",
      OwnerServerId = NodeId,
    }, CancellationToken.None);
    Assert.Single(listed.Sessions);
    Assert.Equal(pending.SessionId, listed.Sessions[0].SessionId);

    // Expiry is evaluated against the supplied clock, not the wall clock.
    var expired = await fixture.Storage.ListAsync(new ListLiveSessionsRequest
    {
      ExpiredOnly = true,
      OwnerServerId = NodeId,
    }, CancellationToken.None);
    Assert.Empty(expired.Sessions);
    fixture.Time.Now = fixture.Time.Now.AddSeconds(120);
    expired = await fixture.Storage.ListAsync(new ListLiveSessionsRequest
    {
      ExpiredOnly = true,
      OwnerServerId = NodeId,
    }, CancellationToken.None);
    Assert.Single(expired.Sessions);

    var closed = await fixture.Storage.CloseAsync(new CloseLiveSessionRequest
    {
      SessionId = pending.SessionId,
      OwnerServerId = NodeId,
      State = "closed",
      Detail = "closed at source",
    }, CancellationToken.None);
    Assert.Equal("closed", closed.State);
    var got = await fixture.Storage.GetAsync(pending.SessionId, NodeId, CancellationToken.None);
    Assert.True(got.Found);
    Assert.Equal("closed", got.State);
    Assert.False((await fixture.Storage.GetAsync(pending.SessionId, "foreign", CancellationToken.None)).Found);
  }


  private sealed class Db : IAsyncDisposable
  {
    private Db(string name, NpgsqlDataSource source, IDbContextFactory<VmsCfgDbContext> factory)
    {
      Name = name;
      Source = source;
      Factory = factory;
    }

    public string Name { get; }
    public NpgsqlDataSource Source { get; }
    public IDbContextFactory<VmsCfgDbContext> Factory { get; }

    public static async Task<Db> CreateAsync()
    {
      var builder = new NpgsqlConnectionStringBuilder(
        Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN")!);
      var name = "ta_live_session_test_" + Guid.NewGuid().ToString("N")[..12];
      var adminBuilder = new NpgsqlConnectionStringBuilder(builder.ConnectionString)
      {
        Database = "postgres",
        Pooling = false,
      };
      await using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
      {
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {name};", admin);
        await create.ExecuteNonQueryAsync();
      }
      var dbBuilder = new NpgsqlConnectionStringBuilder(builder.ConnectionString)
      {
        Database = name,
        Pooling = false,
      };
      await using (var migrationSource = new NpgsqlDataSourceBuilder(dbBuilder.ConnectionString).Build())
      {
        await new VmsDbMigrator(
          migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
          "hashtext('ta_vms_schema_migrations')").MigrateAsync();
      }
      var source = new NpgsqlDataSourceBuilder(dbBuilder.ConnectionString).Build();
      var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
      return new Db(name, source, new PooledDbContextFactory<VmsCfgDbContext>(options));
    }

    public async Task ExecAsync(string sql, params object[] values)
    {
      await using var command = Source.CreateCommand(sql);
      foreach (var value in values)
        command.Parameters.AddWithValue(value);
      await command.ExecuteNonQueryAsync();
    }

    public async Task<object?> ScalarAsync(string sql, params object[] values)
    {
      await using var command = Source.CreateCommand(sql);
      foreach (var value in values)
        command.Parameters.AddWithValue(value);
      return await command.ExecuteScalarAsync();
    }

    public Task AddNodeAsync(string serverId) =>
      ExecAsync("""
        INSERT INTO media_server_node (server_id, fs_id, onvif_id, logger_id, name)
        VALUES ($1, $1 || '-fs', $1 || '-onvif', $1 || '-logger', $1);
        """, serverId);

    public async ValueTask DisposeAsync()
    {
      await Source.DisposeAsync();
      var builder = new NpgsqlConnectionStringBuilder(
        Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN")!);
      var adminBuilder = new NpgsqlConnectionStringBuilder(builder.ConnectionString)
      {
        Database = "postgres",
        Pooling = false,
      };
      try
      {
        await using var admin = new NpgsqlConnection(adminBuilder.ConnectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand(
          $"DROP DATABASE IF EXISTS {Name} WITH (FORCE);", admin);
        await drop.ExecuteNonQueryAsync();
      }
      catch
      {
        // Best-effort cleanup of the scratch database.
      }
    }
  }
}
