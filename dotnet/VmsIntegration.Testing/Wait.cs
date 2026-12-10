namespace VmsIntegration.Testing;

// Contract tests wait for an event the adapter sends asynchronously; a fixed sleep would either
// be flaky or slow every run.
internal static class Wait
{
  public static async Task UntilAsync(
    Func<bool> condition,
    int timeoutMilliseconds = 10_000)
  {
    var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
    while (!condition())
    {
      if (DateTime.UtcNow > deadline)
      {
        throw new TimeoutException("the expected condition was not reached in time");
      }

      await Task.Delay(20);
    }
  }
}
