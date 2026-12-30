using System.Collections.Concurrent;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Vms.Cfg;

namespace VmsSingleton;

/// <summary>
/// Drives the permanent deletion of devices: a device in <c>deleting</c> is cleaned up by every
/// history owner in turn, and when all of them report nothing left, VmsCfg removes its registry row.
/// </summary>
/// <remarks>
/// VmsCfg's <c>deleting</c> status is the durable queue: a service restart or a missed
/// <c>device-purge-requested</c> message is recovered by the periodic pending scan. A short
/// per-device keyed gate keeps an event and a poll from running the same device twice; a brief
/// overlap between two process incarnations is safe because every owner and CompleteDevicePurge
/// are idempotent.
/// </remarks>
public sealed class DeviceHistoryPurgeService(
  CfgService.CfgServiceClient cfgClient,
  IEnumerable<IDeviceHistoryOwner> owners,
  ILogger<DeviceHistoryPurgeService> logger) : BackgroundService
{
  internal const int BatchSize = 500;

  private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
  private static readonly TimeSpan PassBudget = TimeSpan.FromSeconds(20);
  private static readonly TimeSpan BatchPause = TimeSpan.FromMilliseconds(100);
  private static readonly TimeSpan CfgTimeout = TimeSpan.FromSeconds(10);

  private readonly IDeviceHistoryOwner[] _owners = owners.ToArray();
  private readonly ConcurrentDictionary<(string Kind, string Id), byte> _inFlight = new();
  private readonly SemaphoreSlim _wake = new(0, 1);

  /// <summary>Wakes the loop early; the device itself is read from VmsCfg's pending list.</summary>
  public void Wake()
  {
    try
    {
      _wake.Release();
    }
    catch (SemaphoreFullException)
    {
      // One pending wake-up is enough.
    }
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    var delay = TimeSpan.Zero;
    while (!stoppingToken.IsCancellationRequested)
    {
      if (delay > TimeSpan.Zero)
      {
        try
        {
          await _wake.WaitAsync(delay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
          return;
        }
      }

      var pendingLeft = false;
      try
      {
        pendingLeft = await RunPassAsync(stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        pendingLeft = true;
        logger.LogError(ex, "Device history purge pass failed");
      }

      delay = pendingLeft ? RetryDelay : PollInterval;
    }
  }

  /// <summary>
  /// One bounded pass over every device VmsCfg reports as deleting. Returns true when at least one
  /// device was left for the next pass (a owner failed, returned remaining, or the budget ran out).
  /// </summary>
  internal async Task<bool> RunPassAsync(
    CancellationToken ct, TimeSpan? budget = null, TimeSpan? batchPause = null)
  {
    var deadline = DateTime.UtcNow + (budget ?? PassBudget);
    var pause = batchPause ?? BatchPause;

    var response = await cfgClient.ListDevicesPendingPurgeAsync(
      new ListDevicesPendingPurgeRequest(),
      new CallOptions(deadline: DateTime.UtcNow.Add(CfgTimeout), cancellationToken: ct));

    var left = false;
    foreach (var device in response.Devices)
    {
      if (ct.IsCancellationRequested)
        break;
      if (DateTime.UtcNow >= deadline)
      {
        left = true;
        break;
      }

      // The Site's durable purge barrier must be ready: every known owner of the device's
      // intervals and queues confirmed that history writing stopped, or a permanently retired
      // node's carrier fate was confirmed by an administrator. History owners are not asked to
      // delete anything while a writer or an unreachable node could still append.
      if (!device.BarrierReady)
      {
        logger.LogDebug(
          "Device '{DeviceId}' of kind '{Kind}' stays deleting: purge barrier is not ready",
          device.Id, device.Kind);
        left = true;
        continue;
      }

      // The Site's durable purge barrier must be ready: every known owner of the device's
      // intervals and queues confirmed that history writing stopped, or a permanently retired
      // node's carrier fate was confirmed by an administrator. History owners are not asked to
      // delete anything while a writer or an unreachable node could still append.
      if (!device.BarrierReady)
      {
        logger.LogDebug(
          "Device '{DeviceId}' of kind '{Kind}' stays deleting: purge barrier is not ready",
          device.Id, device.Kind);
        left = true;
        continue;
      }

      var completed = await ProcessDeviceAsync(device.Kind, device.Id, deadline, pause, ct);
      if (!completed)
        left = true;
    }

    return left;
  }

  private async Task<bool> ProcessDeviceAsync(
    string kind, string id, DateTime deadline, TimeSpan batchPause, CancellationToken ct)
  {
    var key = (kind, id);
    if (!_inFlight.TryAdd(key, 0))
      return false;

    try
    {
      var pendingOwners = Enumerable.Range(0, _owners.Length).ToList();
      var failed = false;

      while (pendingOwners.Count > 0 && DateTime.UtcNow < deadline)
      {
        var called = false;
        foreach (var index in pendingOwners.ToList())
        {
          if (DateTime.UtcNow >= deadline)
            break;

          called = true;
          var owner = _owners[index];
          try
          {
            var remaining = await owner.PurgeBatchAsync(kind, id, BatchSize, ct);
            if (!remaining)
              pendingOwners.Remove(index);
          }
          catch (OperationCanceledException) when (ct.IsCancellationRequested)
          {
            throw;
          }
          catch (Exception ex)
          {
            failed = true;
            pendingOwners.Remove(index);
            logger.LogWarning(
              ex,
              "History owner {Owner} failed to purge device '{DeviceId}' of kind '{Kind}'",
              owner.Name, id, kind);
          }
        }

        if (pendingOwners.Count == 0 || !called)
          break;

        await PauseAsync(batchPause, ct);
      }

      if (failed || pendingOwners.Count > 0)
        return false;

      try
      {
        await cfgClient.CompleteDevicePurgeAsync(
          new CompleteDevicePurgeRequest { Id = id, Kind = kind },
          new CallOptions(deadline: DateTime.UtcNow.Add(CfgTimeout), cancellationToken: ct));
        logger.LogInformation(
          "Device '{DeviceId}' of kind '{Kind}' was permanently deleted", id, kind);
        return true;
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        logger.LogWarning(
          ex, "Completing the purge of device '{DeviceId}' failed; it stays in deleting", id);
        return false;
      }
    }
    finally
    {
      _inFlight.TryRemove(key, out _);
    }
  }

  private static async Task PauseAsync(TimeSpan pause, CancellationToken ct)
  {
    if (pause <= TimeSpan.Zero)
      return;

    try
    {
      await Task.Delay(pause, ct);
    }
    catch (OperationCanceledException)
    {
      // The caller's loop checks the token.
    }
  }
}
