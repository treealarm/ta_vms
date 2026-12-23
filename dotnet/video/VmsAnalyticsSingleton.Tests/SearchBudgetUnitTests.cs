using Npgsql;

namespace VmsAnalyticsSingleton.Tests;

public sealed class SearchBudgetUnitTests
{
  private const string EfName = "ANALYTICS_SEARCH_EF_SEARCH";
  private const string ScanName = "ANALYTICS_SEARCH_MAX_SCAN_TUPLES";
  private const string TimeoutName = "ANALYTICS_SEARCH_TIMEOUT_MS";
  private const string OverfetchName = "ANALYTICS_SEARCH_OVERFETCH";

  [Fact]
  public void MissingVariablesUseDocumentedDefaults()
  {
    var options = SearchBudgetOptions.Parse(_ => null);

    Assert.Equal(SearchBudgetOptions.DefaultEfSearch, options.EfSearch);
    Assert.Equal(SearchBudgetOptions.DefaultMaxScanTuples, options.MaxScanTuples);
    Assert.Equal(SearchBudgetOptions.DefaultTimeoutMs, options.TimeoutMs);
    Assert.Equal(SearchBudgetOptions.DefaultOverfetch, options.Overfetch);
  }

  [Fact]
  public void ValidVariablesAreParsed()
  {
    var values = new Dictionary<string, string?>
    {
      [EfName] = "200",
      [ScanName] = "45000",
      [TimeoutName] = "5000",
      [OverfetchName] = "7",
    };

    var options = SearchBudgetOptions.Parse(name => values.GetValueOrDefault(name));

    Assert.Equal(200, options.EfSearch);
    Assert.Equal(45_000, options.MaxScanTuples);
    Assert.Equal(5_000, options.TimeoutMs);
    Assert.Equal(7, options.Overfetch);
  }

  [Theory]
  [InlineData(EfName, "abc")]
  [InlineData(EfName, "0")]
  [InlineData(EfName, "1001")]
  [InlineData(ScanName, "0")]
  [InlineData(ScanName, "1000001")]
  [InlineData(TimeoutName, "99")]
  [InlineData(TimeoutName, "60001")]
  [InlineData(OverfetchName, "0")]
  [InlineData(OverfetchName, "11")]
  public void InvalidVariableFailsParsing(string name, string raw)
  {
    var ex = Assert.Throws<InvalidOperationException>(() =>
      SearchBudgetOptions.Parse(key => key == name ? raw : null));

    Assert.Contains(name, ex.Message, StringComparison.Ordinal);
  }

  [Fact]
  public void RemainingBudgetShrinksBeforeEachOperatorAndFailsWhenExhausted()
  {
    var elapsed = new Queue<long>([0, 1200, 3100]);
    var budget = new SearchBudget(3000, () => elapsed.Dequeue());

    Assert.Equal(3000, budget.NextStatementTimeoutMs());
    Assert.Equal(1800, budget.NextStatementTimeoutMs());
    Assert.Throws<SearchBudgetExceededException>(() => budget.NextStatementTimeoutMs());
  }

  [Fact]
  public void QueryCanceledWithoutCallerCancellationIsBudgetFailure()
  {
    var ex = QueryCanceled();

    var translated = PostgresEmbeddingSearchStore.TranslateQueryCanceled(ex, CancellationToken.None);

    Assert.IsType<SearchBudgetExceededException>(translated);
  }

  [Fact]
  public void QueryCanceledWithCallerCancellationStaysCancellation()
  {
    var ex = QueryCanceled();
    using var cts = new CancellationTokenSource();
    cts.Cancel();

    var translated = PostgresEmbeddingSearchStore.TranslateQueryCanceled(ex, cts.Token);

    Assert.IsType<OperationCanceledException>(translated);
    Assert.IsNotType<SearchBudgetExceededException>(translated);
  }

  private static PostgresException QueryCanceled() =>
    new("canceling statement due to statement timeout", "ERROR", "ERROR",
      PostgresErrorCodes.QueryCanceled);
}
