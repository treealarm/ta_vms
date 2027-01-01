using Npgsql;
using System.Text.Json;

namespace VmsFs;

/// <summary>
/// Local disk failure boundary (plan 47g §2): a full disk including WAL/reserve is a local fault
/// where not even the counter can be trusted. Unsafe writes fail and are never acknowledged; the
/// condition is signalled outside the failed volume through the optional
/// <c>VMS_OUTBOUND_FAILURE_SIGNAL_PATH</c> file (and always on stderr), so an operator can see it
/// even when the database volume itself cannot accept a write. The marker is cleared only after
/// the owner verified the FS/journal tables are readable again.
/// </summary>
public sealed class LocalDiskFailureSignal
{
  public const string SignalPathEnv = "VMS_OUTBOUND_FAILURE_SIGNAL_PATH";

  private readonly object _gate = new();
  private readonly string? _signalPath;
  private bool _active;
  private string _detail = string.Empty;
  private DateTime _sinceUtc;

  public LocalDiskFailureSignal()
    : this(Environment.GetEnvironmentVariable(SignalPathEnv))
  {
  }

  public LocalDiskFailureSignal(string? signalPath)
  {
    _signalPath = string.IsNullOrWhiteSpace(signalPath) ? null : signalPath.Trim();
  }

  public bool IsActive
  {
    get { lock (_gate) return _active; }
  }

  public string Detail
  {
    get { lock (_gate) return _detail; }
  }

  public DateTime SinceUtc
  {
    get { lock (_gate) return _sinceUtc; }
  }

  public static bool IsDiskFull(Exception exception)
  {
    for (var current = exception; current is not null; current = current.InnerException)
    {
      if (current is PostgresException pg && pg.SqlState == PostgresErrorCodes.DiskFull)
        return true;
      if (current is IOException io && (io.HResult & 0xFFFF) is 28 or 112)
        return true;
      var message = current.Message ?? string.Empty;
      if (message.Contains("No space left on device", StringComparison.OrdinalIgnoreCase) ||
          message.Contains("disk is full", StringComparison.OrdinalIgnoreCase) ||
          message.Contains("disk_full", StringComparison.OrdinalIgnoreCase))
        return true;
    }
    return false;
  }

  /// <summary>Records the local fault and writes the marker outside the failed volume.</summary>
  public bool Report(Exception exception, string operation)
  {
    if (!IsDiskFull(exception))
      return false;
    string detail;
    lock (_gate)
    {
      _active = true;
      _sinceUtc = DateTime.UtcNow;
      _detail = $"{operation}: {exception.GetType().Name}: {exception.Message}";
      detail = _detail;
      if (_signalPath is not null)
      {
        try
        {
          File.WriteAllText(_signalPath, JsonSerializer.Serialize(new
          {
            state = "local_disk_failure",
            operation,
            detail = _detail,
            since_utc = _sinceUtc.ToString("O"),
          }));
        }
        catch (Exception writeEx)
        {
          // The signal path itself may be unavailable; stderr still reports the fault.
          Console.Error.WriteLine(
            $"local disk failure signal file '{_signalPath}' could not be written: {writeEx.Message}");
        }
      }
    }
    Console.Error.WriteLine($"VmsFs local disk failure ({detail})");
    return true;
  }

  /// <summary>Clears the fault marker after a successful FS/journal consistency read.</summary>
  public void MarkReconciled()
  {
    bool wasActive;
    lock (_gate)
    {
      wasActive = _active;
      _active = false;
      _detail = string.Empty;
      if (_signalPath is not null)
      {
        try
        {
          if (File.Exists(_signalPath))
            File.Delete(_signalPath);
        }
        catch (Exception ex)
        {
          Console.Error.WriteLine(
            $"local disk failure signal file '{_signalPath}' could not be removed: {ex.Message}");
        }
      }
    }
    if (wasActive)
      Console.Error.WriteLine("VmsFs local disk failure cleared after FS/journal reconciliation");
  }
}
