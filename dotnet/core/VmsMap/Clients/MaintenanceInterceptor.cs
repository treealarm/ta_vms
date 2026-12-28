using Dapr.Client;
using Grpc.Core;
using Grpc.Core.Interceptors;

namespace VmsMap.Clients;

/// <summary>
/// Reads the Site backup maintenance key VmsCfg publishes ("token:expiresAtUnixMs"). While it is
/// active and unexpired, mutating map RPCs are refused so a backup export sees a quiescent
/// ta_map, while reads continue.
/// </summary>
public sealed class MaintenanceStateReader(DaprClient dapr, string stateStoreName, ILogger<MaintenanceStateReader> logger)
{
  public const string StateKey = "maintenance-mode";
  private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(1);
  private readonly SemaphoreSlim _gate = new(1, 1);
  private bool _active;
  private DateTime _checkedAtUtc = DateTime.MinValue;
  private DateTime _expiresAtUtc = DateTime.MinValue;

  public async Task<bool> IsMaintenanceActiveAsync(CancellationToken ct)
  {
    if (DateTime.UtcNow - _checkedAtUtc < CacheTtl)
      return _active && DateTime.UtcNow < _expiresAtUtc;
    if (!await _gate.WaitAsync(0, ct))
      return _active && DateTime.UtcNow < _expiresAtUtc;
    try
    {
      if (DateTime.UtcNow - _checkedAtUtc < CacheTtl)
        return _active && DateTime.UtcNow < _expiresAtUtc;
      string? raw = null;
      try
      {
        raw = await dapr.GetStateAsync<string>(stateStoreName, StateKey, cancellationToken: ct);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        // Fail open for a state-store hiccup: the pause is a bounded backup window, and the
        // admin sees the backup fail rather than the whole map freezing on a transient error.
        logger.LogWarning(ex, "Reading the maintenance state key failed; treating maintenance as inactive");
      }
      var now = DateTime.UtcNow;
      _active = false;
      _expiresAtUtc = DateTime.MinValue;
      if (!string.IsNullOrWhiteSpace(raw))
      {
        var sep = raw.LastIndexOf(':');
        if (sep > 0 && long.TryParse(raw[(sep + 1)..], out var ms))
        {
          var expires = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
          _active = expires > now;
          _expiresAtUtc = expires;
        }
      }
      _checkedAtUtc = now;
      return _active;
    }
    finally
    {
      _gate.Release();
    }
  }
}

public sealed class MaintenanceInterceptor(MaintenanceStateReader state) : Interceptor
{
  private static string MethodName(string method) => method[(method.LastIndexOf('/') + 1)..];

  private static bool IsReadOnly(string name) =>
    name.StartsWith("Get", StringComparison.Ordinal) ||
    name.StartsWith("List", StringComparison.Ordinal) ||
    name.StartsWith("Search", StringComparison.Ordinal) ||
    name.StartsWith("Watch", StringComparison.Ordinal);

  private static RpcException Paused() => new(new Status(StatusCode.FailedPrecondition,
    "map is in maintenance pause while a Site backup is exported; retry shortly"));

  public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
    TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
  {
    if (!IsReadOnly(MethodName(context.Method)) && await state.IsMaintenanceActiveAsync(context.CancellationToken))
      throw Paused();
    return await continuation(request, context);
  }

  public override async Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(
    IAsyncStreamReader<TRequest> requestStream, ServerCallContext context,
    ClientStreamingServerMethod<TRequest, TResponse> continuation)
  {
    if (!IsReadOnly(MethodName(context.Method)) && await state.IsMaintenanceActiveAsync(context.CancellationToken))
      throw Paused();
    return await continuation(requestStream, context);
  }

  public override async Task ServerStreamingServerHandler<TRequest, TResponse>(
    TRequest request, IServerStreamWriter<TResponse> responseStream, ServerCallContext context,
    ServerStreamingServerMethod<TRequest, TResponse> continuation)
  {
    if (!IsReadOnly(MethodName(context.Method)) && await state.IsMaintenanceActiveAsync(context.CancellationToken))
      throw Paused();
    await continuation(request, responseStream, context);
  }

  public override async Task DuplexStreamingServerHandler<TRequest, TResponse>(
    IAsyncStreamReader<TRequest> requestStream, IServerStreamWriter<TResponse> responseStream,
    ServerCallContext context, DuplexStreamingServerMethod<TRequest, TResponse> continuation)
  {
    if (await state.IsMaintenanceActiveAsync(context.CancellationToken))
      throw Paused();
    await continuation(requestStream, responseStream, context);
  }
}
