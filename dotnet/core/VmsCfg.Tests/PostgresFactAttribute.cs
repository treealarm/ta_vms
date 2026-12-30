namespace VmsCfg.Tests;

/// <summary>
/// A test that needs a PostgreSQL scratch database named by VMS_CFG_TEST_DSN. Without the variable
/// it is reported as skipped, not passed, so an unexecuted PostgreSQL test cannot look green.
/// The mandatory stand job sets VMS_TEST_REQUIRE_DATABASES=1: in that mode a missing DSN is not a
/// skip, and the test body fails with the variable's name.
/// </summary>
public sealed class PostgresFactAttribute : FactAttribute
{
  public const string DsnVariable = "VMS_CFG_TEST_DSN";
  public const string RequireVariable = "VMS_TEST_REQUIRE_DATABASES";

  public PostgresFactAttribute()
  {
    if (PostgresConfigured) return;
    if (RequireDatabases) return;
    Skip = $"{DsnVariable} is not set; PostgreSQL tests need a scratch database";
  }

  private static bool PostgresConfigured =>
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DsnVariable));

  private static bool RequireDatabases =>
    string.Equals(Environment.GetEnvironmentVariable(RequireVariable), "1", StringComparison.Ordinal);

  /// <summary>Fails with the missing variable's name when the required scratch database is absent.</summary>
  public static void RequireDsn()
  {
    Assert.True(PostgresConfigured,
      $"{DsnVariable} is not set; PostgreSQL tests need a scratch database");
  }
}
