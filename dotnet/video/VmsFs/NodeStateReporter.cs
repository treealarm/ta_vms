using System.Text;
using System.Text.Json;
using Dapr.Client;
using Google.Protobuf;
using Vms.Cfg;
using VmsLog;
using VmsJournal;
using ProtoState = Vms.State;

namespace VmsFs;

/// <summary>
/// Publishes this Node's replaceable observations to local VmsCfg: free space of each storage root
/// and the outbound queue budget pressure. The pressure record is what winds down optional
/// telemetry and edge import at 80% of the queue budget; the queue itself never evicts accepted
/// facts to make room (plan 47g §2).
/// </summary>
public sealed class NodeStateReporter(
  CfgService.CfgServiceClient cfg,
  StorageListCache storageList,
  OutboundJournal journal,
  VmsFsNodePairing pairing,
  TimeProvider time,
  ILogger<NodeStateReporter> logger) : BackgroundService
{
  public const string ReportSecondsEnv = "VMS_NODE_STATE_REPORT_SECONDS";
  private const int DefaultReportSeconds = 5;
  private static readonly string CfgAppId =
    Environment.GetEnvironmentVariable("DAPR_CFG_APP_ID")
    ?? throw new InvalidOperationException("Required environment variable 'DAPR_CFG_APP_ID' is not set");

  private static readonly string SourceVersion =
    Environment.GetEnvironmentVariable("VMS_SOURCE_VERSION")
    ?? typeof(NodeStateReporter).Assembly.GetName().Version?.ToString()
    ?? "47g";

  private ProtoState.OutboundStateSource.OutboundStateSourceClient? _client;
  private OutboundStoragePressure _lastPressure = OutboundStoragePressure.Normal;

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    if (!NodeConfigConsumerTracker.IsNodeProcess())
      return;
    var raw = Environment.GetEnvironmentVariable(ReportSecondsEnv);
    int seconds;
    if (string.IsNullOrWhiteSpace(raw))
      seconds = DefaultReportSeconds;
    else if (!int.TryParse(raw, out seconds) || seconds <= 0)
      throw new InvalidOperationException(
        $"Optional environment variable '{ReportSecondsEnv}' must be a positive integer");
    _client = new ProtoState.OutboundStateSource.OutboundStateSourceClient(
      DaprInvocation.CreateInvoker(CfgAppId));
    var interval = TimeSpan.FromSeconds(seconds);

    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await ReportAsync(stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Node state report pass failed; retrying");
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

  private async Task ReportAsync(CancellationToken ct)
  {
    string? serverId;
    try
    {
      serverId = await pairing.GetServerIdAsync(ct);
    }
    catch (OperationCanceledException)
    {
      throw;
    }
    catch (Exception)
    {
      return;
    }
    if (string.IsNullOrWhiteSpace(serverId))
      return;
    var source = _client!;
    var now = StateRules.ToTimestamp(time.GetUtcNow().UtcDateTime);

    var queue = await journal.GetStorageStatusAsync(ct);
    if (queue is not null)
    {
      var payload = JsonSerializer.SerializeToUtf8Bytes(new
      {
        used_bytes = queue.UsedBytes,
        limit_bytes = queue.LimitBytes,
        pressure = queue.Pressure switch
        {
          OutboundStoragePressure.Exhausted => "exhausted",
          OutboundStoragePressure.Warning => "warning",
          _ => "normal",
        },
      });
      await PublishAsync(source, new ProtoState.PublishStateRequest
      {
        Producer = "vmsfs",
        SourceId = serverId,
        Kind = StateKinds.QueueState,
        StateKey = StateKeys.QueueState("outbound"),
        SourceVersion = SourceVersion,
        SourceTime = now,
        Payload = ByteString.CopyFrom(payload),
        PayloadSha256 = JournalSha256.Hex(payload),
        PairServerId = serverId,
      }, ct);
      if (queue.Pressure != _lastPressure)
      {
        if (queue.Pressure >= OutboundStoragePressure.Warning)
          logger.LogWarning(
            "Outbound queue storage is at {Used}/{Limit} bytes ({Pressure}); optional telemetry and import wind down",
            queue.UsedBytes, queue.LimitBytes, queue.Pressure);
        _lastPressure = queue.Pressure;
      }
    }

    IReadOnlyList<Vms.Cfg.Storage> storages;
    try
    {
      storages = await storageList.GetAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Reading storage list for Node state report failed");
      return;
    }
    foreach (var storage in storages)
    {
      if (string.IsNullOrWhiteSpace(storage.StorageId) ||
          string.IsNullOrWhiteSpace(storage.RootPath))
        continue;
      if (!FreeSpaceProbe.TryGetSpace(storage.RootPath, out var available, out var total))
        continue;
      var payload = JsonSerializer.SerializeToUtf8Bytes(new
      {
        storage_id = storage.StorageId,
        available_bytes = available,
        total_bytes = total,
      });
      await PublishAsync(source, new ProtoState.PublishStateRequest
      {
        Producer = "vmsfs",
        SourceId = serverId,
        Kind = StateKinds.StorageSpace,
        StateKey = StateKeys.StorageSpace(storage.StorageId),
        SourceVersion = SourceVersion,
        SourceTime = now,
        Payload = ByteString.CopyFrom(payload),
        PayloadSha256 = JournalSha256.Hex(payload),
        PairServerId = serverId,
      }, ct);
    }
  }

  private async Task PublishAsync(
    ProtoState.OutboundStateSource.OutboundStateSourceClient client,
    ProtoState.PublishStateRequest request,
    CancellationToken ct)
  {
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeout.CancelAfter(TimeSpan.FromSeconds(5));
    var result = await client.PublishStateAsync(request, deadline: null, cancellationToken: timeout.Token);
    if (!result.Success)
    {
      logger.LogWarning(
        "Node state publish for kind '{Kind}' key '{Key}' was refused: {Detail}",
        request.Kind, request.StateKey, result.Detail);
    }
  }
}
