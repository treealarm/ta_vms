using System.Diagnostics;

namespace VmsAnalyticsSingleton;

/// <summary>The search phase has one time budget, not one timeout per SQL operator.</summary>
internal sealed class SearchBudget
{
  private readonly int _timeoutMs;
  private readonly Func<long> _elapsedMs;
  private readonly Stopwatch _stopwatch = new();

  internal SearchBudget(int timeoutMs, Func<long>? elapsedMs = null)
  {
    _timeoutMs = timeoutMs;
    _stopwatch.Start();
    _elapsedMs = elapsedMs ?? (() => _stopwatch.ElapsedMilliseconds);
  }

  /// <summary>Remaining milliseconds to put into statement_timeout before the next operator.</summary>
  public int NextStatementTimeoutMs()
  {
    var remaining = _timeoutMs - _elapsedMs();
    if (remaining <= 0)
      throw new SearchBudgetExceededException();
    return (int)Math.Min(remaining, int.MaxValue);
  }
}

internal sealed class SearchBudgetExceededException(Exception? inner = null)
  : Exception("search budget exceeded", inner);
