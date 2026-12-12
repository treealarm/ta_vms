using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.Grpc;
using MapProto = Vms.Map;

namespace VmsMap.Tests;

// The browser knows a device by (kind, id); the map node id is a one-way hash, so this read is the
// only join between a device card and its node. Rights filter it like any other multi-node read: a
// node the caller may not see is reported exactly as a missing one. Its Postgres test shares the
// scratch database, so it joins the collection that keeps those tests off each other.
[Collection("postgis")]
public class DeviceNodesReadTests
{
  private const string PanelKind = "fire_panel";
  private const string SensorKind = "test_sensor";
  private const string PanelId = "11111111-1111-1111-1111-111111111111";
  private const string SensorId = "22222222-2222-2222-2222-222222222222";
  private const string UnknownId = "33333333-3333-3333-3333-333333333333";
  private const string ZoneToken = "1";
  private const string AliceName = "alice";
  private const string BobName = "bob";
  private const int MaxKeys = 500;

  private sealed record Services(
    VmsMapDbContext Db, VmsMap.Grpc.MapServiceImpl Grpc, MapDb Map);

  private static Services Create()
  {
    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options;

    var db = new VmsMapDbContext(options);
    var map = new MapDb(db);
    // Only the database and the rights service are reached by GetDeviceNodes; the rest of the
    // gRPC surface belongs to other tests.
    var grpc = new MapServiceImpl(
      db, null!, null!, null!, null!, null!, null!, null!,
      null!, null!, null!, null!,
      null!, null!, null!,
      new RightsService(db),
      null!,
      null!, null!,
      null!, null!, null!, null!, null!, null!, null!,
      null!, null!, null!,
      null!, null!, null!);

    return new Services(db, grpc, map);
  }

  private static async Task<BaseMarkerDTO> Node(MapDb map, string name)
  {
    var node = new BaseMarkerDTO { name = name };
    await map.UpdateHierarchyAsync([node]);
    return node;
  }

  private static async Task Grant(VmsMapDbContext db, string nodeId, string subject)
  {
    db.Rights.Add(new DBRight
    {
      object_id = Guid.Parse(nodeId),
      subject = subject,
      action = RightActions.View,
    });
    await db.SaveChangesAsync();
  }

