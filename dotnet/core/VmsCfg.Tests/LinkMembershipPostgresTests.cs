using Dapr.Client;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsCfg.Tests;

/// <summary>
/// Durable 47c/47d link membership records and session numbers: the Site reserves strictly higher
/// numbers that survive a restart and are never reissued after a lost welcome; the Node records
/// only a welcome number newer than its persisted maximum; both refuse an unknown, inactive or
/// mismatched membership. Needs PostgreSQL; runs when VMS_CFG_TEST_DSN points at a scratch
/// database.
/// </summary>
[Collection("VmsCfgPostgres")]
public sealed class LinkMembershipPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");
  private const string AuthorityId = "site-1";
  private const string MemberId = "vms-east";
  private const string MembershipId = "membership-east-1";
  private const string LinkId = "link-east-1";

  private sealed class TempDatabase : IAsyncDisposable
  {
    public string Name { get; }
    public string ConnectionString { get; }
    public NpgsqlDataSource Source { get; }

    private TempDatabase(string name, string connectionString, NpgsqlDataSource source)
    {
      Name = name;
      ConnectionString = connectionString;
      Source = source;
    }

    public static async Task<TempDatabase> CreateAsync()
    {
      var baseBuilder = new NpgsqlConnectionStringBuilder(Dsn!);
      var name = "ta_link_test_" + Guid.NewGuid().ToString("N")[..12];
      await using (var admin = new NpgsqlConnection(WithDatabase(baseBuilder, "postgres")))
      {
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {name};", admin);
        await create.ExecuteNonQueryAsync();
      }
      var connectionString = WithDatabase(baseBuilder, name);
      await using (var migrationSource = new NpgsqlDataSourceBuilder(connectionString).Build())
      {
        await new VmsDbMigrator(
          migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
          "hashtext('ta_vms_schema_migrations')").MigrateAsync();
      }
      return new TempDatabase(name, connectionString, new NpgsqlDataSourceBuilder(connectionString).Build());
    }

    public async Task SeedMembershipAsync(
      string authorityId = AuthorityId, string memberId = MemberId,
      string membershipId = MembershipId, string linkId = LinkId, bool active = true)
    {
      await using var command = Source.CreateCommand("""
        INSERT INTO link_membership (authority_id, member_id, membership_id, link_id, active)
        VALUES ($1, $2, $3, $4, $5)
        ON CONFLICT (authority_id, member_id, membership_id) DO UPDATE
        SET link_id = EXCLUDED.link_id, active = EXCLUDED.active;
        """);
      command.Parameters.AddWithValue(authorityId);
      command.Parameters.AddWithValue(memberId);
      command.Parameters.AddWithValue(membershipId);
      command.Parameters.AddWithValue(linkId);
      command.Parameters.AddWithValue(active);
      await command.ExecuteNonQueryAsync();
    }

    public async Task SetActiveAsync(bool active)
    {
      await using var command = Source.CreateCommand("UPDATE link_membership SET active = $1;");
      command.Parameters.AddWithValue(active);
      await command.ExecuteNonQueryAsync();
    }

    public async Task<long> AcceptedMaximumAsync()
    {
      await using var command = Source.CreateCommand(
        "SELECT accepted_session_number FROM link_membership WHERE member_id = $1;");
      command.Parameters.AddWithValue(MemberId);
      return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    private static string WithDatabase(NpgsqlConnectionStringBuilder builder, string database) =>
      new NpgsqlConnectionStringBuilder(builder.ConnectionString)
      {
        Database = database,
        Pooling = false,
      }.ConnectionString;

    public async ValueTask DisposeAsync()
    {
      await Source.DisposeAsync();
      var builder = new NpgsqlConnectionStringBuilder(ConnectionString);
      await using var admin = new NpgsqlConnection(WithDatabase(builder, "postgres"));
      await admin.OpenAsync();
      await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {Name};", admin);
      await drop.ExecuteNonQueryAsync();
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

    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
      Task.CompletedTask;
  }

  [PostgresFact]
  public async Task Reserved_session_numbers_are_strictly_higher_refuse_foreign_membership_and_survive_restart()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    await db.SeedMembershipAsync();

    var storage = new LinkMembershipStorage(db.Source);
    var first = await storage.ReserveSessionNumberAsync(
      AuthorityId, MemberId, MembershipId, LinkId, CancellationToken.None);
    Assert.True(first.Success);
    Assert.Equal(1UL, first.SessionNumber);
    var second = await storage.ReserveSessionNumberAsync(
      AuthorityId, MemberId, MembershipId, LinkId, CancellationToken.None);
    Assert.True(second.Success);
    Assert.Equal(2UL, second.SessionNumber);

    // A restart loses nothing: the counter lives in the database, not in the process.
    await using var restartedSource = new NpgsqlDataSourceBuilder(db.ConnectionString).Build();
    var restarted = new LinkMembershipStorage(restartedSource);
    var third = await restarted.ReserveSessionNumberAsync(
      AuthorityId, MemberId, MembershipId, LinkId, CancellationToken.None);
    Assert.True(third.Success);
    Assert.Equal(3UL, third.SessionNumber);

    Assert.False((await storage.ReserveSessionNumberAsync(
      "other-site", MemberId, MembershipId, LinkId, CancellationToken.None)).Success);
    Assert.False((await storage.ReserveSessionNumberAsync(
      AuthorityId, "vms-west", MembershipId, LinkId, CancellationToken.None)).Success);
    Assert.False((await storage.ReserveSessionNumberAsync(
      AuthorityId, MemberId, "membership-east-2", LinkId, CancellationToken.None)).Success);
    Assert.False((await storage.ReserveSessionNumberAsync(
      AuthorityId, MemberId, MembershipId, "link-other", CancellationToken.None)).Success);

    await db.SetActiveAsync(false);
    var inactive = await storage.ReserveSessionNumberAsync(
      AuthorityId, MemberId, MembershipId, LinkId, CancellationToken.None);
    Assert.False(inactive.Success);
    Assert.Equal(0UL, inactive.SessionNumber);
    // The refused reservation did not consume a number.
    await db.SetActiveAsync(true);
    var fourth = await storage.ReserveSessionNumberAsync(
      AuthorityId, MemberId, MembershipId, LinkId, CancellationToken.None);
    Assert.Equal(4UL, fourth.SessionNumber);
  }

  [PostgresFact]
  public async Task Accepted_session_number_is_the_persisted_maximum_and_stale_welcomes_are_refused()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    await db.SeedMembershipAsync();

    var storage = new LinkMembershipStorage(db.Source);
    Assert.True((await storage.RecordSessionNumberAsync(
      AuthorityId, MemberId, MembershipId, LinkId, 2, CancellationToken.None)).Success);
    Assert.Equal(2L, await db.AcceptedMaximumAsync());

    Assert.False((await storage.RecordSessionNumberAsync(
      AuthorityId, MemberId, MembershipId, LinkId, 2, CancellationToken.None)).Success);
    Assert.False((await storage.RecordSessionNumberAsync(
      AuthorityId, MemberId, MembershipId, LinkId, 1, CancellationToken.None)).Success);
    Assert.False((await storage.RecordSessionNumberAsync(
      AuthorityId, MemberId, MembershipId, LinkId, 0, CancellationToken.None)).Success);
    Assert.Equal(2L, await db.AcceptedMaximumAsync());

    // Skipping numbers is allowed; only an older or equal welcome is stale.
    Assert.True((await storage.RecordSessionNumberAsync(
      AuthorityId, MemberId, MembershipId, LinkId, 4, CancellationToken.None)).Success);
    Assert.Equal(4L, await db.AcceptedMaximumAsync());

    // After a restart the persisted maximum still refuses a stale welcome.
    await using var restartedSource = new NpgsqlDataSourceBuilder(db.ConnectionString).Build();
    var restarted = new LinkMembershipStorage(restartedSource);
    Assert.False((await restarted.RecordSessionNumberAsync(
      AuthorityId, MemberId, MembershipId, LinkId, 4, CancellationToken.None)).Success);
    Assert.True((await restarted.RecordSessionNumberAsync(
      AuthorityId, MemberId, MembershipId, LinkId, 5, CancellationToken.None)).Success);

    Assert.False((await restarted.RecordSessionNumberAsync(
      AuthorityId, "vms-west", MembershipId, LinkId, 6, CancellationToken.None)).Success);
    Assert.False((await restarted.RecordSessionNumberAsync(
      AuthorityId, MemberId, "membership-other", LinkId, 6, CancellationToken.None)).Success);
    Assert.False((await restarted.RecordSessionNumberAsync(
      AuthorityId, MemberId, MembershipId, "link-other", 6, CancellationToken.None)).Success);
    await db.SetActiveAsync(false);
    Assert.False((await restarted.RecordSessionNumberAsync(
      AuthorityId, MemberId, MembershipId, LinkId, 6, CancellationToken.None)).Success);
    Assert.Equal(5L, await db.AcceptedMaximumAsync());
  }

  [PostgresFact]
  public async Task Cfg_rpcs_reserve_and_record_through_the_durable_store()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    await db.SeedMembershipAsync();

    var dapr = new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build();
    var cfg = new CfgServiceImpl(
      null!, null!, null!, null!, null!, null!, null!, dapr, new VmsCfgBusSettings("pubsub", "statestore"),
      null!, null!, null!, null!, null!, null!, null!,
      NullLogger<CfgServiceImpl>.Instance,
      linkMembership: new LinkMembershipStorage(db.Source));

    var reserved = await cfg.ReserveLinkSession(new LinkSessionReservationRequest
    {
      AuthorityId = AuthorityId,
      MemberId = MemberId,
      MembershipId = MembershipId,
      LinkId = LinkId,
    }, TestServerCallContext.Default);
    Assert.True(reserved.Success);
    Assert.Equal(1UL, reserved.SessionNumber);

    var recorded = await cfg.RecordLinkSession(new RecordLinkSessionRequest
    {
      AuthorityId = AuthorityId,
      MemberId = MemberId,
      MembershipId = MembershipId,
      LinkId = LinkId,
      SessionNumber = reserved.SessionNumber,
    }, TestServerCallContext.Default);
    Assert.True(recorded.Success);

    var repeated = await cfg.RecordLinkSession(new RecordLinkSessionRequest
    {
      AuthorityId = AuthorityId,
      MemberId = MemberId,
      MembershipId = MembershipId,
      LinkId = LinkId,
      SessionNumber = reserved.SessionNumber,
    }, TestServerCallContext.Default);
    Assert.False(repeated.Success);

    var foreign = await cfg.ReserveLinkSession(new LinkSessionReservationRequest
    {
      AuthorityId = AuthorityId,
      MemberId = "vms-unknown",
      MembershipId = MembershipId,
      LinkId = LinkId,
    }, TestServerCallContext.Default);
    Assert.False(foreign.Success);
    Assert.Equal(0UL, foreign.SessionNumber);

    // The durable link journal exposes the last reserved session so a restarted Site can retry
    // closing every receiver barrier for sessions that are no longer live.
    var listed = await cfg.ListLinkMemberships(
      new ListLinkMembershipsRequest(), TestServerCallContext.Default);
    var entry = Assert.Single(listed.Memberships);
    Assert.Equal(MembershipId, entry.MembershipId);
    Assert.Equal(1UL, entry.LastReservedSessionNumber);
    Assert.True(entry.Active);

    await db.SetActiveAsync(false);
    Assert.Empty((await cfg.ListLinkMemberships(
      new ListLinkMembershipsRequest(), TestServerCallContext.Default)).Memberships);
  }
}
