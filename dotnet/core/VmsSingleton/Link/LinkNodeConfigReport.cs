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

/// <summary>The Node's local backup state as observed over the link (plan 47d §3).</summary>
public sealed record NodeBackupExecutionReport(
  bool Enabled,
  int PeriodDays,
  string TargetPath,
  string TargetVerifiedPath,
  DateTime? TargetVerifiedAt,
  string ExecutorState,
  string ExecutorDetail,
  string TargetState,
  string TargetDetail,
  string LastPeriodKey,
  string LastRunState,
  DateTime? LastRunAt,
  string LastBundlePath,
  string LastError,
  DateTime ObservedAt,
  bool Ready);

/// <summary>The Node's apply state, consumer confirmations and assignment stops as observed by the link transport.</summary>
public sealed record NodeConfigExecutionReport(
  string Status,
  string Detail,
  ulong AppliedGeneration,
  IReadOnlyList<NodeConfigConsumerConfirmation> Consumers,
  IReadOnlyList<LinkAssignmentStop> AssignmentStops)
{
  public IReadOnlyList<LinkDevicePurgeBarrier> DevicePurges { get; init; } = [];
  public NodeBackupExecutionReport? NodeBackup { get; init; }
  public DateTime? AppliedAt { get; init; }

  public NodeConfigExecutionState ToProto()
  {
    var state = new NodeConfigExecutionState
    {
      Status = Status,
      Detail = Detail,
      AppliedGeneration = AppliedGeneration,
    };
    if (AppliedAt is { } appliedAt)
      state.AppliedAt = Timestamp.FromDateTime(
        DateTime.SpecifyKind(appliedAt, DateTimeKind.Utc));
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
    if (NodeBackup is { } backup)
    {
      state.NodeBackup = new Vms.Link.NodeBackupExecutionState
      {
        Enabled = backup.Enabled,
        PeriodDays = backup.PeriodDays,
        TargetPath = backup.TargetPath,
        TargetVerifiedPath = backup.TargetVerifiedPath,
        ExecutorState = backup.ExecutorState,
        ExecutorDetail = backup.ExecutorDetail,
        TargetState = backup.TargetState,
        TargetDetail = backup.TargetDetail,
        LastPeriodKey = backup.LastPeriodKey,
        LastRunState = backup.LastRunState,
        LastBundlePath = backup.LastBundlePath,
        LastError = backup.LastError,
        ObservedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(backup.ObservedAt, DateTimeKind.Utc)),
        Ready = backup.Ready,
      };
      if (backup.TargetVerifiedAt is { } verifiedAt)
        state.NodeBackup.TargetVerifiedAt = Timestamp.FromDateTime(
          DateTime.SpecifyKind(verifiedAt, DateTimeKind.Utc));
      if (backup.LastRunAt is { } ranAt)
        state.NodeBackup.LastRunAt = Timestamp.FromDateTime(
          DateTime.SpecifyKind(ranAt, DateTimeKind.Utc));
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
        NodeBackup = state.NodeBackup is { } backup
          ? new NodeBackupExecutionReport(
            backup.Enabled, backup.PeriodDays, backup.TargetPath, backup.TargetVerifiedPath,
            backup.TargetVerifiedAt?.ToDateTime(), backup.ExecutorState, backup.ExecutorDetail,
            backup.TargetState, backup.TargetDetail, backup.LastPeriodKey, backup.LastRunState,
            backup.LastRunAt?.ToDateTime(), backup.LastBundlePath, backup.LastError,
            backup.ObservedAt?.ToDateTime() ?? DateTime.UtcNow, backup.Ready)
          : null,
        AppliedAt = state.AppliedAt?.ToDateTime(),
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
    var settings = await cfgClient.GetBackupSettingsAsync(new Empty(), cancellationToken: ct);
    var status = await cfgClient.GetBackupStatusAsync(new Empty(), cancellationToken: ct);
    var attempt = status.LastAttempt;
    var backup = new NodeBackupExecutionReport(
      settings.Enabled,
      settings.PeriodDays,
      settings.TargetPath,
      settings.TargetVerified ? settings.TargetPath : string.Empty,
      settings.TargetVerifiedAt?.ToDateTime(),
      settings.ExecutorState,
      settings.ExecutorDetail,
      settings.TargetState,
      settings.TargetDetail,
      attempt?.PeriodKey ?? string.Empty,
      attempt?.State ?? string.Empty,
      (attempt?.FinishedAt ?? attempt?.StartedAt)?.ToDateTime(),
      attempt?.BundlePath ?? string.Empty,
      attempt?.Error ?? string.Empty,
      DateTime.UtcNow,
      settings.Ready);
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
        NodeBackup = backup,
        AppliedAt = state.AppliedAt?.ToDateTime(),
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
    if (report.AppliedAt is { } appliedAt)
      request.AppliedAt = Timestamp.FromDateTime(
        DateTime.SpecifyKind(appliedAt, DateTimeKind.Utc));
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
    if (report.NodeBackup is { } backup)
    {
      var state = new Vms.Cfg.NodeBackupExecutionState
      {
        Enabled = backup.Enabled,
        PeriodDays = backup.PeriodDays,
        TargetPath = backup.TargetPath,
        TargetVerifiedPath = backup.TargetVerifiedPath,
        ExecutorState = backup.ExecutorState,
        ExecutorDetail = backup.ExecutorDetail,
        TargetState = backup.TargetState,
        TargetDetail = backup.TargetDetail,
        LastPeriodKey = backup.LastPeriodKey,
        LastRunState = backup.LastRunState,
        LastBundlePath = backup.LastBundlePath,
        LastError = backup.LastError,
        ObservedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(backup.ObservedAt, DateTimeKind.Utc)),
        Ready = backup.Ready,
      };
      if (backup.TargetVerifiedAt is { } verifiedAt)
        state.TargetVerifiedAt = Timestamp.FromDateTime(
          DateTime.SpecifyKind(verifiedAt, DateTimeKind.Utc));
      if (backup.LastRunAt is { } ranAt)
        state.LastRunAt = Timestamp.FromDateTime(DateTime.SpecifyKind(ranAt, DateTimeKind.Utc));
      var backupResponse = await cfgClient.ReportNodeBackupStatusAsync(
        new ReportNodeBackupStatusRequest { ServerId = serverId, State = state },
        cancellationToken: ct);
      if (!backupResponse.Success)
        throw new InvalidOperationException(
          $"Site VmsCfg refused the node backup report for '{serverId}': {backupResponse.Message}");
    }
  }
}