  private static async Task<string> DeviceNodeAsync(
    Services services, string kind, string deviceId)
  {
    var node = await Node(services.Map, kind + "-node");
    var objectId = Guid.Parse(node.id!);
    services.Db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = objectId,
      source_kind = kind,
      source_id = deviceId,
      part_kind = DeviceObjectId.DevicePart,
    });
    await services.Db.SaveChangesAsync();
    return Utils.ConvertGuidToObjectId(objectId);
  }

  private static MapProto.GetDeviceNodesRequest Keys(
    params (string Kind, string DeviceId)[] keys)
  {
    var request = new MapProto.GetDeviceNodesRequest();
    request.Keys.AddRange(keys.Select(key => new MapProto.DeviceNodeKey
    {
      Kind = key.Kind,
      DeviceId = key.DeviceId,
    }));
    return request;
  }

  [Fact]
  public async Task AVisibleDeviceResolvesToItsCanonicalNode()
  {
    var services = Create();
    var nodeId = await DeviceNodeAsync(services, PanelKind, PanelId);
    await Grant(services.Db, nodeId, AliceName);

    var request = Keys(
      (PanelKind, PanelId), (SensorKind, SensorId), (PanelKind, UnknownId));
    request.Caller = new MapProto.Caller { Username = AliceName };

    var response = await services.Grpc.GetDeviceNodes(request, new TestContext());

    Assert.Collection(
      response.Nodes,
      panel =>
      {
        Assert.True(panel.Found);
        Assert.Equal(nodeId, panel.NodeId);
        Assert.Equal(PanelKind, panel.Kind);
        Assert.Equal(PanelId, panel.DeviceId);
      },
      sensor =>
      {
        Assert.False(sensor.Found);
        Assert.Empty(sensor.NodeId);
      },
      unknown => Assert.False(unknown.Found));
  }

  [Fact]
  public async Task ADifferentlySpelledGuidFindsTheSameNode()
  {
    var services = Create();
    var nodeId = await DeviceNodeAsync(services, PanelKind, PanelId);
    await Grant(services.Db, nodeId, AliceName);

    var request = Keys((PanelKind, PanelId.ToUpperInvariant()));
    request.Caller = new MapProto.Caller { Username = AliceName };

    var response = await services.Grpc.GetDeviceNodes(request, new TestContext());

    var found = Assert.Single(response.Nodes);
    Assert.True(found.Found);
    Assert.Equal(nodeId, found.NodeId);
  }

  [Fact]
  public async Task AnInvisibleDeviceIsReportedLikeAMissingOne()
  {
    var services = Create();
    await DeviceNodeAsync(services, PanelKind, PanelId);

    var request = Keys((PanelKind, PanelId));
    request.Caller = new MapProto.Caller { Username = BobName };

    var response = await services.Grpc.GetDeviceNodes(request, new TestContext());

    var node = Assert.Single(response.Nodes);
    Assert.False(node.Found);
    Assert.Empty(node.NodeId);
  }

  [Fact]
  public async Task AnUnrestrictedCallerSeesEveryNode()
  {
    var services = Create();
    await DeviceNodeAsync(services, PanelKind, PanelId);
    await DeviceNodeAsync(services, SensorKind, SensorId);

    var request = Keys((PanelKind, PanelId), (SensorKind, SensorId));
    request.Caller = new MapProto.Caller { Username = AliceName, Unrestricted = true };

    var response = await services.Grpc.GetDeviceNodes(request, new TestContext());

    Assert.All(response.Nodes, node => Assert.True(node.Found));
  }

  [Fact]
  public async Task APartRowDoesNotShadowTheDeviceNode()
  {
    var services = Create();
    var canonical = await DeviceNodeAsync(services, PanelKind, PanelId);
    var zone = await Node(services.Map, "zone");
    services.Db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = Guid.Parse(zone.id!),
      source_kind = PanelKind,
      source_id = PanelId,
      part_kind = DeviceObjectId.ZonePart,
      part_token = ZoneToken,
    });
    await services.Db.SaveChangesAsync();
    await Grant(services.Db, canonical, AliceName);

    var request = Keys((PanelKind, PanelId));
    request.Caller = new MapProto.Caller { Username = AliceName };

    var response = await services.Grpc.GetDeviceNodes(request, new TestContext());

    var found = Assert.Single(response.Nodes);
    Assert.True(found.Found);
    Assert.Equal(canonical, found.NodeId);
  }

  [Fact]
  public async Task TheSourceIdQueryTranslatesOnPostgres()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var services = new Services(db, MapPostgres.Grpc(db), new MapDb(db));
    var nodeId = await DeviceNodeAsync(services, PanelKind, PanelId);

    var request = Keys((PanelKind, PanelId));
    request.Caller = new MapProto.Caller { Username = AliceName, Unrestricted = true };

    var response = await services.Grpc.GetDeviceNodes(request, new TestContext());

    var found = Assert.Single(response.Nodes);
    Assert.True(found.Found);
    Assert.Equal(nodeId, found.NodeId);
  }

  [Fact]
  public async Task MoreThanTheKeyLimitIsRejected()
  {
    var services = Create();
    var request = new MapProto.GetDeviceNodesRequest();
    for (var index = 0; index < MaxKeys + 1; index++)
    {
      request.Keys.Add(new MapProto.DeviceNodeKey
      {
        Kind = PanelKind,
        DeviceId = Guid.NewGuid().ToString(),
      });
    }

    var error = await Assert.ThrowsAsync<RpcException>(() =>
      services.Grpc.GetDeviceNodes(request, new TestContext()));

    Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
  }

  private sealed class TestContext : ServerCallContext
  {
    private readonly Metadata _headers = new();
    private readonly Metadata _trailers = new();
    private Status _status;
    private WriteOptions? _writeOptions;

    protected override string MethodCore => string.Empty;
    protected override string HostCore => string.Empty;
    protected override string PeerCore => string.Empty;
    protected override DateTime DeadlineCore => DateTime.MaxValue;
    protected override Metadata RequestHeadersCore => _headers;
    protected override CancellationToken CancellationTokenCore => CancellationToken.None;
    protected override Metadata ResponseTrailersCore => _trailers;
    protected override Status StatusCore { get => _status; set => _status = value; }
    protected override WriteOptions? WriteOptionsCore { get => _writeOptions; set => _writeOptions = value; }
    protected override AuthContext AuthContextCore => new(
      null, new Dictionary<string, List<AuthProperty>>());
    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
      Task.CompletedTask;
    protected override ContextPropagationToken CreatePropagationTokenCore(
      ContextPropagationOptions? options) => throw new NotSupportedException();
  }
}
