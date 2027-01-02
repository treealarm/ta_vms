using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using VmsLog;

namespace VmsSingleton.Scheduling;

/// <summary>Last observed external time-synchronization state of this machine.</summary>
public sealed record ClockSyncStatus(bool? Synchronized, string Source, string Detail)
{
  public static readonly ClockSyncStatus Unknown = new(null, "none", "no local time-sync status source");
}

/// <summary>
/// Marks whether the local clock is under external time synchronization (NTP / w32time). The
/// schedule runtime never waits for it and never asks Site: windows always evaluate against the
/// local UTC clock, and an unsynchronized clock is only made visible in the log and entity-state
/// feed so the operator knows why a boundary may drift.
/// </summary>
public sealed class ClockSyncMonitor(
  ILogger<ClockSyncMonitor> logger,
  EntityStatePublisher? publisher = null,
  Func<CancellationToken, Task<ClockSyncStatus>>? prober = null,
  TimeProvider? time = null) : BackgroundService
{
  private static readonly TimeSpan ProbeInterval = TimeSpan.FromMinutes(1);
  private readonly Func<CancellationToken, Task<ClockSyncStatus>> _probe = prober ?? ProbeAsync;
  private readonly TimeProvider _time = time ?? TimeProvider.System;
  private ClockSyncStatus _status = ClockSyncStatus.Unknown;

  public ClockSyncStatus Status => _status;

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      await ProbeOnceAsync(stoppingToken);
      try
      {
        await Task.Delay(ProbeInterval, _time, stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        return;
      }
    }
  }

  internal async Task ProbeOnceAsync(CancellationToken ct)
  {
    ClockSyncStatus next;
    try
    {
      next = await _probe(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      next = new ClockSyncStatus(null, "probe", ex.Message);
    }

    if (next != _status)
    {
      if (next.Synchronized == true)
        logger.LogInformation("External time synchronization active ({Source})", next.Source);
      else if (next.Synchronized == false)
        logger.LogWarning(
          "External time synchronization is not active ({Source}: {Detail}); recording schedules " +
          "evaluate against the local clock and do not wait for NTP",
          next.Source, next.Detail);
      else
        logger.LogWarning(
          "External time synchronization status is unknown ({Detail}); recording schedules " +
          "evaluate against the local clock and do not wait for NTP",
          next.Detail);
    }
    _status = next;
    publisher?.Publish("clock", "time-sync", new
    {
      synchronized = next.Synchronized,
      source = next.Source,
      detail = next.Detail,
      checked_at_utc = _time.GetUtcNow().UtcDateTime,
    });
  }

  internal static async Task<ClockSyncStatus> ProbeAsync(CancellationToken ct)
  {
    if (OperatingSystem.IsLinux()) return await ProbeLinuxAsync(ct);
    if (OperatingSystem.IsWindows()) return await ProbeWindowsAsync(ct);
    return ClockSyncStatus.Unknown;
  }

  private static async Task<ClockSyncStatus> ProbeLinuxAsync(CancellationToken ct)
  {
    // systemd-timesyncd publishes its synchronized word here. When the file is absent, fall back
    // to timedatectl, which also covers chrony / ntpd under systemd.
    const string systemdFlag = "/run/systemd/timesync/synchronized";
    try
    {
      if (File.Exists(systemdFlag))
      {
        var value = (await File.ReadAllTextAsync(systemdFlag, ct)).Trim();
        return new ClockSyncStatus(value == "1", "systemd-timesyncd",
          value == "1" ? "synchronized" : "not synchronized");
      }
    }
    catch (IOException)
    {
      // Fall through to timedatectl.
    }
    catch (UnauthorizedAccessException)
    {
      // Fall through to timedatectl.
    }

    var (exit, output) = await RunAsync("timedatectl", ["show", "-p", "NTPSynchronized", "--value"], ct);
    if (exit == 0)
    {
      var value = output.Trim().ToLowerInvariant();
      if (value == "yes") return new ClockSyncStatus(true, "timedatectl", "NTPSynchronized=yes");
      if (value == "no") return new ClockSyncStatus(false, "timedatectl", "NTPSynchronized=no");
    }
    return new ClockSyncStatus(null, "timedatectl", exit == 0 ? "unrecognised output" : "timedatectl unavailable");
  }

  private static async Task<ClockSyncStatus> ProbeWindowsAsync(CancellationToken ct)
  {
    var (exit, output) = await RunAsync("w32tm", ["/query", "/status"], ct);
    if (exit != 0)
      return new ClockSyncStatus(null, "w32tm", "w32tm unavailable");
    if (output.Contains("Local CMOS Clock", StringComparison.OrdinalIgnoreCase)
        || output.Contains("Free-running System Clock", StringComparison.OrdinalIgnoreCase))
      return new ClockSyncStatus(false, "w32tm", "local CMOS clock");
    if (output.Contains("Source:", StringComparison.OrdinalIgnoreCase))
      return new ClockSyncStatus(true, "w32tm", "w32tm status reports a time source");
    return new ClockSyncStatus(null, "w32tm", "unrecognised output");
  }

  private static async Task<(int Exit, string Output)> RunAsync(
    string fileName, IReadOnlyList<string> arguments, CancellationToken ct)
  {
    try
    {
      var start = new ProcessStartInfo(fileName)
      {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
      };
      foreach (var argument in arguments)
        start.ArgumentList.Add(argument);
      using var process = Process.Start(start);
      if (process is null)
        return (-1, string.Empty);
      using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
      timeout.CancelAfter(TimeSpan.FromSeconds(2));
      try
      {
        var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, output);
      }
      catch (OperationCanceledException) when (!ct.IsCancellationRequested)
      {
        try { process.Kill(entireProcessTree: true); } catch { }
        return (-1, string.Empty);
      }
    }
    catch (Exception)
    {
      return (-1, string.Empty);
    }
  }
}

public static class ClockSyncModule
{
  public static IServiceCollection AddClockSyncMonitor(this IServiceCollection services)
  {
    services.AddSingleton<ClockSyncMonitor>();
    services.AddHostedService(sp => sp.GetRequiredService<ClockSyncMonitor>());
    return services;
  }
}
