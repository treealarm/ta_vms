namespace VmsFs.Tests;

/// <summary>
/// A test that needs a PostgreSQL scratch database named by VMS_FS_TEST_DSN. Without the variable
/// it is reported as skipped, not passed, so CI cannot mistake an unexecuted Postgres test for a
/// green one.
/// </summary>
public sealed class PostgresFactAttribute : FactAttribute
{
  private const string DsnVariable = "VMS_FS_TEST_DSN";

  public PostgresFactAttribute()
  {
    if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DsnVariable)))
      Skip = $"{DsnVariable} is not set; PostgreSQL tests need a scratch database";
  }
}
