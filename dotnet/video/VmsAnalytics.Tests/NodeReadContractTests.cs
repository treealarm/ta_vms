using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;

namespace VmsAnalytics.Tests;

/// <summary>
/// The reads VmsAnalytics makes against a Node's local VmsCfg: the node's own pairing, a
/// camera's container/storage, the camera's assigned storage root and the node-scoped watches.
/// These are the contract checks until plan 47f connects the shared analytics database.
/// </summary>
public sealed class NodeReadContractTests
{
  private const string OwnServer = "vms-hall";
  private const string OwnFs = "vmsfs-hall";
  private const string CameraId = "1b85673a-79a1-4a8e-802f-beb95430c0a5";
  private const string StorageId = "2c96784b-8ab2-4b9f-9130-cfca6411d1b6";
  private const string RootPath = "/srv/media_storage";
  private const string StreamName = "main";

  private sealed class NodeCfgInvoker : CallInvoker
  {
    public ListAnalyticsWatchesRequest? WatchesRequest { get; private set; }
    public GetDeviceRequest? DeviceRequest { get; private set; }

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      object response;
      switch (method.Name)
      {
        case "ListMediaServers":
          response = new ListMediaServersResponse
          {
            Servers =
            {
              new MediaServerNode
              {
                ServerId = OwnServer, FsId = OwnFs, OnvifId = "vmsonvif-hall",
                LoggerId = "vmslogger-hall", AnalyticsId = "vmsanalytics-hall",
              },
            },
          };
          break;
        case "ListStorages":
          response = new ListStoragesResponse
          {
            Storages =
            {
              new Storage { StorageId = StorageId, RootPath = RootPath, OwnerServerId = OwnServer },
            },
          };
          break;
        case "GetCameraStorages":
          response = new GetCameraStoragesResponse
          {
            Assignments =
            {
              new CameraStorageAssignment { CameraId = CameraId, StorageId = StorageId },
            },
          };
          break;
        case "ListAnalyticsWatches":
          WatchesRequest = (ListAnalyticsWatchesRequest)(object)request!;
          response = new ListAnalyticsWatchesResponse
          {
            Watches =
            {
              new AnalyticsWatch
              {
                CameraId = CameraId, StreamName = StreamName, Enabled = true, Armed = true,
              },
            },
          };
          break;
        case "GetDevice":
          DeviceRequest = (GetDeviceRequest)(object)request!;
          response = new GetDeviceResponse
          {
            Found = true,
            Device = new Device
            {
              Summary = new DeviceSummary
              {
                Id = DeviceRequest.Id, ContainerId = OwnServer, Enabled = true,
              },
              Camera = new CameraSetup { CameraId = DeviceRequest.Id, ServerId = OwnServer },
            },
          };
          break;
        default:
          throw new NotSupportedException(method.Name);
      }

      return new AsyncUnaryCall<TResponse>(
        Task.FromResult((TResponse)response),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => [],
        () => { });
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException(method.Name);

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException(method.Name);

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException(method.Name);

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException(method.Name);
  }

  [Fact]
  public async Task Node_reads_resolve_its_pairing_storage_and_watches_from_local_vmscfg()
  {
    var invoker = new NodeCfgInvoker();
    var cfg = new CfgService.CfgServiceClient(invoker);
    var storageClient = new StorageService.StorageServiceClient(invoker);

    var pairs = new ServerPairRegistry(cfg);
    await pairs.InitAsync();
    Assert.NotNull(pairs.GetFsClient(OwnServer));

    var servers = new CameraServerCache(cfg, NullLogger<CameraServerCache>.Instance);
    Assert.Equal(OwnServer, await servers.GetServerIdAsync(CameraId, CancellationToken.None));
    Assert.Equal(CameraId, invoker.DeviceRequest?.Id);

    var resolver = new CameraStorageResolver(
      storageClient, NullLogger<CameraStorageResolver>.Instance);
    var storage = await resolver.GetPrimaryAsync(CameraId, CancellationToken.None);
    Assert.NotNull(storage);
    Assert.Equal(StorageId, storage.StorageId);
    Assert.Equal(RootPath, storage.RootPath);

    var watches = new AnalyticsWatchCache(
      cfg, new AnalyticsNode(OwnServer), NullLogger<AnalyticsWatchCache>.Instance);
    Assert.True(await watches.RefreshAsync(CancellationToken.None));
    Assert.Equal(OwnServer, invoker.WatchesRequest?.ServerId);
    var watch = watches.Watches[CameraId];
    Assert.Equal(StreamName, watch.StreamName);
    Assert.True(watch.Enabled);
    Assert.True(watch.Armed);
  }
}
