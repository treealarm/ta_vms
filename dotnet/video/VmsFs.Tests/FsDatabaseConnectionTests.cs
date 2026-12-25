using Npgsql;

namespace VmsFs.Tests;

public sealed class FsDatabaseConnectionTests
{
  private const string CoreHost = "core-pg";
  private const string CorePort = "5433";
  private const string CoreUser = "core-user";
  private const string CorePassword = "core-password";
  private const string Database = "ta_fs";
  private const string NodeHost = "127.0.0.1";
  private const string NodePort = "5432";
  private const string NodeUser = "postgres";
  private const string NodePassword = "node-password";
  private const string ExplicitDsn = "Host=explicit-host;Port=5499;Database=explicit_db;Username=explicit_user;Password=explicit-password";
  private const string SharedDsn = "Host=shared-host;Port=5488;Database=shared_db;Username=shared_user;Password=shared-password";

  [Fact]
  public void Core_keeps_the_explicit_dsn_when_set()
  {
    var env = CoreEnv();
    env["VMS_FS_POSTGRES_DSN"] = ExplicitDsn;
    env["POSTGRES_DSN"] = SharedDsn;

    var connection = FsDatabaseConnection.Resolve(Name => env.GetValueOrDefault(Name));

    Assert.Equal("explicit-host", connection.Host);
    Assert.Equal("explicit_db", connection.Database);
  }

  [Fact]
  public void Core_keeps_the_shared_dsn_when_there_is_no_explicit_one()
  {
    var env = CoreEnv();
    env["POSTGRES_DSN"] = SharedDsn;

    var connection = FsDatabaseConnection.Resolve(Name => env.GetValueOrDefault(Name));

    Assert.Equal("shared-host", connection.Host);
    Assert.Equal("shared_db", connection.Database);
  }

  [Fact]
  public void Core_builds_the_connection_from_the_shared_block()
  {
    var env = CoreEnv();

    var connection = FsDatabaseConnection.Resolve(Name => env.GetValueOrDefault(Name));

    AssertServer(connection, CoreHost, CorePort, CoreUser, CorePassword, Database);
  }

  [Fact]
  public void Core_lets_a_partial_fs_block_override_the_matching_shared_values()
  {
    var env = CoreEnv();
    env["POSTGRES_FS_HOST"] = "fs-host";
    env["POSTGRES_FS_PASSWORD"] = "fs-password";

    var connection = FsDatabaseConnection.Resolve(Name => env.GetValueOrDefault(Name));

    AssertServer(connection, "fs-host", CorePort, CoreUser, "fs-password", Database);
  }

  [Fact]
  public void Standalone_uses_the_shared_block_without_a_role()
  {
    var env = CoreEnv();
    env["TAVMS_ROLE"] = "standalone";

    var connection = FsDatabaseConnection.Resolve(Name => env.GetValueOrDefault(Name));

    AssertServer(connection, CoreHost, CorePort, CoreUser, CorePassword, Database);
  }

  [Fact]
  public void Node_uses_its_own_block_and_never_the_shared_postgres_block()
  {
    var env = CoreEnv();
    env["TAVMS_ROLE"] = "node";
    env["POSTGRES_FS_HOST"] = NodeHost;
    env["POSTGRES_FS_PORT"] = NodePort;
    env["POSTGRES_FS_USER"] = NodeUser;
    env["POSTGRES_FS_PASSWORD"] = NodePassword;
    env["POSTGRES_FS_DB"] = Database;

    var connection = FsDatabaseConnection.Resolve(Name => env.GetValueOrDefault(Name));

    AssertServer(connection, NodeHost, NodePort, NodeUser, NodePassword, Database);
  }

  [Theory]
  [InlineData("POSTGRES_FS_HOST")]
  [InlineData("POSTGRES_FS_PORT")]
  [InlineData("POSTGRES_FS_USER")]
  [InlineData("POSTGRES_FS_PASSWORD")]
  [InlineData("POSTGRES_FS_DB")]
  public void Node_fails_fast_naming_each_missing_block_variable(string missing)
  {
    var env = NodeEnv();
    env.Remove(missing);

    var error = Assert.Throws<InvalidOperationException>(
      () => FsDatabaseConnection.Resolve(Name => env.GetValueOrDefault(Name)));

    Assert.Contains(missing, error.Message);
  }

