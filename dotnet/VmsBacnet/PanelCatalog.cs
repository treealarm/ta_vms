using System.Collections.Immutable;
using Vms.Cfg;
using VmsIntegration.Contracts;

namespace VmsBacnet;

/// <summary>One device whose configuration could not be turned into a pollable panel.</summary>
public sealed record InvalidPanelConfig(
  string DeviceId,
  IReadOnlyList<Vms.Integration.ConfigError> Errors);

/// <summary>
/// The immutable set of panels the registry assigned to this instance. The registry is the truth:
/// the SDK source polls it (and signals a change), this catalog replaces the whole set in one
/// assignment, and the poller always reads one consistent snapshot. A change wakes the poller so a
/// panel created through the API is read without restarting the adapter.
/// </summary>
public sealed class PanelCatalog : IHostedService, IDisposable
{
  private sealed record Set(
    ImmutableArray<PanelConfig> Panels,
    ImmutableArray<InvalidPanelConfig> Invalid);

  private readonly IntegrationDeviceSource _source;
  private readonly ILogger<PanelCatalog> _logger;
  private readonly SemaphoreSlim _wake = new(0, 1);
  private volatile Set _current = new([], []);

  public PanelCatalog(IntegrationDeviceSource source, ILogger<PanelCatalog> logger)
  {
    _source = source ?? throw new ArgumentNullException(nameof(source));
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));
  }

  /// <summary>The most recent complete set; replaced as a whole.</summary>
  public IReadOnlyList<PanelConfig> Current => _current.Panels;

  /// <summary>Devices the registry listed but whose configuration the adapter cannot poll.</summary>
  public IReadOnlyList<InvalidPanelConfig> Invalid => _current.Invalid;

  /// <summary>Whether a change is waiting to be read; the tests look at it directly.</summary>
  internal int PendingSignals => _wake.CurrentCount;

  /// <summary>Whether this exact configuration is still the one in force.</summary>
  public bool IsCurrent(PanelConfig panel) =>
    _current.Panels.Any(candidate =>
      string.Equals(candidate.DeviceId, panel.DeviceId, StringComparison.Ordinal)
      && string.Equals(candidate.Generation, panel.Generation, StringComparison.Ordinal)
      && candidate.ConfigRevision == panel.ConfigRevision);

  /// <summary>Waits for the interval, or less when the set changed.</summary>
  public async Task WaitAsync(TimeSpan interval, CancellationToken ct)
  {
    try
    {
      await _wake.WaitAsync(interval, ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
  }

  public Task StartAsync(CancellationToken cancellationToken)
  {
    _source.Changed += Apply;
    // The source may already have polled before this service started; no signal is lost.
    if (_source.Current.Count > 0)
      Apply(_source.Current);
    return Task.CompletedTask;
  }

  public Task StopAsync(CancellationToken cancellationToken)
  {
    _source.Changed -= Apply;
    return Task.CompletedTask;
  }

  /// <summary>
  /// Replaces the set from the registry's answer. A disabled device is not polled; a device whose
  /// values do not parse is reported, not polled, and not turned into connection failures.
  /// </summary>
  internal void Apply(IReadOnlyList<IntegrationDevice> devices)
  {
    var panels = ImmutableArray.CreateBuilder<PanelConfig>(devices.Count);
    var invalid = ImmutableArray.CreateBuilder<InvalidPanelConfig>();

    foreach (var device in devices)
    {
      var summary = device.Summary;
      if (!summary.Enabled)
        continue;

      if (!PanelConfig.TryFrom(summary, device.Fields, out var panel, out var errors))
      {
        invalid.Add(new InvalidPanelConfig(summary.Id, errors));
        _logger.LogWarning(
          "BACnet panel device {DeviceId} has an unusable configuration: {Errors}",
          summary.Id,
          string.Join("; ", errors.Select(error => $"{error.Field}: {error.Message}")));
        continue;
      }

      panels.Add(panel);
    }

    var next = panels.ToImmutable();
    var before = _current;
    var changed = !before.Panels.SequenceEqual(next);

    _current = new Set(next, invalid.ToImmutable());

    if (changed)
      Wake();
  }

  private void Wake()
  {
    try
    {
      _wake.Release();
    }
    catch (SemaphoreFullException)
    {
      // A sweep is already pending; one signal is enough.
    }
  }

  public void Dispose() => _wake.Dispose();
}
