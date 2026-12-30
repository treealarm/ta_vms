using Microsoft.Extensions.Logging;

namespace VmsLog;

/// <summary>
/// Confirms the applied node configuration generation after a consumer reconciled its slice.
/// A new process first reads the generation from the local VmsCfg database; a reconcile is
/// bracketed by generation reads so one reconcile never spans a generation change (it repeats
/// when the generation moved), and only then is the generation confirmed. A failed reconcile
/// reports the last confirmed generation with the error, leaving the confirmed value behind so
/// lag stays visible and dependent commands stay blocked.
/// </summary>
public sealed class NodeConfigConsumerTracker(
  string consumerId,
  Func<CancellationToken, Task<ulong>> readGenerationAsync,
  Func<ulong, string, CancellationToken, Task> reportAsync,
  ILogger logger,
  bool enabled = true)
{
  private const int MaxGenerationReadAttempts = 3;
  private readonly SemaphoreSlim _gate = new(1, 1);
  private long _confirmedGeneration;

  public string ConsumerId { get; } = consumerId;

  /// <summary>
  /// Only a Node's local VmsCfg owns an applied generation to confirm; on a Site the same services
  /// run against the Site's configuration and keep reconciling normally without confirmations.
  /// </summary>
  public static bool IsNodeProcess() =>
    string.Equals(
      (Environment.GetEnvironmentVariable("TAVMS_ROLE") ?? string.Empty).Trim(),
      "node", StringComparison.OrdinalIgnoreCase);

  /// <summary>The last generation this process reconciled and confirmed.</summary>
  public ulong ConfirmedGeneration => (ulong)Volatile.Read(ref _confirmedGeneration);

  /// <summary>
  /// First read at process start: reads the applied generation from the local VmsCfg database
  /// before the consumer subscribes or reconciles anything. Failure is logged and retried by the
  /// first reconcile.
  /// </summary>
  public async Task<ulong?> InitializeAsync(CancellationToken ct)
  {
    if (!enabled)
      return null;
    try
    {
      return await readGenerationAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(
        ex, "Consumer '{ConsumerId}' could not read the applied configuration generation at startup",
        ConsumerId);
      return null;
    }
  }

  /// <summary>
  /// Runs one reconcile under a stable generation. <paramref name="reconcile"/> returns an error
  /// description when it could not apply the configuration, or null on success. When the
  /// generation changes between the reads before and after, the reconcile is repeated; the
  /// confirmed value advances only for the stable generation.
  /// </summary>
  public async Task<bool> ReconcileAsync(
    Func<CancellationToken, Task<string?>> reconcile, CancellationToken ct)
  {
    await _gate.WaitAsync(ct);
    try
    {
      if (!enabled)
      {
        string? error;
        try
        {
          error = await reconcile(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          logger.LogWarning(
            ex, "Consumer '{ConsumerId}' reconcile failed", ConsumerId);
          error = ex.Message;
        }
        return error is null;
      }

      for (var attempt = 0; attempt < MaxGenerationReadAttempts; attempt++)
      {
        ulong before;
        try
        {
          before = await readGenerationAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          logger.LogWarning(
            ex, "Consumer '{ConsumerId}' could not read the configuration generation before reconcile",
            ConsumerId);
          return false;
        }

        string? error;
        try
        {
          error = await reconcile(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          logger.LogWarning(
            ex, "Consumer '{ConsumerId}' reconcile for generation {Generation} failed",
            ConsumerId, before);
          error = ex.Message;
        }

        if (error is not null)
        {
          await TryReportAsync(ConfirmedGeneration, error, ct);
          return false;
        }

        ulong after;
        try
        {
          after = await readGenerationAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          logger.LogWarning(
            ex, "Consumer '{ConsumerId}' could not read the configuration generation after reconcile",
            ConsumerId);
          return false;
        }

        if (after != before)
        {
          logger.LogInformation(
            "Consumer '{ConsumerId}' saw generation move from {Before} to {After} during reconcile; repeating",
            ConsumerId, before, after);
          continue;
        }

        Volatile.Write(ref _confirmedGeneration, (long)after);
        if (after > 0)
          await TryReportAsync(after, string.Empty, ct);
        return true;
      }

      logger.LogWarning(
        "Consumer '{ConsumerId}' could not reconcile under one stable configuration generation",
        ConsumerId);
      await TryReportAsync(
        ConfirmedGeneration, "configuration generation changed during reconciliation", ct);
      return false;
    }
    finally
    {
      _gate.Release();
    }
  }

  /// <summary>
  /// Reports a runtime execution problem while the reconciled configuration stays confirmed; an
  /// empty error clears the previous execution error.
  /// </summary>
  public async Task ReportExecutionErrorAsync(string error, CancellationToken ct)
  {
    if (!enabled)
      return;
    await _gate.WaitAsync(ct);
    try
    {
      await TryReportAsync(ConfirmedGeneration, error, ct);
    }
    finally
    {
      _gate.Release();
    }
  }

  private async Task TryReportAsync(ulong generation, string error, CancellationToken ct)
  {
    try
    {
      await reportAsync(generation, error, ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      // Confirmation is diagnostic and command admission state; a failed report is retried by
      // the next reconcile or heartbeat and must not break the consumer's own work.
      logger.LogWarning(
        ex, "Consumer '{ConsumerId}' could not report generation {Generation} (error: {Error})",
        ConsumerId, generation, error.Length == 0 ? "<none>" : error);
    }
  }
}
