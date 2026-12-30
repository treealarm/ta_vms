using Google.Protobuf.WellKnownTypes;
using Vms.Cfg;
using Vms.Link;

namespace VmsSingleton.Link;

/// <summary>One consumer's confirmation carried in the Node's link heartbeat.</summary>
public sealed record NodeConfigConsumerConfirmation(string ConsumerId, ulong Generation, string Error);

/// <summary>The Node's apply state and consumer confirmations as observed by the link transport.</summary>
public sealed record NodeConfigExecutionReport(
  string Status,
  string Detail,
  ulong AppliedGeneration,
  IReadOnlyList<NodeConfigConsumerConfirmation> Consumers)
{
  public NodeConfigExecutionState ToProto()
  {
    var state = new NodeConfigExecutionState
    {
      Status = Status,
      Detail = Detail,
      AppliedGeneration = AppliedGeneration,
    };
    foreach (var consumer in Consumers)
    {
      state.Consumers.Add(new NodeConfigConsumerState
      {
        ConsumerId = consumer.ConsumerId,
        Generation = consumer.Generation,
        Error = consumer.Error,
      });
    }
    return state;
  }

  public static NodeConfigExecutionReport FromProto(NodeConfigExecutionState state) =>
    new(state.Status, state.Detail, state.AppliedGeneration,
      state.Consumers
        .Select(c => new NodeConfigConsumerConfirmation(c.ConsumerId, c.Generation, c.Error))
        .ToList());
}

/// <summary>Node side: reads the local VmsCfg's applied state for the heartbeat.</summary>
public interface ILinkNodeConfigReportSource
{
  Task<NodeConfigExecutionReport?> GetAsync(string serverId, CancellationToken ct);
}

public sealed class CfgLinkNodeConfigReportSource(CfgService.CfgServiceClient cfgClient)
  : ILinkNodeConfigReportSource
{
  public async Task<NodeConfigExecutionReport?> GetAsync(string serverId, CancellationToken ct)
  {
    var state = await cfgClient.GetNodeConfigApplyStateAsync(new Empty(), cancellationToken: ct);
    return new NodeConfigExecutionReport(
      state.Status,
      state.Detail,
      state.Generation,
      state.Consumers
        .Select(c => new NodeConfigConsumerConfirmation(c.ConsumerId, c.Generation, c.Error))
        .ToList());
  }
}

/// <summary>Site side: persists the heartbeat observation in the Site's VmsCfg for the UI.</summary>
public interface ILinkNodeConfigReportSink
{
  Task ReportAsync(string serverId, NodeConfigExecutionReport report, CancellationToken ct);
}

public sealed class CfgLinkNodeConfigReportSink(CfgService.CfgServiceClient cfgClient)
  : ILinkNodeConfigReportSink
{
  public async Task ReportAsync(
    string serverId, NodeConfigExecutionReport report, CancellationToken ct)
  {
    var request = new ReportNodeConfigStatusRequest
    {
      ServerId = serverId,
      Status = report.Status,
      Detail = report.Detail,
      AppliedGeneration = report.AppliedGeneration,
    };
    foreach (var consumer in report.Consumers)
    {
      request.Consumers.Add(new NodeConfigConsumerStatus
      {
        ConsumerId = consumer.ConsumerId,
        Generation = consumer.Generation,
        Error = consumer.Error,
      });
    }
    var response = await cfgClient.ReportNodeConfigStatusAsync(request, cancellationToken: ct);
    if (!response.Success)
      throw new InvalidOperationException(
        $"Site VmsCfg refused the node configuration report for '{serverId}': {response.Message}");
  }
}
