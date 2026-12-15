using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapr.Client;
using Grpc.Core;
using Vms.Cfg;
using VmsMap.Clients;
using Xunit;

namespace VmsMap.Tests;

// The device catalog is the map's whole view of the registry: pages walked to the end, the filters
// passed through, summaries cached for the gate, descriptors cached for the translators.
public class DeviceCatalogTests
{
  private const string CameraKind = "camera";
  private const string OnvifIntegration = "onvif";
  private const string ServerOne = "srv1";
  private const string FirstPage = "page-2";
  private const string FirstCamera = "11111111-1111-1111-1111-111111111111";
  private const string SecondCamera = "22222222-2222-2222-2222-222222222222";
  private const string FirstName = "front door";
  private const string SecondName = "back door";
  private const string CameraGeneration = "33333333-3333-3333-3333-333333333333";

  private static VmsCfgDeviceCatalog Catalog(FakeCfg cfg) =>
    new(cfg, new DaprClientBuilder().Build(), "state-store");

  private static DeviceSummary Summary(string id, string name) => new()
  {
    Id = id,
    Kind = CameraKind,
    Integration = OnvifIntegration,
    Name = name,
    Enabled = true,
    Generation = CameraGeneration,
    ConfigRevision = 4,
    ContainerId = ServerOne,
  };

  [Fact]
  public async Task EveryPageIsWalkedAndTheFiltersArePassedThrough()
  {
    var cfg = new FakeCfg
    {
      Pages =
      {
        [""] = new ListDevicesResponse { Devices = { Summary(FirstCamera, FirstName) }, NextPageToken = FirstPage },
        [FirstPage] = new ListDevicesResponse { Devices = { Summary(SecondCamera, SecondName) } },
      },
    };

    var devices = await Catalog(cfg).ListAsync(CameraKind, OnvifIntegration, ServerOne, default);

    Assert.Equal([FirstCamera, SecondCamera], devices.Select(d => d.Id));
    Assert.All(cfg.ListRequests, request =>
    {
      Assert.Equal(CameraKind, request.Kind);
      Assert.Equal(OnvifIntegration, request.Integration);
      Assert.Equal(ServerOne, request.ContainerId);
      Assert.Equal("id", request.OrderBy);
    });
    Assert.Equal(2, cfg.ListRequests.Count);
  }

  [Fact]
  public async Task ASummaryIsCachedUntilInvalidated()
  {
    var cfg = new FakeCfg
    {
      Devices = { [FirstCamera] = new GetDeviceResponse { Found = true, Device = new Device { Summary = Summary(FirstCamera, FirstName) } } },
    };
    var catalog = Catalog(cfg);

    var first = await catalog.GetSummaryAsync(FirstCamera, default);
    var second = await catalog.GetSummaryAsync(FirstCamera, default);

    Assert.Equal(first, second);
    Assert.Equal(1, cfg.GetRequests);

    catalog.Invalidate(FirstCamera);
    await catalog.GetSummaryAsync(FirstCamera, default);
    Assert.Equal(2, cfg.GetRequests);
  }

  [Fact]
  public async Task DescriptorsAreFetchedOnceAndCached()
  {
    var cfg = new FakeCfg();
    cfg.Kinds.Kinds.Add(new DeviceKindDescriptor { Kind = CameraKind, Integration = OnvifIntegration });
    var catalog = Catalog(cfg);

    var first = await catalog.ListKindsAsync(default);
    var second = await catalog.ListKindsAsync(default);

    Assert.Equal(first, second);
    Assert.Equal(1, cfg.KindRequests);

    catalog.InvalidateAll();
    await catalog.ListKindsAsync(default);
    Assert.Equal(2, cfg.KindRequests);
  }

  private static AsyncUnaryCall<T> Unary<T>(T response) => new(
    Task.FromResult(response),
    Task.FromResult(new Metadata()),
    () => Status.DefaultSuccess,
    () => new Metadata(),
    () => { });

  private sealed class FakeCfg() : CfgService.CfgServiceClient(new NoopInvoker())
  {
    public Dictionary<string, ListDevicesResponse> Pages { get; } = [];
    public Dictionary<string, GetDeviceResponse> Devices { get; } = [];
    public ListDeviceKindsResponse Kinds { get; } = new();
    public List<ListDevicesRequest> ListRequests { get; } = [];
    public int GetRequests { get; private set; }
    public int KindRequests { get; private set; }

    public override AsyncUnaryCall<ListDevicesResponse> ListDevicesAsync(
      ListDevicesRequest request,
      Metadata? headers = null,
      DateTime? deadline = null,
      CancellationToken cancellationToken = default)
    {
      ListRequests.Add(request);
      return Unary(Pages[request.PageToken]);
    }

    public override AsyncUnaryCall<GetDeviceResponse> GetDeviceAsync(
      GetDeviceRequest request,
      Metadata? headers = null,
      DateTime? deadline = null,
      CancellationToken cancellationToken = default)
    {
      GetRequests++;
      return Unary(Devices[request.Id]);
    }

    public override AsyncUnaryCall<ListDeviceKindsResponse> ListDeviceKindsAsync(
      ListDeviceKindsRequest request,
      Metadata? headers = null,
      DateTime? deadline = null,
      CancellationToken cancellationToken = default)
    {
      KindRequests++;
      return Unary(Kinds);
    }
  }

  private sealed class NoopInvoker : CallInvoker
  {
    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException();

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException();

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();
  }
}
