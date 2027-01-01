using System.Text;
using System.Text.Json;
using Dapr.Client;
using Google.Protobuf;
using Npgsql;
using VmsJournal;
using ProtoState = Vms.State;

namespace VmsCfg;

/// <summary>
/// Node-side producer of replaceable runtime state (plan 47g §2). video_srv keeps writing its
/// local Dapr state-store keys (<c>ms-status-*</c>, <c>stream-stats-*</c>,
/// <c>recorder-state-*</c>); this collector reads them on the Node and publishes structured state
/// records through the owner storage, linking stream statistics and recorder state with the
/// current node pair and camera assignment revision. It never copies a local Dapr key across the
/// link. At 80% outbound queue pressure the optional statistics telemetry is wound down first; the
/// heartbeat stays.
/// </summary>
public sealed class NodeStateCollector(
  NodeStateStorage storage,
  NpgsqlDataSource dataSource,
  DaprClient dapr,
  DeploymentProfile profile,
  TimeProvider time,
  ILogger<NodeStateCollector> logger) : BackgroundService
{
  public const string PollSecondsEnv = "VMS_NODE_STATE_POLL_SECONDS";
  private const int DefaultPollSeconds = 5;
  private static readonly TimeSpan HeartbeatStaleAfter = TimeSpan.FromSeconds(45);

  private static readonly string SourceVersion =
    Environment.GetEnvironmentVariable("VMS_SOURCE_VERSION")
    ?? typeof(NodeStateCollector).Assembly.GetName().Version?.ToString()
    ?? "47g";

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    if (!profile.NodeProfile)
      return;
    var stateStoreName = Environment.GetEnvironmentVariable("DAPR_STATE_STORE_NAME");
    if (string.IsNullOrWhiteSpace(stateStoreName))
    {
      logger.LogWarning(
        "Node state collector is disabled: DAPR_STATE_STORE_NAME is not set on this Node VmsCfg");
      return;
    }
    int pollSeconds;
    var rawPoll = Environment.GetEnvironmentVariable(PollSecondsEnv);
    if (string.IsNullOrWhiteSpace(rawPoll))
      pollSeconds = DefaultPollSeconds;
    else if (!int.TryParse(rawPoll, out pollSeconds) || pollSeconds <= 0)
      throw new InvalidOperationException(
        $"Optional environment variable '{PollSecondsEnv}' must be a positive integer");
    var interval = TimeSpan.FromSeconds(pollSeconds);

    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await CollectAsync(stateStoreName, stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Node state collection pass failed; retrying");
      }
      try
      {
        await Task.Delay(interval, time, stoppingToken);
      }
      catch (OperationCanceledException)
      {
        break;
      }
    }
  }

  private sealed record LocalIdentity(string SourceId, string MembershipId);

  private async Task<LocalIdentity?> ReadIdentityAsync(CancellationToken ct)
  {
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      SELECT member_id, membership_id FROM link_membership
      WHERE active
      ORDER BY accepted_session_number DESC, membership_id
      LIMIT 1;
      """, conn);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
      return null;
    var member = reader.GetString(0);
    if (string.IsNullOrWhiteSpace(member))
      return null;
    return new LocalIdentity(member, reader.GetString(1));
  }

  private sealed record LocalStream(
    string CameraId, string ServerId, ulong AssignmentRevision, string StreamName,
    string FsId, string OnvifId, string DaprKey);

  private sealed record LocalRecorder(
    string CameraId, string ServerId, ulong AssignmentRevision,
    string FsId, string OnvifId, string DaprKey);

  private sealed record LocalService(
    string IntegrationId, string AppId, string Version,
    DateTime RegisteredAt, DateTime LastSeenAt);

  private async Task CollectAsync(string stateStoreName, CancellationToken ct)
  {
    var identity = await ReadIdentityAsync(ct);
    if (identity is null)
      return;

    var streams = new List<LocalStream>();
    await using (var conn = await dataSource.OpenConnectionAsync(ct))
    await using (var cmd = new NpgsqlCommand("""
      SELECT c.camera_id::text, c.server_id, c.assignment_revision, s.stream_name,
             COALESCE(n.fs_id, ''), COALESCE(n.onvif_id, '')
      FROM camera_setup c
      JOIN camera_stream s ON s.camera_id = c.camera_id
      LEFT JOIN media_server_node n ON n.server_id = c.server_id
      WHERE c.server_id = $1
      ORDER BY c.camera_id, s.stream_name;
      """, conn))
    {
      cmd.Parameters.AddWithValue(identity.SourceId);
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
      {
        var cameraId = reader.GetString(0);
        var streamName = reader.GetString(3);
        streams.Add(new LocalStream(
          cameraId,
          reader.GetString(1),
          (ulong)reader.GetInt64(2),
          streamName,
          reader.GetString(4),
          reader.GetString(5),
          $"stream-stats-{cameraId}/{streamName}"));
      }
    }

    var recorders = streams
      .GroupBy(s => s.CameraId, StringComparer.Ordinal)
      .Select(group =>
      {
        var first = group.First();
        return new LocalRecorder(
          group.Key, first.ServerId, first.AssignmentRevision, first.FsId, first.OnvifId,
          $"recorder-state-{group.Key}");
      })
      .ToList();

    var heartbeatKey = $"ms-status-{identity.SourceId}";
    var keys = new List<string> { heartbeatKey };
    keys.AddRange(streams.Select(s => s.DaprKey));
    keys.AddRange(recorders.Select(r => r.DaprKey));
    IReadOnlyList<BulkStateItem> items;
    try
    {
      items = await dapr.GetBulkStateAsync(stateStoreName, keys, null, cancellationToken: ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex,
        "Reading local Dapr state store for Node state export failed");
      return;
    }
    var byKey = items.ToDictionary(i => i.Key, i => i.Value, StringComparer.Ordinal);
    var sourceTime = StateRules.ToTimestamp(time.GetUtcNow().UtcDateTime);

    if (byKey.TryGetValue(heartbeatKey, out var heartbeat) && !string.IsNullOrEmpty(heartbeat))
    {
      var payload = Encoding.UTF8.GetBytes(heartbeat);
      await PublishAsync(new ProtoState.PublishStateRequest
      {
        MembershipId = identity.MembershipId,
        Producer = "video_srv",
        SourceId = identity.SourceId,
        Kind = StateKinds.MediaServerHeartbeat,
        StateKey = StateKeys.MediaServerHeartbeat(identity.SourceId),
        SourceVersion = SourceVersion,
        SourceTime = sourceTime,
        Payload = ByteString.CopyFrom(payload),
        PayloadSha256 = JournalSha256.Hex(payload),
        PairServerId = identity.SourceId,
      }, ct);
    }

    await PublishObservedServicesAsync(identity, sourceTime, ct);

    var pressure = await ReadOutboundPressureAsync(ct);
    if (pressure is "warning" or "exhausted")
      return;

    foreach (var stream in streams)
    {
      if (!byKey.TryGetValue(stream.DaprKey, out var value) || string.IsNullOrEmpty(value))
        continue;
      // The local Dapr key is only an input to the on-Node mapping; the wire key and payload
      // carry the camera/stream identity, the current node pair and the assignment revision.
      var payload = Encoding.UTF8.GetBytes(value);
      await PublishAsync(new ProtoState.PublishStateRequest
      {
        MembershipId = identity.MembershipId,
        Producer = "video_srv",
        SourceId = identity.SourceId,
        Kind = StateKinds.StreamStats,
        StateKey = StateKeys.StreamStats(stream.CameraId, stream.StreamName),
        SourceVersion = SourceVersion,
        SourceTime = sourceTime,
        AssignmentRevision = stream.AssignmentRevision,
        PairServerId = stream.ServerId,
        PairFsId = stream.FsId,
        PairOnvifId = stream.OnvifId,
        Payload = ByteString.CopyFrom(payload),
        PayloadSha256 = JournalSha256.Hex(payload),
      }, ct);
    }

    foreach (var recorder in recorders)
    {
      if (!byKey.TryGetValue(recorder.DaprKey, out var value) || string.IsNullOrEmpty(value))
        continue;
      var payload = Encoding.UTF8.GetBytes(value);
      await PublishAsync(new ProtoState.PublishStateRequest
      {
        MembershipId = identity.MembershipId,
        Producer = "video_srv",
        SourceId = identity.SourceId,
        Kind = StateKinds.RecorderState,
        StateKey = StateKeys.RecorderState(recorder.CameraId),
        SourceVersion = SourceVersion,
        SourceTime = sourceTime,
        AssignmentRevision = recorder.AssignmentRevision,
        PairServerId = recorder.ServerId,
        PairFsId = recorder.FsId,
        PairOnvifId = recorder.OnvifId,
        Payload = ByteString.CopyFrom(payload),
        PayloadSha256 = JournalSha256.Hex(payload),
      }, ct);
    }
  }

  private async Task PublishObservedServicesAsync(
    LocalIdentity identity, Google.Protobuf.WellKnownTypes.Timestamp sourceTime,
    CancellationToken ct)
  {
    var services = new List<LocalService>();
    await using (var conn = await dataSource.OpenConnectionAsync(ct))
    await using (var cmd = new NpgsqlCommand("""
      SELECT integration_id, app_id, version, registered_at, last_seen_at
      FROM integration_observation
      WHERE server_id = $1
      ORDER BY integration_id, app_id;
      """, conn))
    {
      cmd.Parameters.AddWithValue(identity.SourceId);
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
      {
        services.Add(new LocalService(
          reader.GetString(0),
          reader.GetString(1),
          reader.GetString(2),
          reader.GetDateTime(3),
          reader.GetDateTime(4)));
      }
    }

    var payload = JsonSerializer.SerializeToUtf8Bytes(new
    {
      services = services.Select(s => new
      {
        integration_id = s.IntegrationId,
        app_id = s.AppId,
        version = s.Version,
        registered_at = s.RegisteredAt.ToUniversalTime().ToString("O"),
        last_seen_at = s.LastSeenAt.ToUniversalTime().ToString("O"),
      }).ToList(),
    });
    await PublishAsync(new ProtoState.PublishStateRequest
    {
      MembershipId = identity.MembershipId,
      Producer = "vmscfg",
      SourceId = identity.SourceId,
      Kind = StateKinds.DeviceServices,
      StateKey = StateKeys.Device("services", identity.SourceId),
      SourceVersion = SourceVersion,
      SourceTime = sourceTime,
      PairServerId = identity.SourceId,
      Payload = ByteString.CopyFrom(payload),
      PayloadSha256 = JournalSha256.Hex(payload),
    }, ct);
  }

  private async Task<string> ReadOutboundPressureAsync(CancellationToken ct)
  {
    try
    {
      var record = await storage.ReadLiveStateAsync(
        StateKinds.QueueState, StateKeys.QueueState("outbound"), ct);
      if (record is null || record.Payload.Length == 0)
        return "normal";
      using var doc = JsonDocument.Parse(record.Payload.ToByteArray());
      if (!doc.RootElement.TryGetProperty("pressure", out var pressure) ||
          pressure.ValueKind != JsonValueKind.String)
        return "normal";
      return pressure.GetString() switch
      {
        "warning" => "warning",
        "exhausted" => "exhausted",
        _ => "normal",
      };
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      return "normal";
    }
  }

  private async Task PublishAsync(ProtoState.PublishStateRequest request, CancellationToken ct)
  {
    var result = await storage.PublishAsync(request, ct);
    if (!result.Success)
    {
      logger.LogWarning(
        "Node state publish for kind '{Kind}' key '{Key}' was refused: {Detail}",
        request.Kind, request.StateKey, result.Detail);
    }
  }

  /// <summary>Freshness of a projected heartbeat row by the Site's receive time.</summary>
  public static bool IsHeartbeatFreshAt(DateTime nowUtc, DateTime receivedAtUtc) =>
    nowUtc - receivedAtUtc <= HeartbeatStaleAfter;

  public static TimeSpan StaleAfter => HeartbeatStaleAfter;
}
