using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging;
using Vms.Reactions;

namespace VmsIntegration.Contracts;

/// <summary>The local ingress journal write, as the Node publisher needs it.</summary>
public interface IDeviceIngressJournal
{
  /// <summary>Commits one fact; throws when it was not committed.</summary>
  Task AcceptFactAsync(AcceptFactRequest request, CancellationToken ct);
}

/// <summary>The production journal: the local VmsSingleton's ReactionsService over Dapr.</summary>
public sealed class DaprDeviceIngressJournal(ReactionsService.ReactionsServiceClient client)
  : IDeviceIngressJournal
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

  public async Task AcceptFactAsync(AcceptFactRequest request, CancellationToken ct)
  {
    var response = await client.AcceptFactAsync(
      request, deadline: DateTime.UtcNow.Add(CallTimeout), cancellationToken: ct);
    if (!response.Accepted)
      throw new InvalidOperationException($"ingress journal refused fact '{request.DeliveryKey}'");
  }
}

/// <summary>
/// The Node's reliable <see cref="IEventPublisher"/> (plan 47e §3.1): every device event or
/// snapshot is committed to the local ingress journal before it is put on the bus. The journal is
/// the acknowledgement — a failed write is thrown to the source so it retries the same fact, while
/// a failed bus call after the commit is only logged: the fact is already durable and the 47g
/// outbox owns its delivery to Site.
/// </summary>
public sealed class NodeIngressEventPublisher(
  IDeviceIngressJournal journal,
  IEventPublisher bus,
  ILogger<NodeIngressEventPublisher> logger) : IReliableEventPublisher
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

  public const int DefaultAttempts = 3;
  public static readonly TimeSpan DefaultDelay = TimeSpan.FromMilliseconds(250);
  public async Task PublishAsync(
    string pubSubName, string topic, JsonElement data, CancellationToken ct)
  {
    if (topic == DeviceStatePublisher.EventTopic)
      await RecordEventAsync(data, ct);
    else if (topic == DeviceStatePublisher.SnapshotTopic)
      await RecordSnapshotAsync(data, ct);

    try
    {
      await bus.PublishAsync(pubSubName, topic, data, ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      // The fact is already in the durable ingress journal and its outbox row is written in the
      // same transaction; the bus only carries live updates while Site is reachable.
      logger.LogWarning(ex,
        "Publishing {Topic} after its ingress journal commit failed; the journal keeps it", topic);
    }
  }

  private async Task RecordEventAsync(JsonElement data, CancellationToken ct)
  {
    var sourceKind = Text(data, "source_kind") ?? string.Empty;
    var sourceId = Text(data, "source_id") ?? string.Empty;
    var partKind = Text(data, "part_kind") ?? string.Empty;
    var token = Text(data, "token") ?? string.Empty;
    var epoch = Text(data, "epoch") ?? string.Empty;
    var seq = Long(data, "seq");
    var deliveryKey = $"device-event:{sourceKind}:{sourceId}:{partKind}:{token}:{epoch}:{seq}";

    var request = new AcceptFactRequest
    {
      DeliveryKey = deliveryKey,
      SourceKind = sourceKind,
      SourceId = sourceId,
      PartKind = partKind,
      PartToken = token,
      Initialized = Bool(data, "initialized") ?? false,
      PolarityKnown = Bool(data, "polarity_known") ?? true,
      Previous = PreviousText(data),
      ObservedAt = ReadTimestamp(data, "observed_at"),
      Epoch = epoch,
      Seq = seq,
      Generation = Text(data, "generation") ?? string.Empty,
      ConfigRevision = Long(data, "config_revision"),
      State = Text(data, "state") ?? string.Empty,
      ParametersJson = ByteString.CopyFromUtf8("{}"),
    };
    if (data.TryGetProperty("contact", out var contact) &&
        contact.ValueKind == JsonValueKind.String)
    {
      request.Contact = contact.GetString() ?? string.Empty;
    }
    if (data.TryGetProperty("active", out var active) &&
        active.ValueKind is JsonValueKind.True or JsonValueKind.False)
    {
      request.Active = active.GetBoolean();
    }

    await AcceptAsync(request, ct);
  }

  private async Task RecordSnapshotAsync(JsonElement data, CancellationToken ct)
  {
    if (!data.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
      return;

    var sourceKind = Text(data, "source_kind") ?? string.Empty;
    var sourceId = Text(data, "source_id") ?? string.Empty;
    var epoch = Text(data, "epoch") ?? string.Empty;
    var observed = ObservedAt(data);
    var observedAt = observed is { } at
      ? Timestamp.FromDateTime(at)
      : null;
    // Snapshot facts have no per-part seq: their separate revision is the observation time, and
    // the replay of one snapshot computes the same delivery key so it is idempotent.
    var revision = (observed ?? DateTime.UtcNow).Ticks;

    var generation = Text(data, "generation") ?? string.Empty;
    var configRevision = Long(data, "config_revision");
    var reachable = Bool(data, "reachable") ?? true;

    foreach (var part in parts.EnumerateArray())
    {
      var partKind = Text(part, "kind") ?? string.Empty;
      var token = Text(part, "token") ?? string.Empty;
      var state = Text(part, "state") ?? string.Empty;
      if (partKind.Length == 0)
        continue;

      var parameters = JsonSerializer.Serialize(new
      {
        present = Bool(part, "present") ?? true,
        parent_token = Text(part, "parent_token"),
        name = Text(part, "name"),
        reachable,
      });
      var request = new AcceptFactRequest
      {
        DeliveryKey =
          $"device-snapshot:{sourceKind}:{sourceId}:{epoch}:{revision}:{partKind}:{token}",
        SourceKind = sourceKind,
        SourceId = sourceId,
        PartKind = partKind,
        PartToken = token,
        Initialized = true,
        PolarityKnown = true,
        ObservedAt = observedAt,
        Epoch = epoch,
        Seq = 0,
        SnapshotRevision = revision,
        Generation = generation,
        ConfigRevision = configRevision,
        State = state,
        ParametersJson = ByteString.CopyFromUtf8(parameters),
      };
      await AcceptAsync(request, ct);
    }
  }

  private async Task AcceptAsync(AcceptFactRequest request, CancellationToken ct)
  {
    Exception? last = null;
    for (var attempt = 1; attempt <= DefaultAttempts; attempt++)
    {
      try
      {
        await journal.AcceptFactAsync(request, ct);
        return;
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        last = ex;
        logger.LogWarning(ex,
          "Accepting device fact '{DeliveryKey}' failed (attempt {Attempt}/{Attempts})",
          request.DeliveryKey, attempt, DefaultAttempts);
        if (attempt < DefaultAttempts)
        {
          try { await Task.Delay(DefaultDelay, ct); }
          catch (OperationCanceledException) { throw; }
        }
      }
    }
    throw new InvalidOperationException(
      $"device fact '{request.DeliveryKey}' was not recorded in the ingress journal", last);
  }

  private static string? Text(JsonElement element, string name) =>
    element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
      ? value.GetString()
      : null;

  private static bool? Bool(JsonElement element, string name) =>
    element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
      ? value.GetBoolean()
      : null;

  private static long Long(JsonElement element, string name) =>
    element.TryGetProperty(name, out var value) &&
    value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
      ? number
      : 0;

  private static string PreviousText(JsonElement data) =>
    data.TryGetProperty("previous", out var previous) && previous.ValueKind != JsonValueKind.Null
      ? previous.ValueKind == JsonValueKind.String
        ? previous.GetString() ?? string.Empty
        : previous.GetRawText()
      : string.Empty;

  private static DateTime? ObservedAt(JsonElement data)
  {
    if (!data.TryGetProperty("observed_at", out var value) ||
        value.ValueKind != JsonValueKind.String ||
        !DateTimeOffset.TryParse(value.GetString(), out var parsed))
      return null;
    return DateTime.SpecifyKind(parsed.UtcDateTime, DateTimeKind.Utc);
  }

  private static Timestamp? ReadTimestamp(JsonElement data, string name)
  {
    if (!data.TryGetProperty(name, out var value) ||
        value.ValueKind != JsonValueKind.String ||
        !DateTimeOffset.TryParse(value.GetString(), out var parsed))
      return null;
    return Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
      DateTime.SpecifyKind(parsed.UtcDateTime, DateTimeKind.Utc));
  }
}
