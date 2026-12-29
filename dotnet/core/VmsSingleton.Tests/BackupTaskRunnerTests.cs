using Microsoft.Extensions.Logging.Abstractions;
using VmsSingleton.Services;

namespace VmsSingleton.Tests;

public sealed class BackupTaskRunnerTests
{
  private const string CommandVar = "TAVMS_BACKUP_COMMAND";
  private const string RootVar = "TAVMS_INSTALL_ROOT";
  private const string InstallVar = "TAVMS_INSTALLATION_ID";
  private const string TargetPath = "/srv/treealarm/backups";

  private static async Task WithEnvAsync(
    Dictionary<string, string?> values, Func<Task> body)
  {
    var saved = values.Keys.ToDictionary(k => k, k => Environment.GetEnvironmentVariable(k), StringComparer.Ordinal);
    try
    {
      foreach (var (key, value) in values)
        Environment.SetEnvironmentVariable(key, value);
      await body();
    }
    finally
    {
      foreach (var (key, value) in saved)
        Environment.SetEnvironmentVariable(key, value);
    }
  }

  private static string WriteScript(string body)
  {
    var dir = Directory.CreateTempSubdirectory("tavms-backup-runner-").FullName;
    var path = Path.Combine(dir, "fake-ta-install");
    File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    return path;
  }

  [Fact]
  public async Task Executor_availability_distinguishes_unsupported_not_configured_ready_and_error()
  {
    var runner = new ProcessBackupTaskRunner(NullLogger<ProcessBackupTaskRunner>.Instance);
    await WithEnvAsync(new()
    {
      [CommandVar] = null, [RootVar] = null, [InstallVar] = null,
    }, () =>
    {
      Assert.Equal(BackupExecutorStates.Unsupported, runner.Describe().State);
      return Task.CompletedTask;
    });

    await WithEnvAsync(new()
    {
      [CommandVar] = "/usr/local/bin/ta-install", [RootVar] = null, [InstallVar] = "/install",
    }, () =>
    {
      var probe = runner.Describe();
      Assert.Equal(BackupExecutorStates.NotConfigured, probe.State);
      Assert.Contains(RootVar, probe.Detail);
      return Task.CompletedTask;
    });

    await WithEnvAsync(new()
    {
      [CommandVar] = "/nonexistent/ta-install", [RootVar] = "/install", [InstallVar] = "inst-1",
    }, () =>
    {
      Assert.Equal(BackupExecutorStates.Error, runner.Describe().State);
      return Task.CompletedTask;
    });

    var script = WriteScript("echo '{\"ok\":true}'");
    try
    {
      await WithEnvAsync(new()
      {
        [CommandVar] = script, [RootVar] = "/install", [InstallVar] = "inst-1",
      }, () =>
      {
        Assert.Equal(BackupExecutorStates.Ready, runner.Describe().State);
        return Task.CompletedTask;
      });
    }
    finally
    {
      Directory.Delete(Path.GetDirectoryName(script)!, true);
    }
  }

  [Fact]
  public async Task Verify_target_runs_the_local_task_and_reads_its_json_answer()
  {
    var runner = new ProcessBackupTaskRunner(NullLogger<ProcessBackupTaskRunner>.Instance);
    var okScript = WriteScript("""
      [ "$1" = "verify-target" ] || { echo "bad command" >&2; exit 2; }
      echo '{"ok":true,"error":""}'
      """);
    var failScript = WriteScript("echo '{\"ok\":false,\"error\":\"target is read-only\"}'\nexit 1");
    try
    {
      await WithEnvAsync(new()
      {
        [CommandVar] = okScript, [RootVar] = "/install", [InstallVar] = "inst-1",
      }, async () =>
      {
        var check = await runner.VerifyTargetAsync(TargetPath, default);
        Assert.True(check.Ok, check.Error);
      });

      await WithEnvAsync(new()
      {
        [CommandVar] = failScript, [RootVar] = "/install", [InstallVar] = "inst-1",
      }, async () =>
      {
        var check = await runner.VerifyTargetAsync(TargetPath, default);
        Assert.False(check.Ok);
        Assert.Equal("target is read-only", check.Error);
      });

      await WithEnvAsync(new()
      {
        [CommandVar] = null, [RootVar] = null, [InstallVar] = null,
      }, async () =>
      {
        var check = await runner.VerifyTargetAsync(TargetPath, default);
        Assert.False(check.Ok);
        Assert.Contains("backup task", check.Error);
      });
    }
    finally
    {
      Directory.Delete(Path.GetDirectoryName(okScript)!, true);
      Directory.Delete(Path.GetDirectoryName(failScript)!, true);
    }
  }
}
