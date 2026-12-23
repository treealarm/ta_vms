namespace VmsAnalyticsSingleton;

internal static class SqlText
{
  /// <summary>
  /// Escapes a value for use as a string literal in SQL built in code. Both callers insert
  /// internal identifiers (kind/model of an embedding space) as literals so the planner can match
  /// the partial HNSW index predicate; user input never reaches this helper.
  /// </summary>
  public static string Literal(string value) => "'" + value.Replace("'", "''") + "'";
}
