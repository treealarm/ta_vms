using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Vms.Integration;
using VmsMap.Clients;
using VmsMap.Db;

namespace VmsMap.Domain.Control
{
  /// <summary>The command's answer, independent of the transport it arrived on.</summary>
  public sealed record DeviceCommandOutcome(
    bool Accepted, Struct? Result, string Error, string RequestId);

  /// <summary>
  /// Executes a command a device's manifest declares. Every refusal is decided here, on the
  /// server, before the adapter is reached: the device must exist and be enabled, the canonical
  /// node must exist (rights and the journal live on it), the caller needs `control` there, the
  /// descriptor must declare the command, and the route is resolved fresh for this call — an
  /// assignment that changed a moment ago must not be used from a cache.
  /// </summary>
  public sealed class DeviceCommandService(
    VmsMapDbContext db,
    IDeviceCatalog catalog,
    IRightsService rights,
    IAdapterCommandClient adapters,
    IDeviceCommandJournal journal,
    ILogger<DeviceCommandService> logger)
  {
    public const int DefaultTimeoutSeconds = 10;
    public const int MaxTimeoutSeconds = 300;

    public async Task<DeviceCommandOutcome> ExecuteAsync(
      string deviceId,
      string commandId,
      Struct? parameters,
      string requestId,
      CallerContext caller,
      CancellationToken ct)
    {
      if (string.IsNullOrWhiteSpace(deviceId))
        throw Invalid("device_id is required");
      if (string.IsNullOrWhiteSpace(commandId))
        throw Invalid("command_id is required");
      if (string.IsNullOrWhiteSpace(requestId))
        throw Invalid("request_id is required: a command without it cannot be retried safely");

      // The authoritative read: the summary cache may be a minute old, and a command must not run
      // on a device somebody has disabled or removed since.
      var device = await catalog.GetAsync(deviceId, ct)
        ?? throw new RpcException(new Status(
          StatusCode.NotFound, $"device '{deviceId}' is not known"));
      var summary = device.Summary;
      if (!summary.Enabled)
        throw Failed($"device '{deviceId}' is disabled");

      var node = await CanonicalNodeAsync(summary.Kind, deviceId, ct)
        ?? throw Failed($"device '{deviceId}' has no node on the map yet");

      var allowed = await rights.AllowedAsync([node], RightActions.Control, caller, ct);
      if (!allowed.Contains(node))
        throw new RpcException(new Status(
          StatusCode.PermissionDenied, $"no control right on device '{deviceId}'"));

      var kind = (await catalog.ListKindsAsync(ct)).FirstOrDefault(k =>
          string.Equals(k.Kind, summary.Kind, StringComparison.Ordinal)
          && string.Equals(k.Integration, summary.Integration, StringComparison.Ordinal))
        ?? throw Failed(
          $"kind '{summary.Kind}' of integration '{summary.Integration}' is no longer registered");
      var command = kind.Commands.FirstOrDefault(c =>
          string.Equals(c.Id, commandId, StringComparison.Ordinal))
        ?? throw Invalid($"command '{commandId}' is not declared by kind '{summary.Kind}'");

      var timeoutSeconds = TimeoutSeconds(command.TimeoutSeconds);
      var idempotent = command.Idempotent;

      var route = await catalog.ResolveRouteAsync(summary.Integration, deviceId, ct);
      if (route is null || string.IsNullOrEmpty(route.AppId) || !route.Available)
        throw Unavailable($"no live instance serves integration '{summary.Integration}'");

      var request = new ExecuteCommandRequest
      {
        Device = new DeviceRef
        {
          DeviceId = summary.Id,
          Kind = summary.Kind,
          Integration = summary.Integration,
          Generation = summary.Generation?.ToString() ?? string.Empty,
          ConfigRevision = summary.ConfigRevision,
        },
        CommandId = commandId,
        RequestId = requestId,
        TimeoutSeconds = (uint)timeoutSeconds,
      };
      if (parameters is not null)
        request.Params = parameters;

      var timeout = TimeSpan.FromSeconds(timeoutSeconds);
      DeviceCommandEntry Entry(
        string outcome, string? error, string? resultJson) => new(
        node, summary.Id, summary.Kind, commandId, outcome, requestId,
        caller.Username, error, resultJson,
        route.AppId, route.PlacementNode, (uint)timeoutSeconds);

      ExecuteCommandResponse response;
      try
      {
        response = await adapters.ExecuteAsync(
          route.AppId, request, timeout, ct, route.PlacementNode);
      }
      catch (RpcException ex) when (ex.StatusCode == StatusCode.DeadlineExceeded)
      {
        var outcome = idempotent ? "timeout" : "unknown";
        var error = idempotent
          ? Describe(ex)
          : $"command outcome is unknown after timeout; reconcile the device state before retrying: {Describe(ex)}";
        await JournalAsync(Entry(outcome, error, null), ct);
        throw new RpcException(new Status(
          StatusCode.DeadlineExceeded,
          idempotent
            ? $"command '{commandId}' did not answer within {timeoutSeconds} s"
            : $"command '{commandId}' did not answer within {timeoutSeconds} s; outcome unknown — reconcile state"));
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        // The caller stopped waiting; it does not undo anything the adapter already did.
        var outcome = idempotent ? "cancelled" : "unknown";
        var error = idempotent
          ? "command cancelled by caller"
          : "command cancelled by caller after dispatch; outcome may be unknown — reconcile state";
        using var journalBudget = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await JournalAsync(Entry(outcome, error, null), journalBudget.Token);
        throw new RpcException(new Status(StatusCode.Cancelled, error));
      }
      catch (RpcException ex)
      {
        if (ct.IsCancellationRequested)
          throw;

        var outcome = idempotent ? "error" : "unknown";
        var error = idempotent
          ? Describe(ex)
          : $"command outcome is unknown; reconcile the device state before retrying: {Describe(ex)}";
        await JournalAsync(Entry(outcome, error, null), ct);
        throw Unavailable(error);
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        var outcome = idempotent ? "error" : "unknown";
        var error = idempotent
          ? ex.Message
          : $"command outcome is unknown; reconcile the device state before retrying: {ex.Message}";
        await JournalAsync(Entry(outcome, error, null), ct);
        throw Unavailable(error);
      }

      await JournalAsync(Entry(
        response.Accepted ? "accepted" : "rejected",
        response.Error,
        response.Result is null ? null : JsonFormatter.Default.Format(response.Result)), ct);

      return new DeviceCommandOutcome(
        response.Accepted,
        response.Accepted ? response.Result : null,
        response.Error,
        requestId);
    }

    private async Task<string?> CanonicalNodeAsync(
      string kind, string deviceId, CancellationToken ct)
    {
      var node = await db.DeviceNodes.AsNoTracking()
        .Where(row => row.source_kind == kind
                      && row.source_id == deviceId
                      && row.part_kind == DeviceObjectId.DevicePart)
        .Select(row => row.object_id)
        .FirstOrDefaultAsync(ct);

      return node == Guid.Empty ? null : Utils.ConvertGuidToObjectId(node);
    }

    private static int TimeoutSeconds(uint declared) => declared == 0
      ? DefaultTimeoutSeconds
      : (int)Math.Min(declared, MaxTimeoutSeconds);

    private static RpcException Invalid(string message) =>
      new(new Status(StatusCode.InvalidArgument, message));

    private static RpcException Failed(string message) =>
      new(new Status(StatusCode.FailedPrecondition, message));

    private static RpcException Unavailable(string message) =>
      new(new Status(StatusCode.Unavailable, message));

    private static string Describe(RpcException ex) =>
      string.IsNullOrEmpty(ex.Status.Detail) ? ex.StatusCode.ToString() : ex.Status.Detail;

    private async Task JournalAsync(DeviceCommandEntry entry, CancellationToken ct)
    {
      try
      {
        await journal.WriteAsync(entry, ct);
      }
      catch (Exception ex)
      {
        // A finished command is not turned into an error by a failed journal write.
        logger.LogWarning(
          ex, "Could not journal {Outcome} of command '{CommandId}' on device '{DeviceId}'",
          entry.Outcome, entry.CommandId, entry.DeviceId);
      }
    }
  }
}
