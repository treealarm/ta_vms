using Google.Protobuf.WellKnownTypes;
using Vms.Cfg;
using Vms.Link;

namespace VmsSingleton.Link;

/// <summary>One consumer's confirmation carried in the Node's link heartbeat.</summary>
public sealed record NodeConfigConsumerConfirmation(string ConsumerId, ulong Generation, string Error);

public sealed record LinkAssignmentExecutorStop(
  string ExecutorId, string Error, DateTime? UpdatedAt);

public sealed record LinkAssignmentStop(
  string MoveId,
  string CameraId,
  ulong AssignmentRevision,
  string ServerId,
  bool Complete,
  IReadOnlyList<string> RequiredExecutors,
  IReadOnlyList<LinkAssignmentExecutorStop> Executors);

public sealed record LinkDevicePurgeExecutorStop(
  string ExecutorId, string Error, DateTime? UpdatedAt);

public sealed record LinkDevicePurgeBarrier(
  string DeviceId,
  string Kind,
  string ServerId,
  string DeviceGeneration,
  ulong AssignmentRevision,
  IReadOnlyList<string> RequiredExecutors,
  IReadOnlyList<LinkDevicePurgeExecutorStop> Executors);

/// <summary>The Node's apply state, consumer confirmations and assignment stops as observed by the link transport.</summary>
public sealed record NodeConfigExecutionReport(
  string Status,
  string Detail,
  ulong AppliedGeneration,
  IReadOnlyList<NodeConfigConsumerConfirmation> Consumers,
  IReadOnlyList<LinkAssignmentStop> AssignmentStops)
{
  public IReadOnlyList<LinkDevicePurgeBarrier> DevicePurges { get; init; } = [];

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
    foreach (var stop in AssignmentStops)
    {
      var proto = new LinkCameraAssignmentStopState
      {
        MoveId = stop.MoveId,
        CameraId = stop.CameraId,
        AssignmentRevision = stop.AssignmentRevision,
        ServerId = stop.ServerId,
        Complete = stop.Complete,
      };
      proto.RequiredExecutors.AddRange(stop.RequiredExecutors);
      foreach (var executor in stop.Executors)
      {
        var executorProto = new LinkCameraAssignmentExecutorStopState
        {
          ExecutorId = executor.ExecutorId,
          Error = executor.Error,
        };
        if (executor.UpdatedAt is { } updated)
          executorProto.UpdatedAt = Timestamp.FromDateTime(
            DateTime.SpecifyKind(updated, DateTimeKind.Utc));
        proto.Executors.Add(executorProto);
      }
      state.AssignmentStops.Add(proto);
    }
    foreach (var purge in DevicePurges)
    {
      var proto = new LinkDevicePurgeBarrierState
      {
        DeviceId = purge.DeviceId,
        Kind = purge.Kind,
        ServerId = purge.ServerId,
        DeviceGeneration = purge.DeviceGeneration,
        AssignmentRevision = purge.AssignmentRevision,
      };
      proto.RequiredExecutors.AddRange(purge.RequiredExecutors);
      foreach (var executor in purge.Executors)
      {
        var executorProto = new LinkDevicePurgeExecutorStopState
        {
          ExecutorId = executor.ExecutorId,
          Error = executor.Error,
        };
        if (executor.UpdatedAt is { } updated)
          executorProto.UpdatedAt = Timestamp.FromDateTime(
            DateTime.SpecifyKind(updated, DateTimeKind.Utc));
        proto.Executors.Add(executorProto);
      }
      state.DevicePurges.Add(proto);
    }
    return state;
  }

  public static NodeConfigExecutionReport FromProto(NodeConfigExecutionState state) =>
    new(state.Status, state.Detail, state.AppliedGeneration,
      state.Consumers
        .Select(c => new NodeConfigConsumerConfirmation(c.ConsumerId, c.Generation, c.Error))
        .ToList(),
      state.AssignmentStops
        .Select(s => new LinkAssignmentStop(
          s.MoveId, s.CameraId, s.AssignmentRevision, s.ServerId, s.Complete,
          s.RequiredExecutors.ToList(),
          s.Executors.Select(e => new LinkAssignmentExecutorStop(
            e.ExecutorId, e.Error, e.UpdatedAt?.ToDateTime())).ToList()))
        .ToList())
      {
        DevicePurges = state.DevicePurges
          .Select(p => new LinkDevicePurgeBarrier(
            p.DeviceId, p.Kind, p.ServerId, p.DeviceGeneration, p.AssignmentRevision,
            p.RequiredExecutors.ToList(),
            p.Executors.Select(e => new LinkDevicePurgeExecutorStop(
              e.ExecutorId, e.Error, e.UpdatedAt?.ToDateTime())).ToList()))
          .ToList(),
      };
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
        .ToList(),
      state.AssignmentStops
        .Select(s => new LinkAssignmentStop(
          s.MoveId, s.CameraId, s.AssignmentRevision, s.ServerId, s.Complete,
          s.RequiredExecutors.ToList(),
          s.Executors.Select(e => new LinkAssignmentExecutorStop(
            e.ExecutorId, e.Error, e.UpdatedAt?.ToDateTime())).ToList()))
        .ToList())
      {
        DevicePurges = state.DevicePurges
          .Select(p => new LinkDevicePurgeBarrier(
            p.DeviceId, p.Kind, p.ServerId, p.DeviceGeneration, p.AssignmentRevision,
            p.RequiredExecutors.ToList(),
            p.Executors.Select(e => new LinkDevicePurgeExecutorStop(
              e.ExecutorId, e.Error, e.UpdatedAt?.ToDateTime())).ToList()))
          .ToList(),
      };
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
    foreach (var stop in report.AssignmentStops)
    {
      var proto = new Vms.Cfg.CameraAssignmentStopState
      {
        MoveId = stop.MoveId,
        CameraId = stop.CameraId,
        AssignmentRevision = stop.AssignmentRevision,
        ServerId = stop.ServerId,
        Complete = stop.Complete,
      };
      proto.RequiredExecutors.AddRange(stop.RequiredExecutors);
      foreach (var executor in stop.Executors)
      {
        var executorProto = new Vms.Cfg.CameraAssignmentExecutorStopState
        {
          ExecutorId = executor.ExecutorId,
          Error = executor.Error,
        };
        if (executor.UpdatedAt is { } updated)
          executorProto.UpdatedAt = Timestamp.FromDateTime(
            DateTime.SpecifyKind(updated, DateTimeKind.Utc));
        proto.Executors.Add(executorProto);
      }
      request.AssignmentStops.Add(proto);
    }
    foreach (var purge in report.DevicePurges)
    {
      var proto = new Vms.Cfg.DevicePurgeBarrierState
      {
        DeviceId = purge.DeviceId,
        Kind = purge.Kind,
        ServerId = purge.ServerId,
        DeviceGeneration = purge.DeviceGeneration,
        AssignmentRevision = purge.AssignmentRevision,
      };
      proto.RequiredExecutors.AddRange(purge.RequiredExecutors);
      foreach (var executor in purge.Executors)
      {
        var executorProto = new Vms.Cfg.DevicePurgeExecutorStopState
        {
          ExecutorId = executor.ExecutorId,
          Error = executor.Error,
        };
        if (executor.UpdatedAt is { } updated)
          executorProto.UpdatedAt = Timestamp.FromDateTime(
            DateTime.SpecifyKind(updated, DateTimeKind.Utc));
        proto.Executors.Add(executorProto);
      }
      request.DevicePurges.Add(proto);
    }
    var response = await cfgClient.ReportNodeConfigStatusAsync(request, cancellationToken: ct);
    if (!response.Success)
      throw new InvalidOperationException(
        $"Site VmsCfg refused the node configuration report for '{serverId}': {response.Message}");
  }
}
