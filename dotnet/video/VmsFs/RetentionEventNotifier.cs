using Dapr.Client;

namespace VmsFs;

/// <summary>Best-effort signal that a new retention episode was created or extended.</summary>
public interface IRetentionEventNotifier
{
  void NotifyCreated(string cameraId, string? streamName, DateTime alarmStartTs, bool raiseAlarm);
}

public sealed class DaprRetentionEventNotifier(DaprClient daprClient) : IRetentionEventNotifier
{
  public const string Topic = "retention-event-created";

  private static readonly string PubSubName =
    Environment.GetEnvironmentVariable("PUBSUB_NAME")
      ?? throw new InvalidOperationException("Required environment variable 'PUBSUB_NAME' is not set");

  // It carries addressing only: a subscriber reads the episode back through ListRetentionEvents.
  // The wire names are snake_case because every subscriber matches them literally — a camelCase
  // payload deserializes into an all-null record and is dropped in silence, which is exactly what
  // happened on the first live run.
  public void NotifyCreated(
    string cameraId, string? streamName, DateTime alarmStartTs, bool raiseAlarm)
  {
    _ = Task.Run(async () =>
    {
      try
      {
        await daprClient.PublishEventAsync(PubSubName, Topic,
          new
          {
            camera_id = cameraId,
            stream_name = streamName,
            alarm_start_ts = alarmStartTs,
            raise_alarm = raiseAlarm,
          });
      }
      catch (Exception ex)
      {
        Console.Error.WriteLine($"retention-event-created publish failed for '{cameraId}': {ex}");
      }
    });
  }
}
