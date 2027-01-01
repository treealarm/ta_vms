using Google.Protobuf.WellKnownTypes;
using Vms.Cfg;

namespace VmsFs;

/// <summary>
/// Common admission check for a Node's writers and cleaners (plan 47d §3). A Node may write only
/// when its local VmsCfg reports an explicit <c>admitted</c> write-admission row and a valid
/// <c>applied</c> configuration copy; a Site is not gated. An unavailable local RPC is not an
/// approval: it yields a blocking reason just like an explicit refusal, so callers hold their work
/// and retry on a later pass.
/// </summary>
public interface INodeWriteGate
{
  /// <returns>Null when writes are allowed; otherwise a diagnostic reason they are held.</returns>
  Task<string?> CheckAsync(CancellationToken ct);
}

public sealed class LocalNodeWriteGate(
  CfgService.CfgServiceClient cfg,
  ILogger logger,
  bool enabled,
  LocalDiskFailureSignal? failureSignal = null) : INodeWriteGate
{
  private static readonly TimeSpan WarnInterval = TimeSpan.FromMinutes(1);
  private readonly Lock _warnGate = new();
  private DateTime _lastWarnAt = DateTime.MinValue;

  public async Task<string?> CheckAsync(CancellationToken ct)
  {
    // A full disk (including WAL/reserve) is a local fault: no unsafe write is admitted until the
    // background reconciler proved the FS/journal tables readable again.
    if (failureSignal?.IsActive == true)
      return Blocked($"local disk failure: {failureSignal.Detail}");

    if (!enabled)
      return null;

    NodeWriteAdmissionState admission;
    try
    {
      admission = await cfg.GetNodeWriteAdmissionAsync(new Empty(), cancellationToken: ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      return Blocked($"local VmsCfg write admission is unavailable: {ex.Message}");
    }
    if (!string.Equals(admission.State, "admitted", StringComparison.Ordinal))
    {
      var detail = string.IsNullOrWhiteSpace(admission.Detail)
        ? string.Empty
        : $": {admission.Detail}";
      return Blocked($"node write admission is '{admission.State}'{detail}");
    }

    NodeConfigApplyState apply;
    try
    {
      apply = await cfg.GetNodeConfigApplyStateAsync(new Empty(), cancellationToken: ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      return Blocked($"local VmsCfg node configuration state is unavailable: {ex.Message}");
    }
    if (!string.Equals(apply.Status, "applied", StringComparison.Ordinal))
    {
      var detail = string.IsNullOrWhiteSpace(apply.Detail)
        ? string.Empty
        : $": {apply.Detail}";
      return Blocked($"node configuration is '{apply.Status}'{detail}");
    }
    return null;
  }

  private string Blocked(string reason)
  {
    lock (_warnGate)
    {
      var now = DateTime.UtcNow;
      if (now - _lastWarnAt >= WarnInterval)
      {
        _lastWarnAt = now;
        logger.LogWarning("VmsFs: writes are held: {Reason}", reason);
      }
    }
    return reason;
  }
}