  [Fact]
  public void Node_refuses_the_shared_postgres_dsn()
  {
    var env = NodeEnv();
    env["POSTGRES_DSN"] = SharedDsn;

    var error = Assert.Throws<InvalidOperationException>(
      () => FsDatabaseConnection.Resolve(Name => env.GetValueOrDefault(Name)));

    Assert.Contains("POSTGRES_DSN", error.Message);
  }

  [Fact]
  public void Node_accepts_the_explicit_fs_dsn_override()
  {
    var env = NodeEnv();
    env["POSTGRES_DSN"] = SharedDsn;
    env["VMS_FS_POSTGRES_DSN"] = ExplicitDsn;

    var connection = FsDatabaseConnection.Resolve(Name => env.GetValueOrDefault(Name));

    Assert.Equal("explicit-host", connection.Host);
    Assert.Equal("explicit_db", connection.Database);
  }

  [Fact]
  public void Node_does_not_fall_back_to_the_shared_block_for_an_existing_database_name()
  {
    // Without the block the node would otherwise inherit POSTGRES_HOST/PORT/USER/PASSWORD and
    // POSTGRES_FS_DB from .env, which is the core's ta_fs.
    var env = CoreEnv();
    env["TAVMS_ROLE"] = "node";

    Assert.Throws<InvalidOperationException>(
      () => FsDatabaseConnection.Resolve(Name => env.GetValueOrDefault(Name)));
  }

  [Fact]
  public void Describe_names_host_and_database_but_never_the_password_or_dsn()
  {
    var env = NodeEnv();

    var connection = FsDatabaseConnection.Resolve(Name => env.GetValueOrDefault(Name));

    var description = connection.Describe();
    Assert.Contains(NodeHost, description);
    Assert.Contains(Database, description);
    Assert.DoesNotContain(NodePassword, description);
    Assert.DoesNotContain(connection.ConnectionString, description);
  }

  [Fact]
  public void Describe_on_a_dsn_override_does_not_leak_the_password()
  {
    var env = CoreEnv();
    env["VMS_FS_POSTGRES_DSN"] = ExplicitDsn;

    var connection = FsDatabaseConnection.Resolve(Name => env.GetValueOrDefault(Name));

    var description = connection.Describe();
    Assert.Contains("explicit-host", description);
    Assert.Contains("explicit_db", description);
    Assert.DoesNotContain("explicit-password", description);
  }

  [Fact]
  public void A_malformed_dsn_error_does_not_repeat_its_value()
  {
    var env = CoreEnv();
    env["VMS_FS_POSTGRES_DSN"] = "not a connection string with secret-value";

    var error = Assert.Throws<InvalidOperationException>(
      () => FsDatabaseConnection.Resolve(Name => env.GetValueOrDefault(Name)));

    Assert.Contains("VMS_FS_POSTGRES_DSN", error.Message);
    Assert.DoesNotContain("secret-value", error.Message);
  }

  private static Dictionary<string, string> CoreEnv() => new()
  {
    ["POSTGRES_HOST"] = CoreHost,
    ["POSTGRES_PORT"] = CorePort,
    ["POSTGRES_USER"] = CoreUser,
    ["POSTGRES_PASSWORD"] = CorePassword,
    ["POSTGRES_FS_DB"] = Database,
  };

  private static Dictionary<string, string> NodeEnv()
  {
    var env = CoreEnv();
    env["TAVMS_ROLE"] = "node";
    env["POSTGRES_FS_HOST"] = NodeHost;
    env["POSTGRES_FS_PORT"] = NodePort;
    env["POSTGRES_FS_USER"] = NodeUser;
    env["POSTGRES_FS_PASSWORD"] = NodePassword;
    return env;
  }

  private static void AssertServer(FsDatabaseConnection connection, string host, string port,
    string user, string password, string database)
  {
    var builder = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
    Assert.Equal(host, connection.Host);
    Assert.Equal(database, connection.Database);
    Assert.Equal(host, builder.Host);
    Assert.Equal(int.Parse(port), builder.Port);
    Assert.Equal(user, builder.Username);
    Assert.Equal(password, builder.Password);
    Assert.Equal(database, builder.Database);
  }
}
