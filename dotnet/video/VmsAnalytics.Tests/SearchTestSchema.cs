using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pgvector.EntityFrameworkCore;

namespace VmsAnalytics.Tests;

/// <summary>A temporary schema with the analytics migrations applied, isolated to one test.</summary>
internal sealed class SearchTestSchema(
  AnalyticsPostgres.Fixture fixture,
  string name,
  NpgsqlDataSource dataSource,
  IDbContextFactory<AnalyticsDbContext> factory)
  : IAsyncDisposable
{
  public string Name { get; } = name;
  public NpgsqlDataSource DataSource { get; } = dataSource;
  public IDbContextFactory<AnalyticsDbContext> Factory { get; } = factory;

  public static async Task<SearchTestSchema> CreateAsync(
    AnalyticsPostgres.Fixture fixture, string? connectionOptions = null)
  {
    var name = "search_test_" + Guid.NewGuid().ToString("N");
    await using (var connection = await fixture.DataSource.OpenConnectionAsync())
    {
      await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{name}\"", connection))
        await create.ExecuteNonQueryAsync();
      await using (var path = new NpgsqlCommand(
        $"SET search_path TO \"{name}\", public", connection))
        await path.ExecuteNonQueryAsync();
      await AnalyticsPostgres.RunMigrationAsync(connection, "0000_init.sql");
      await AnalyticsPostgres.RunMigrationAsync(connection, "0001_identity.sql");
      await AnalyticsPostgres.RunMigrationAsync(connection, "0002_search.sql");
      await AnalyticsPostgres.RunMigrationAsync(connection, "0003_sessions_idempotency.sql");
      await AnalyticsPostgres.RunMigrationAsync(connection, "0004_node_ownership.sql");
    }

    var csb = new NpgsqlConnectionStringBuilder(fixture.Dsn) { SearchPath = $"{name}, public" };
    if (connectionOptions is not null)
      csb.Options = connectionOptions;
    var builder = new NpgsqlDataSourceBuilder(csb.ConnectionString);
    builder.UseVector();
    var dataSource = builder.Build();
    var dbOptions = new DbContextOptionsBuilder<AnalyticsDbContext>()
      .UseNpgsql(dataSource, o => o.UseVector())
      .Options;
    return new SearchTestSchema(
      fixture, name, dataSource, new TestFactory(dbOptions));
  }

  public async ValueTask DisposeAsync()
  {
    await DataSource.DisposeAsync();
    await using var connection = await fixture.DataSource.OpenConnectionAsync();
    await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{Name}\" CASCADE", connection);
    await drop.ExecuteNonQueryAsync();
  }

  private sealed class TestFactory(DbContextOptions<AnalyticsDbContext> options)
    : IDbContextFactory<AnalyticsDbContext>
  {
    public AnalyticsDbContext CreateDbContext() => new(options);
    public Task<AnalyticsDbContext> CreateDbContextAsync(CancellationToken ct = default) =>
      Task.FromResult(new AnalyticsDbContext(options));
  }
}
