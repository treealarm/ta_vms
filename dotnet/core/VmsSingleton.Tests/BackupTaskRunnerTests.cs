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

  private const string RecoveryKeyFileName = "backup-recovery.key";
  private const string RecoveryKeyVariable = "TAVMS_BACKUP_RECOVERY_KEY_FILE";
  private const string PrivateTmpVariable = "TAVMS_BACKUP_PRIVATE_TMP";
  private const string InstallationId = "pc-1";
  private const string Slot = "ta1";

  private static string? FindTaInstallDll()
  {
    var fromEnv = Environment.GetEnvironmentVariable("TAVMS_TA_INSTALL_DLL");
    if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv)) return fromEnv;
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
    {
      var sibling = Path.Combine(dir.FullName, "ta_install");
      if (!Directory.Exists(sibling)) continue;
      foreach (var configuration in new[] { "Debug", "Release" })
      {
        var candidate = Path.Combine(sibling, "tools", "TaVms.Install", "bin", configuration,
          "net10.0", "ta-install.dll");
        if (File.Exists(candidate)) return candidate;
      }
    }
    return null;
  }

  private static string CreateMinimalSiteRoot()
  {
    var root = Directory.CreateTempSubdirectory("tavms-real-cli-").FullName;
    var installationDir = Path.Combine(root, "installations", InstallationId);
    Directory.CreateDirectory(installationDir);
    File.WriteAllText(Path.Combine(installationDir, "manifest.json"), $$"""
      {
        "formatVersion": 1,
        "installationId": "{{InstallationId}}",
        "resources": { "ports": { "postgres": 55432 } },
        "instances": [
          {
            "role": "site",
            "slot": "{{Slot}}",
            "resources": {
              "databases": { "cfg": "ta_cfg_ta1" },
              "databaseRoles": { "cfg": "tavms_ta1_cfg" },
              "secretRefs": {
                "BACKUP_RECOVERY_KEY": "instances/{{Slot}}/secrets/{{RecoveryKeyFileName}}",
                "POSTGRES_CFG_PASSWORD": "instances/{{Slot}}/secrets/db-cfg.password"
              }
            }
          }
        ]
      }
      """);
    var secrets = Path.Combine(root, "instances", Slot, "secrets");
    Directory.CreateDirectory(secrets);
    File.WriteAllText(Path.Combine(secrets, RecoveryKeyFileName),
      Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)) + "\n");
    File.WriteAllText(Path.Combine(secrets, "db-cfg.password"),
      Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant() + "\n");
    Directory.CreateDirectory(Path.Combine(root, "backups"));
    return root;
  }

  private static string WriteScript(string body)
  {
    var dir = Directory.CreateTempSubdirectory("tavms-backup-runner-").FullName;
    var path = Path.Combine(dir, "fake-ta-install");
    File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
    if (!OperatingSystem.IsWindows())
      File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    return path;
  }

  [Fact]
  public async Task Executor_availability_distinguishes_unsupported_not_configured_ready_and_error()
  {
    if (OperatingSystem.IsWindows()) return; // the fake command is a POSIX shell script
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
    if (OperatingSystem.IsWindows()) return; // the fake command is a POSIX shell script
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

  [Fact]
  public async Task Run_reports_a_failed_tasks_json_reason_instead_of_the_raw_output()
  {
    if (OperatingSystem.IsWindows()) return; // the fake command is a POSIX shell script
    var failing = WriteScript("""
      echo '{"ok":false,"bundlePath":"","error":"backup target is read-only"}'
      exit 1
      """);
    try
    {
      var runner = new ProcessBackupTaskRunner(NullLogger<ProcessBackupTaskRunner>.Instance);
      await WithEnvAsync(new()
      {
        [CommandVar] = failing, [RootVar] = "/install", [InstallVar] = InstallationId,
      }, async () =>
      {
        var result = await runner.RunAsync(TargetPath, "p1", "55555555-5555-5555-5555-555555555555", 7,
          TimeSpan.FromSeconds(10), default);
        Assert.False(result.Success);
        Assert.Equal("", result.BundlePath);
        Assert.Equal("backup target is read-only", result.Error);
      });
    }
    finally
    {
      Directory.Delete(Path.GetDirectoryName(failing)!, true);
    }
  }

  [Fact]
  public async Task Run_passes_attempt_and_barrier_version_to_the_local_task()
  {
    if (OperatingSystem.IsWindows()) return; // the fake command is a POSIX shell script
    var scriptDir = Directory.CreateTempSubdirectory("tavms-backup-runner-").FullName;
    var argsPath = Path.Combine(scriptDir, "args.txt");
    var script = Path.Combine(scriptDir, "fake-ta-install");
    File.WriteAllText(script,
      "#!/bin/sh\nprintf '%s\\n' \"$@\" > '" + argsPath + "'\necho '{\"ok\":true,\"bundlePath\":\"/srv/treealarm/backups/b.tvmb\"}'\n");
    if (!OperatingSystem.IsWindows())
      File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    const string Attempt = "66666666-6666-6666-6666-666666666666";
    try
    {
      var runner = new ProcessBackupTaskRunner(NullLogger<ProcessBackupTaskRunner>.Instance);
      await WithEnvAsync(new()
      {
        [CommandVar] = script, [RootVar] = "/install", [InstallVar] = InstallationId,
      }, async () =>
      {
        var result = await runner.RunAsync(TargetPath, "p1", Attempt, 9, TimeSpan.FromSeconds(10), default);
        Assert.True(result.Success, result.Error);
      });
      var args = File.ReadAllLines(argsPath);
      Assert.Equal([
        "backup", "--root", "/install", "--installation", InstallationId, "--target", TargetPath,
        "--period", "p1", "--attempt", Attempt, "--barrier-version", "9",
      ], args);
    }
    finally
    {
      Directory.Delete(scriptDir, true);
    }
  }

  [Fact]
  public async Task Real_cli_task_runner_verifies_a_target_and_reports_a_missing_key_without_an_env_delegate()
  {
    var dll = FindTaInstallDll();
    if (dll is null) return; // the sibling ta_install checkout is not present in this test run
    var root = CreateMinimalSiteRoot();
    var target = Path.Combine(root, "backups");
    try
    {
      var runner = new ProcessBackupTaskRunner(NullLogger<ProcessBackupTaskRunner>.Instance);
      await WithEnvAsync(new()
      {
        [CommandVar] = dll,
        [RootVar] = root,
        [InstallVar] = InstallationId,
        [RecoveryKeyVariable] = null,
        [PrivateTmpVariable] = null,
      }, async () =>
      {
        Assert.Equal(BackupExecutorStates.Ready, runner.Describe().State);
        var ok = await runner.VerifyTargetAsync(target, default);
        Assert.True(ok.Ok, ok.Error);

        File.Delete(Path.Combine(root, "instances", Slot, "secrets", RecoveryKeyFileName));
        var missing = await runner.VerifyTargetAsync(target, default);
        Assert.False(missing.Ok);
        Assert.Contains("recovery key", missing.Error);
        Assert.DoesNotContain("Object reference", missing.Error);
      });
    }
    finally
    {
      Directory.Delete(root, true);
    }
  }

}
