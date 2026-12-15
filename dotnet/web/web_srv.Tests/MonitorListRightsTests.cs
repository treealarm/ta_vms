using System.Reflection;
using System.Security.Claims;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Vms.Cfg;
using web_srv.Authorization;
using web_srv.Types.Dto;

namespace web_srv.Tests;

// The wall is shared, so its camera contents are trimmed to what the caller may watch. The right
// there is view_live, and it is independent of control: a caller who may arm a device but not
// watch it sees an empty cell, and one who may watch keeps every camera of the board.
public class MonitorListRightsTests
{
  private static readonly string[] Cameras = ["cam1", "cam2", "cam3", "cam4", "cam5"];

  private sealed class ListMonitorsInvoker(ListMonitorsResponse response) : CallInvoker
  {
    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      if (method.Name != "ListMonitors")
        throw new NotSupportedException(method.Name);

      return new AsyncUnaryCall<TResponse>(
        Task.FromResult((TResponse)(object)response),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => new Metadata(),
        () => { });
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException();

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException();
  }

  private sealed class ScopeRights(RightsScope scope) : IRightsService
  {
    /// <summary>The action the controller asked the scope for.</summary>
    public string? LastAction { get; private set; }

    public Task<bool> IsAllowedAsync(
      ClaimsPrincipal user, string cameraId, string action, CancellationToken ct)
    {
      LastAction = action;
      return Task.FromResult(scope.Contains(cameraId));
    }

    public Task<RightsScope> ScopeAsync(
      ClaimsPrincipal user, string action, CancellationToken ct)
    {
      LastAction = action;
      return Task.FromResult(scope);
    }

    public void Invalidate(string username) { }
  }

  private static MonitorController Controller(IRightsService rights)
  {
    var response = new ListMonitorsResponse();
    var wall = new MonitorSetup { MonitorId = "wall-1", Name = "UMD DC", Layout = "3x3" };
    wall.CameraIds.AddRange(Cameras);
    wall.Slots.AddRange(Cameras.Select((camera, index) => new MonitorSlot
    {
      SlotIndex = index,
      CameraId = camera,
    }));
    response.Monitors.Add(wall);

    var manager = new MonitorManager(new CfgService.CfgServiceClient(new ListMonitorsInvoker(response)));
    var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "operator1")], "test");
    return new MonitorController(manager, rights)
    {
      ControllerContext = new ControllerContext
      {
        HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) },
      },
    };
  }

  private static async Task<MonitorDto> ListAsync(IRightsService rights)
  {
    var result = await Controller(rights).List(CancellationToken.None);

    var ok = Assert.IsType<OkObjectResult>(result);
    return Assert.Single(Assert.IsAssignableFrom<IEnumerable<MonitorDto>>(ok.Value));
  }

  [Fact]
  public async Task EveryCameraTheCallerMayWatchStaysOnTheWall()
  {
    var rights = new ScopeRights(RightsScope.Of(Cameras.ToHashSet(StringComparer.Ordinal)));

    var wall = await ListAsync(rights);

    Assert.Equal(RightActions.ViewLive, rights.LastAction);
    Assert.Equal(Cameras, wall.CameraIds);
    Assert.Equal(Cameras, wall.Slots.Select(slot => slot.CameraId));
  }

  [Fact]
  public async Task ACameraTheCallerMayNotWatchLeavesItsCellEmpty()
  {
    var visible = Cameras.Take(2).ToHashSet(StringComparer.Ordinal);
    var rights = new ScopeRights(RightsScope.Of(visible));

    var wall = await ListAsync(rights);

    Assert.Equal(RightActions.ViewLive, rights.LastAction);
    Assert.Equal(Cameras.Take(2), wall.CameraIds);
    Assert.Equal(Cameras.Take(2), wall.Slots.Select(slot => slot.CameraId));
  }

  [Fact]
  public void TheWallListAsksForViewLive()
  {
    var required = typeof(MonitorController)
      .GetMethod(nameof(MonitorController.List))!
      .GetCustomAttribute<RequiresRightAttribute>();

    Assert.NotNull(required);
    Assert.Equal(RightActions.ViewLive, required.Action);
    Assert.Equal(RightSource.Action, required.Source);
  }
}
