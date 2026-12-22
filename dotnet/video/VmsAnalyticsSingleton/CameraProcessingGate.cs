using System.Collections.Concurrent;

namespace VmsAnalyticsSingleton;

// Per-camera barrier between detection processing and a camera leaving the watch set.
//
// HandleAsync checks the watch cache only at its start; it then saves a crop, calls RetainEvent
// and persists a row. Stopping a watch (or trashing a camera) must not let a new detection start
// once the camera is gone, and a purge must wait for the operations already in flight. The gate
// counts active operations and can be closed for a camera: Enter fails while closed, and
// WaitForIdleAsync answers when the active count reaches zero.
public sealed class CameraProcessingGate
{
  private sealed class State
  {
    public int Active;
    public bool Closed;
    public TaskCompletionSource? Idle;
  }

  private readonly ConcurrentDictionary<string, State> _states = new(StringComparer.Ordinal);

  public IDisposable? TryEnter(string cameraId)
  {
    var state = _states.GetOrAdd(cameraId, _ => new State());
    lock (state)
    {
      if (state.Closed)
        return null;

      state.Active++;
    }

    return new Lease(this, cameraId);
  }

  public void Close(string cameraId)
  {
    var state = _states.GetOrAdd(cameraId, _ => new State());
    lock (state)
      state.Closed = true;
  }

  public void Open(string cameraId)
  {
    if (!_states.TryGetValue(cameraId, out var state))
      return;
    lock (state)
      state.Closed = false;
  }

  public bool IsClosed(string cameraId) =>
    _states.TryGetValue(cameraId, out var state) && IsClosed(state);

  public bool IsOpen(string cameraId) => !IsClosed(cameraId);

  // Called after a watch reconcile: cameras that still have an enabled watch are open, every
  // camera that left the watch set is closed.
  public void Sync(IReadOnlyCollection<string> runningCameraIds)
  {
    var running = runningCameraIds.ToHashSet(StringComparer.Ordinal);
    foreach (var (cameraId, state) in _states)
    {
      if (running.Contains(cameraId))
      {
        lock (state)
          state.Closed = false;
      }
      else
      {
        lock (state)
          state.Closed = true;
      }
    }
  }

  public async Task<bool> WaitForIdleAsync(
    string cameraId, TimeSpan timeout, CancellationToken ct)
  {
    var state = _states.GetOrAdd(cameraId, _ => new State());
    Task idle;
    lock (state)
    {
      if (state.Active == 0)
        return true;

      state.Idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      idle = state.Idle.Task;
    }

    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    cts.CancelAfter(timeout);
    try
    {
      await idle.WaitAsync(cts.Token);
      return true;
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
      return false;
    }
  }

  public int ActiveCount(string cameraId)
  {
    if (!_states.TryGetValue(cameraId, out var state))
      return 0;
    lock (state)
      return state.Active;
  }

  private void Exit(string cameraId)
  {
    if (!_states.TryGetValue(cameraId, out var state))
      return;

    TaskCompletionSource? idle = null;
    lock (state)
    {
      if (state.Active > 0)
        state.Active--;
      if (state.Active == 0 && state.Idle is not null)
      {
        idle = state.Idle;
        state.Idle = null;
      }
    }

    idle?.TrySetResult();
  }

  private static bool IsClosed(State state)
  {
    lock (state)
      return state.Closed;
  }

  private sealed class Lease(CameraProcessingGate gate, string cameraId) : IDisposable
  {
    private int _disposed;

    public void Dispose()
    {
      if (Interlocked.Exchange(ref _disposed, 1) == 0)
        gate.Exit(cameraId);
    }
  }
}
