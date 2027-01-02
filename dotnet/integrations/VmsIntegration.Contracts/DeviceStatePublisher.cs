using System.Collections.Concurrent;
using System.Text.Json;
using Dapr.Client;
using Microsoft.Extensions.Logging;

namespace VmsIntegration.Contracts;

/// <summary>One part of a snapshot: its identity, its state code and, when nested, its parent.</summary>
public sealed record DeviceStatePart(
  string Kind,
  string Token,
  string? Name = null,
  string? State = null,
  string? ParentToken = null,
  bool Present = true);

/// <summary>What a device answered with. The map re-reads the catalog; this is only the report.</summary>
public sealed record DeviceSnapshotReport(
  string Kind,
  string DeviceId,
  bool Reachable,
  IReadOnlyList<DeviceStatePart> Parts,
  IReadOnlyList<string>? Features = null,
  string? Generation = null,
  ulong ConfigRevision = 0,
  DateTimeOffset? ObservedAt = null);

/// <summary>One state transition. <c>State</c> is the manifest's state code.</summary>
public sealed record DeviceEventReport(
  string Kind,
  string DeviceId,
  string PartKind,
  string Token,
  string? State,
  DateTimeOffset? ObservedAt = null,
  string? Generation = null,
  ulong ConfigRevision = 0);

/// <summary>The publisher an adapter's own code depends on; a test supplies a fake.</summary>
public interface IDeviceStatePublisher
{
  Task PublishSnapshotAsync(DeviceSnapshotReport snapshot, CancellationToken ct);

  Task PublishEventAsync(DeviceEventReport evt, CancellationToken ct);
}

/// <summary>The one bus call the SDK makes; a test captures the payload through it.</summary>
public interface IEventPublisher
{
  Task PublishAsync(string pubSubName, string topic, JsonElement data, CancellationToken ct);
}

/// <summary>
/// A publisher whose failure means the fact was not recorded (plan 47e §3.1): the SDK must let
/// the exception reach the caller instead of logging a lost transition away. The Node's ingress
/// publisher implements this: it commits the fact to the local journal before the bus call.
/// </summary>
public interface IReliableEventPublisher : IEventPublisher
{
}

/// <summary>The production <see cref="IEventPublisher"/>: Dapr's own client, unmodified.</summary>
public sealed class DaprEventPublisher(DaprClient dapr) : IEventPublisher
{
  public Task PublishAsync(
    string pubSubName, string topic, JsonElement data, CancellationToken ct) =>
    dapr.PublishEventAsync(pubSubName, topic, data, ct);
}

/// <summary>
/// Publishes <c>device-snapshot</c> and <c>device-event</c> in the envelope the map reads: one
/// epoch per process, a monotonic sequence per (device, part), snake_case keys. The epoch is what
/// lets the map tell a redelivery from a transition of a restarted adapter.
/// </summary>
public sealed class DeviceStatePublisher : IDeviceStatePublisher
{
  public const string EventTopic = "device-event";
  public const string SnapshotTopic = "device-snapshot";

  private static readonly JsonSerializerOptions JsonOptions =
    new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

  private readonly IEventPublisher _events;
  private readonly string _pubSubName;
  private readonly ILogger<DeviceStatePublisher> _logger;
  private readonly ConcurrentDictionary<(string SourceKind, string Device, string PartKind, string Token),
    Sequence> _sequences = new();
  private readonly string _epoch = Guid.NewGuid().ToString();

  public DeviceStatePublisher(
    IEventPublisher events, VmsIntegrationOptions options, ILogger<DeviceStatePublisher> logger)
  {
    _events = events ?? throw new ArgumentNullException(nameof(events));
    _pubSubName = options?.PubSubName ?? string.Empty;
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));
  }

  /// <summary>The epoch every message of this process carries.</summary>
  public string Epoch => _epoch;

  public async Task PublishSnapshotAsync(DeviceSnapshotReport snapshot, CancellationToken ct)
  {
    ArgumentNullException.ThrowIfNull(snapshot);

    if (string.IsNullOrEmpty(_pubSubName))
      return;

    var observedAt = snapshot.ObservedAt ?? DateTimeOffset.UtcNow;
    var payload = new
    {
      source_kind = snapshot.Kind,
      source_id = snapshot.DeviceId,
      reachable = snapshot.Reachable,
      observed_at = observedAt,
      epoch = _epoch,
      device = (object?)null,
      parts = snapshot.Parts.Select(part => new
      {
        kind = part.Kind,
        token = part.Token,
        name = part.Name,
        state = part.State,
        parent_token = part.ParentToken,
        present = part.Present,
      }).ToList(),
      generation = snapshot.Generation,
      config_revision = snapshot.ConfigRevision,
      features = snapshot.Features ?? [],
    };

    await PublishAsync(SnapshotTopic, payload, ct);
  }

  public async Task PublishEventAsync(DeviceEventReport evt, CancellationToken ct)
  {
    ArgumentNullException.ThrowIfNull(evt);

    if (string.IsNullOrEmpty(_pubSubName))
      return;

    // Numbered per part, not per device: the key is the whole fact key the ingress journal stores
    // (source kind, device, part kind and token), so two parts of one device never share a cursor
    // and two sources using one device id cannot collide either.
    var sequence = _sequences
      .GetOrAdd((evt.Kind, evt.DeviceId, evt.PartKind, evt.Token), _ => new Sequence())
      .Next();
    var observedAt = evt.ObservedAt ?? DateTimeOffset.UtcNow;

    var payload = new
    {
      source_kind = evt.Kind,
      source_id = evt.DeviceId,
      part_kind = evt.PartKind,
      token = evt.Token,
      contact = (string?)null,
      active = (bool?)null,
      previous = (object?)null,
      initialized = false,
      polarity_known = true,
      observed_at = observedAt,
      epoch = _epoch,
      seq = sequence,
      state = evt.State,
      generation = evt.Generation,
      config_revision = evt.ConfigRevision,
    };

    await PublishAsync(EventTopic, payload, ct);
  }

  private async Task PublishAsync(string topic, object payload, CancellationToken ct)
  {
    try
    {
      await _events.PublishAsync(
        _pubSubName, topic, JsonSerializer.SerializeToElement(payload, JsonOptions), ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex) when (_events is not IReliableEventPublisher)
    {
      // The map reconciles from the next snapshot; a transition lost here is not worth failing a
      // command over. A reliable publisher (the Node's journal-backed one) never takes this path:
      // an unrecorded fact must reach its caller.
      _logger.LogWarning(ex, "Publishing {Topic} failed", topic);
    }
  }

  private sealed class Sequence
  {
    private long _value;

    public long Next() => Interlocked.Increment(ref _value);
  }
}
