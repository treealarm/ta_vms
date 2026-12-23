namespace VmsAnalyticsSingleton.Tests;

/// <summary>
/// A test that needs a PostgreSQL scratch database with pgvector named by VMS_ANALYTICS_TEST_DSN.
/// Without the variable it is reported as skipped, not passed, as VmsFs and VmsMap do.
/// </summary>
public sealed class PostgresFactAttribute : FactAttribute
{
  private const string DsnVariable = "VMS_ANALYTICS_TEST_DSN";

  public PostgresFactAttribute()
  {
    if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DsnVariable)))
      Skip = $"{DsnVariable} is not set; PostgreSQL tests need a scratch database";
  }
}
