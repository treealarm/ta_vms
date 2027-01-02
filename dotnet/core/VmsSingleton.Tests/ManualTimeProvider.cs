namespace VmsSingleton.Tests;

// Manual clock for the schedule and alarm-override runtime tests. Advance moves wall and
// monotonic time together (normal passage), StepWallClock moves only the wall clock, which is what
// an NTP or operator clock step looks like to the tickers.
internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
  private DateTimeOffset _now = start;
  private long _stamp;

  public override DateTimeOffset GetUtcNow() => _now;
  public override long GetTimestamp() => _stamp;
  public override long TimestampFrequency => TimeSpan.TicksPerSecond;

  public void Advance(TimeSpan by)
  {
    _now += by;
    _stamp += by.Ticks;
  }

  public void AdvanceTo(DateTimeOffset utc) => Advance(utc - _now);

  public void StepWallClockTo(DateTimeOffset utc) => _now = utc;
}
