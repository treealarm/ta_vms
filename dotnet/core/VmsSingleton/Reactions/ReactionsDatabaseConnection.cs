using Npgsql;

namespace VmsSingleton.Reactions;

/// <summary>
/// The Node's local reactions/ingress database (POSTGRES_REACTIONS_DB). On a Node the complete
/// POSTGRES_REACTIONS_* block is required and the shared POSTGRES_* block is never a fallback;
/// outside a Node the explicit DSN or the shared block may be used for tests and development.
/// </summary>
public sealed record ReactionsDatabaseConnection(string ConnectionString, string Host, string Database)
{
  private static readonly string[] NodeBlockKeys =
  [
    "POSTGRES_REACTIONS_HOST", "POSTGRES_REACTIONS_PORT", "POSTGRES_REACTIONS_USER",
    "POSTGRES_REACTIONS_PASSWORD", "POSTGRES_REACTIONS_DB",
  ];

  public string Describe() => $"database '{Database}' on host '{Host}'";

  public static ReactionsDatabaseConnection Resolve(Func<string, string?> env)
  {
    if (string.Equals(Value(env, "TAVMS_ROLE"), "node", StringComparison.OrdinalIgnoreCase))
      return ResolveNode(env);

    if (Value(env, "VMS_REACTIONS_POSTGRES_DSN") is { } explicitDsn)
      return FromDsn(explicitDsn, "VMS_REACTIONS_POSTGRES_DSN");
    if (Value(env, "POSTGRES_DSN") is { } dsn)
      return FromDsn(dsn, "POSTGRES_DSN");

    var host = Value(env, "POSTGRES_REACTIONS_HOST") ?? Require(env, "POSTGRES_HOST");
    var port = Value(env, "POSTGRES_REACTIONS_PORT") ?? Require(env, "POSTGRES_PORT");
    var portVariable = Value(env, "POSTGRES_REACTIONS_PORT") is not null
      ? "POSTGRES_REACTIONS_PORT" : "POSTGRES_PORT";
    var user = Value(env, "POSTGRES_REACTIONS_USER") ?? Require(env, "POSTGRES_USER");
    var password = Value(env, "POSTGRES_REACTIONS_PASSWORD") ?? Require(env, "POSTGRES_PASSWORD");
    var database = Require(env, "POSTGRES_REACTIONS_DB");
    return FromParts(host, port, portVariable, user, password, database);
  }

  private static ReactionsDatabaseConnection ResolveNode(Func<string, string?> env)
  {
    if (Value(env, "VMS_REACTIONS_POSTGRES_DSN") is { } explicitDsn)
      return FromDsn(explicitDsn, "VMS_REACTIONS_POSTGRES_DSN");

    if (Value(env, "POSTGRES_DSN") is not null)
      throw new InvalidOperationException(
        "POSTGRES_DSN is the core's database and is not used for reactions on a node " +
        "(TAVMS_ROLE=node): set the node's POSTGRES_REACTIONS_HOST, POSTGRES_REACTIONS_PORT, " +
        "POSTGRES_REACTIONS_USER, POSTGRES_REACTIONS_PASSWORD and POSTGRES_REACTIONS_DB");

    var missing = NodeBlockKeys.Where(k => Value(env, k) is null).ToList();
    if (missing.Count > 0)
      throw new InvalidOperationException(
        $"TAVMS_ROLE=node requires the node's reactions database connection; not set: " +
        $"{string.Join(", ", missing)} (the shared POSTGRES_* block is not used for reactions on a node)");

    return FromParts(env("POSTGRES_REACTIONS_HOST")!, env("POSTGRES_REACTIONS_PORT")!,
      "POSTGRES_REACTIONS_PORT", env("POSTGRES_REACTIONS_USER")!,
      env("POSTGRES_REACTIONS_PASSWORD")!, env("POSTGRES_REACTIONS_DB")!);
  }

  private static ReactionsDatabaseConnection FromParts(
    string host, string port, string portVariable, string user, string password, string database)
  {
    if (!int.TryParse(port, out var parsed) || parsed is <= 0 or > 65535)
      throw new InvalidOperationException(
        $"Environment variable '{portVariable}' must be a valid port number");
    var builder = new NpgsqlConnectionStringBuilder
    {
      Host = host,
      Port = parsed,
      Username = user,
      Password = password,
      Database = database,
    };
    return new ReactionsDatabaseConnection(builder.ConnectionString, host, database);
  }

  private static ReactionsDatabaseConnection FromDsn(string dsn, string variable)
  {
    try
    {
      var builder = new NpgsqlConnectionStringBuilder(dsn);
      if (string.IsNullOrWhiteSpace(builder.Host) || string.IsNullOrWhiteSpace(builder.Database))
        throw new ArgumentException("host and database are required");
      return new ReactionsDatabaseConnection(builder.ConnectionString, builder.Host, builder.Database);
    }
    catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
    {
      throw new InvalidOperationException($"{variable} is not a valid PostgreSQL connection string", ex);
    }
  }

  private static string? Value(Func<string, string?> env, string name) =>
    env(name) is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value) ? value : null;

  private static string Require(Func<string, string?> env, string name) =>
    Value(env, name) ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");
}
