using Npgsql;

namespace VmsFs;

/// <summary>
/// The PostgreSQL connection VmsFs uses for its filesystem database (ta_fs).
/// </summary>
/// <remarks>
/// Core, standalone and dev keep the existing chain: an explicit DSN, the general POSTGRES_DSN,
/// then the shared POSTGRES_* block with optional POSTGRES_FS_* overrides. A node
/// (TAVMS_ROLE=node) owns its filesystem database and must be given the complete POSTGRES_FS_*
/// block; the core's shared POSTGRES_* and POSTGRES_DSN are never a fallback there.
/// </remarks>
internal sealed record FsDatabaseConnection(string ConnectionString, string Host, string Database)
{
  private static readonly string[] NodeBlockKeys =
  [
    "POSTGRES_FS_HOST", "POSTGRES_FS_PORT", "POSTGRES_FS_USER", "POSTGRES_FS_PASSWORD", "POSTGRES_FS_DB",
  ];

  /// <summary>Host and database name only: never the password or the whole DSN.</summary>
  public string Describe() => $"database '{Database}' on host '{Host}'";

  public static FsDatabaseConnection Resolve(Func<string, string?> env)
  {
    if (string.Equals(Value(env, "TAVMS_ROLE"), "node", StringComparison.OrdinalIgnoreCase))
      return ResolveNode(env);

    if (Value(env, "VMS_FS_POSTGRES_DSN") is { } explicitDsn)
      return FromDsn(explicitDsn, "VMS_FS_POSTGRES_DSN");
    if (Value(env, "POSTGRES_DSN") is { } dsn)
      return FromDsn(dsn, "POSTGRES_DSN");

    var host = Value(env, "POSTGRES_FS_HOST") ?? Require(env, "POSTGRES_HOST");
    var port = Value(env, "POSTGRES_FS_PORT") ?? Require(env, "POSTGRES_PORT");
    var portVariable = Value(env, "POSTGRES_FS_PORT") is not null ? "POSTGRES_FS_PORT" : "POSTGRES_PORT";
    var user = Value(env, "POSTGRES_FS_USER") ?? Require(env, "POSTGRES_USER");
    var password = Value(env, "POSTGRES_FS_PASSWORD") ?? Require(env, "POSTGRES_PASSWORD");
    var database = Require(env, "POSTGRES_FS_DB");
    return FromParts(host, port, portVariable, user, password, database);
  }

  private static FsDatabaseConnection ResolveNode(Func<string, string?> env)
  {
    // A node's explicit override for non-standard dev/test setups; the installer and join never
    // write it.
    if (Value(env, "VMS_FS_POSTGRES_DSN") is { } explicitDsn)
      return FromDsn(explicitDsn, "VMS_FS_POSTGRES_DSN");

    if (Value(env, "POSTGRES_DSN") is not null)
      throw new InvalidOperationException(
        "POSTGRES_DSN is the core's database and is not used for ta_fs on a node (TAVMS_ROLE=node): " +
        "set the node's POSTGRES_FS_HOST, POSTGRES_FS_PORT, POSTGRES_FS_USER, POSTGRES_FS_PASSWORD and POSTGRES_FS_DB");

    var missing = NodeBlockKeys.Where(k => Value(env, k) is null).ToList();
    if (missing.Count > 0)
      throw new InvalidOperationException(
        $"TAVMS_ROLE=node requires the node's filesystem database connection; not set: {string.Join(", ", missing)} " +
        "(the shared POSTGRES_* block is not used for ta_fs on a node)");

    return FromParts(env("POSTGRES_FS_HOST")!, env("POSTGRES_FS_PORT")!, "POSTGRES_FS_PORT",
      env("POSTGRES_FS_USER")!, env("POSTGRES_FS_PASSWORD")!, env("POSTGRES_FS_DB")!);
  }

  private static FsDatabaseConnection FromParts(string host, string port, string portVariable,
    string user, string password, string database)
  {
    if (!int.TryParse(port, out var parsed) || parsed is <= 0 or > 65535)
      throw new InvalidOperationException($"Environment variable '{portVariable}' must be a valid port number");
    var builder = new NpgsqlConnectionStringBuilder
    {
      Host = host,
      Port = parsed,
      Username = user,
      Password = password,
      Database = database,
    };
    return new FsDatabaseConnection(builder.ConnectionString, host, database);
  }

  private static FsDatabaseConnection FromDsn(string dsn, string variable)
  {
    try
    {
      var builder = new NpgsqlConnectionStringBuilder(dsn);
      if (string.IsNullOrWhiteSpace(builder.Host) || string.IsNullOrWhiteSpace(builder.Database))
        throw new ArgumentException("host and database are required");
      return new FsDatabaseConnection(builder.ConnectionString, builder.Host, builder.Database);
    }
    catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
    {
      // Never attach the value or its text: a DSN carries the password.
      throw new InvalidOperationException($"{variable} is not a valid PostgreSQL connection string", ex);
    }
  }

  private static string? Value(Func<string, string?> env, string name) =>
    env(name) is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value) ? value : null;

  private static string Require(Func<string, string?> env, string name) =>
    Value(env, name) ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");
}
