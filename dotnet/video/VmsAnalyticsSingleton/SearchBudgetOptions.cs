using System.Globalization;

namespace VmsAnalyticsSingleton;

/// <summary>
/// Search budget and pgvector scan settings (ANALYTICS_SEARCH_*). The variables are optional, but
/// a present value must parse and fall inside its range: an invalid setting fails startup instead
/// of silently falling back to another number.
/// </summary>
public sealed record SearchBudgetOptions(int EfSearch, int MaxScanTuples, int TimeoutMs, int Overfetch)
{
  public const int DefaultEfSearch = 100;
  public const int DefaultMaxScanTuples = 20_000;
  public const int DefaultTimeoutMs = 3_000;
  public const int DefaultOverfetch = 4;
  public const string IterativeScan = "relaxed_order";

  public static SearchBudgetOptions FromEnvironment() => Parse(Environment.GetEnvironmentVariable);

  internal static SearchBudgetOptions Parse(Func<string, string?> read) => new(
    Read(read, "ANALYTICS_SEARCH_EF_SEARCH", DefaultEfSearch, 1, 1_000),
    Read(read, "ANALYTICS_SEARCH_MAX_SCAN_TUPLES", DefaultMaxScanTuples, 1, 1_000_000),
    Read(read, "ANALYTICS_SEARCH_TIMEOUT_MS", DefaultTimeoutMs, 100, 60_000),
    Read(read, "ANALYTICS_SEARCH_OVERFETCH", DefaultOverfetch, 1, 10));

  internal static int Read(
    Func<string, string?> read, string name, int fallback, int min, int max)
  {
    var raw = read(name);
    if (string.IsNullOrWhiteSpace(raw))
      return fallback;
    if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
        || value < min || value > max)
    {
      throw new InvalidOperationException(
        $"Environment variable '{name}' must be an integer in {min}..{max}, got '{raw}'");
    }
    return value;
  }
}
