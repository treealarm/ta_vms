using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace VmsCfg;

/// <summary>One administrator-defined adapter instance placed on this Node.</summary>
public sealed record NodeConfigProcessInstance(
  [property: JsonPropertyName("integrationId")] string IntegrationId,
  [property: JsonPropertyName("appId")] string AppId,
  [property: JsonPropertyName("desiredState")] string DesiredState);

/// <summary>
/// The verified process assignment a Node's installer reads when it applies integration
/// instances. It names only definitions, placed integration ids and desired states: executable
/// paths, commands, images and adapter configuration never travel here, so the installer keeps
/// choosing what to run from its own trusted adapter registry.
/// </summary>
public sealed record NodeConfigProcessAssignment(
  [property: JsonPropertyName("formatVersion")] int FormatVersion,
  [property: JsonPropertyName("serverId")] string ServerId,
  [property: JsonPropertyName("generation")] long Generation,
  [property: JsonPropertyName("sha256")] string Sha256,
  [property: JsonPropertyName("instances")] IReadOnlyList<NodeConfigProcessInstance> Instances);

/// <summary>
/// Writes the protected local export of the Node's verified process assignment for
/// <c>instances apply</c>. The file is derived from the active verified configuration copy and
/// the declarative instances materialized from it, never from an unverified artifact: an
/// unprovisioned or corrupt Node has no export, so the installer refuses instead of applying a
/// stale or empty assignment. The export lives in the data directory under an owner-only
/// subdirectory and is written atomically with owner-only permissions on Unix.
/// </summary>
public sealed class NodeConfigProcessExporter(
  IDbContextFactory<VmsCfgDbContext> dbFactory,
  string filePath,
  ILogger<NodeConfigProcessExporter> logger)
{
  public const int FormatVersion = 1;
  public const string DirectoryName = "node-config";
  public const string FileName = "process-assignment.json";

  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    WriteIndented = true,
  };

  // Apply's after-commit refresh and an inspection RPC can arrive concurrently; serializing the
  // read-and-write pair keeps an older snapshot from overwriting a newer export.
  private readonly SemaphoreSlim _gate = new(1, 1);

  public string FilePath => filePath;

  /// <summary>The canonical export path beneath a Node's data directory.</summary>
  public static string PathForDataDirectory(string dataDirectory) =>
    Path.Combine(Path.GetFullPath(dataDirectory), DirectoryName, FileName);

  /// <summary>
  /// Reconciles the export with the verified local state. A Node without an applied, intact
  /// active copy removes the export rather than leaving an older assignment behind.
  /// </summary>
  public async Task SyncAsync(CancellationToken ct)
  {
    await _gate.WaitAsync(ct);
    try
    {
      NodeConfigProcessAssignment? assignment;
      try
      {
        assignment = await ReadVerifiedAssignmentAsync(ct);
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        logger.LogError(ex, "Could not read the applied node configuration for the local process export");
        return;
      }

      if (assignment is null)
      {
        DeleteExport();
        return;
      }

      var bytes = JsonSerializer.SerializeToUtf8Bytes(assignment, JsonOptions);
      var content = new byte[bytes.Length + 1];
      Array.Copy(bytes, content, bytes.Length);
      content[^1] = (byte)'\n';

      try
      {
        WriteExport(content);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        logger.LogError(
          ex, "Could not write the protected node process assignment export '{FilePath}'", filePath);
      }
    }
    finally
    {
      _gate.Release();
    }
  }

  private async Task<NodeConfigProcessAssignment?> ReadVerifiedAssignmentAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    // The state row, active copy and materialized instances change together in one transaction;
    // a consistent snapshot keeps the exported generation and instance list from different
    // generations.
    await using var tx = await db.Database.BeginTransactionAsync(
      System.Data.IsolationLevel.RepeatableRead, ct);
    var state = await db.NodeConfigStates.AsNoTracking()
      .SingleOrDefaultAsync(s => s.Id == 1, ct);
    if (state is null
        || state.Status != NodeConfigApplyStatuses.Applied
        || string.IsNullOrWhiteSpace(state.ActiveServerId)
        || state.ActiveGeneration is not { } generation
        || generation < 0
        || string.IsNullOrWhiteSpace(state.ActiveSha256))
    {
      await tx.RollbackAsync(ct);
      return null;
    }

    var copy = await db.NodeConfigCopies.AsNoTracking().SingleOrDefaultAsync(
      c => c.ServerId == state.ActiveServerId && c.Generation == generation, ct);
    if (copy is null ||
        !string.Equals(copy.Sha256, state.ActiveSha256, StringComparison.Ordinal))
    {
      await tx.RollbackAsync(ct);
      return null;
    }

    var serverId = state.ActiveServerId;
    var instances = await (
      from i in db.IntegrationInstances.AsNoTracking()
      join p in db.IntegrationInstancePlacements.AsNoTracking() on i.AppId equals p.AppId
      where p.DeploymentNode == serverId && i.ManagedBy == DbIntegrationInstance.ManagedDefined
      orderby i.AppId
      select new NodeConfigProcessInstance(i.IntegrationId, i.AppId, i.DesiredState)).ToListAsync(ct);
    await tx.CommitAsync(ct);

    return new NodeConfigProcessAssignment(
      FormatVersion, serverId, generation, state.ActiveSha256, instances);
  }

  private void WriteExport(byte[] content)
  {
    var directory = Path.GetDirectoryName(filePath) ?? ".";
    Directory.CreateDirectory(directory);
    if (!OperatingSystem.IsWindows())
      File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

    if (File.Exists(filePath))
    {
      try
      {
        var info = new FileInfo(filePath);
        if (info.LinkTarget is null && info.Length == content.LongLength)
        {
          var existing = File.ReadAllBytes(filePath);
          if (existing.AsSpan().SequenceEqual(content))
          {
            EnsureFileProtected();
            return;
          }
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        // Fall through to an atomic replacement of the export.
      }
    }

    var temporary = Path.Combine(
      directory, $".{FileName}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
    try
    {
      using (var stream = new FileStream(
               temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      {
        stream.Write(content);
        stream.Flush(flushToDisk: true);
      }
      if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
      File.Move(temporary, filePath, overwrite: true);
      if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
    finally
    {
      try
      {
        if (File.Exists(temporary)) File.Delete(temporary);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        logger.LogWarning(ex, "Could not remove temporary node process export '{Path}'", temporary);
      }
    }
  }

  private void EnsureFileProtected()
  {
    if (OperatingSystem.IsWindows()) return;
    var desired = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    if (File.GetUnixFileMode(filePath) != desired)
      File.SetUnixFileMode(filePath, desired);
  }

  private void DeleteExport()
  {
    if (!File.Exists(filePath)) return;
    try
    {
      File.Delete(filePath);
      logger.LogInformation(
        "Removed node process assignment export '{FilePath}': no verified applied configuration", filePath);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      logger.LogError(ex, "Could not remove node process assignment export '{FilePath}'", filePath);
    }
  }
}
