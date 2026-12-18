namespace VmsCfg;

// Runtime state changes that do not alter declarative configuration: schedule window boundaries
// and alarm override activation/expiry. Every publication returns whether it went out, so a caller
// that owns a transition can retry instead of losing it.
public interface IRuntimeConfigNotifier
{
  Task<bool> NotifyCamerasAsync(IReadOnlyList<string> cameraIds, CancellationToken ct);
}
