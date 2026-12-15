using System;

namespace VmsMap.Tests;

// A manual clock: UTC and the monotonic stamp advance together, so a cache TTL can be expired
// without waiting. TimeProvider's own GetElapsedTime uses the overridden timestamp and
// frequency, which the cache relies on.
internal sealed class TestClock(DateTimeOffset now) : TimeProvider
{
  private DateTimeOffset _now = now;
  private long _stamp;

  public override DateTimeOffset GetUtcNow() => _now;
  public override long GetTimestamp() => _stamp;
  public override long TimestampFrequency => TimeSpan.TicksPerSecond;

  public void Advance(TimeSpan by)
  {
    _now += by;
    _stamp += by.Ticks;
  }
}
