using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Vms.Cfg;
using Vms.Singleton;
using VmsSingleton.Services;

namespace VmsSingleton;

public class SingletonServiceImpl(EntityStateRegistry entityStateRegistry, IServiceProvider services)
  : SingletonService.SingletonServiceBase
{
  public override Task<ListEntityStatesResponse> ListEntityStates(Empty request, ServerCallContext context)
  {
    var response = new ListEntityStatesResponse();
    foreach (var (key, entry) in entityStateRegistry.GetAll())
    {
      response.Entities.Add(new EntityState
      {
        Service = key.Service,
        EntityType = key.EntityType,
        EntityId = key.EntityId,
        StateJson = entry.StateJson,
        LastSeen = Timestamp.FromDateTime(DateTime.SpecifyKind(entry.LastSeenUtc, DateTimeKind.Utc)),
        Stale = entry.Stale,
      });
    }
    return Task.FromResult(response);
  }

  public override Task<BackupExecutorStatus> GetBackupExecutorStatus(
    Empty request, ServerCallContext context)
  {
    var checkedAt = Timestamp.FromDateTime(DateTime.UtcNow);
    var runner = services.GetService(typeof(IBackupTaskRunner)) as IBackupTaskRunner;
    if (runner is null)
      return Task.FromResult(new BackupExecutorStatus
      {
        State = BackupExecutorStates.Unsupported,
        Detail = "the backup executor exists only on the Site host",
        TargetState = BackupExecutorStates.TargetNotConfigured,
        CheckedAt = checkedAt,
      });
    var probe = runner.Describe();
    return Task.FromResult(new BackupExecutorStatus
    {
      State = probe.State,
      Detail = probe.Detail,
      TargetState = BackupExecutorStates.TargetNotConfigured,
      CheckedAt = checkedAt,
    });
  }

  public override async Task<BackupExecutorStatus> VerifyBackupTarget(
    VerifyBackupTargetRequest request, ServerCallContext context)
  {
    var targetPath = (request.TargetPath ?? string.Empty).Trim();
    var checkedAt = DateTime.UtcNow;
    var runner = services.GetService(typeof(IBackupTaskRunner)) as IBackupTaskRunner;
    string state;
    string detail;
    string targetState;
    string targetDetail;
    if (runner is null)
    {
      state = BackupExecutorStates.Unsupported;
      detail = "the backup executor exists only on the Site host";
      targetState = BackupExecutorStates.TargetUnverified;
      targetDetail = detail;
    }
    else
    {
      var probe = runner.Describe();
      state = probe.State;
      detail = probe.Detail;
      if (probe.State != BackupExecutorStates.Ready)
      {
        targetState = BackupExecutorStates.TargetUnverified;
        targetDetail = probe.Detail;
      }
      else if (targetPath.Length == 0)
      {
        targetState = BackupExecutorStates.TargetNotConfigured;
        targetDetail = "";
      }
      else
      {
        BackupTargetCheck check;
        try
        {
          check = await runner.VerifyTargetAsync(targetPath, context.CancellationToken);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          check = new BackupTargetCheck(false, ex.Message);
        }
        targetState = check.Ok ? BackupExecutorStates.TargetVerified : BackupExecutorStates.TargetError;
        targetDetail = check.Error;
      }
    }

    var control = services.GetService(typeof(IBackupControl)) as IBackupControl;
    if (control is not null && targetPath.Length > 0)
    {
      try
      {
        await control.ReportExecutorAsync(new BackupExecutorReport
        {
          State = state,
          Detail = detail,
          TargetPath = targetPath,
          TargetState = targetState,
          TargetDetail = targetDetail,
          CheckedAt = Timestamp.FromDateTime(checkedAt),
        }, CancellationToken.None);
      }
      catch (Exception ex)
      {
        var logger = services.GetService(typeof(ILoggerFactory)) as ILoggerFactory;
        logger?.CreateLogger("BackupExecutor").LogWarning(
          ex, "Reporting the target verification to VmsCfg failed");
      }
    }

    return new BackupExecutorStatus
    {
      State = state,
      Detail = detail,
      TargetPath = targetPath,
      TargetState = targetState,
      TargetDetail = targetDetail,
      CheckedAt = Timestamp.FromDateTime(checkedAt),
    };
  }
}
