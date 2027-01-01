using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using Vms.Integration;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.Domain.Control;

namespace VmsMap.Tests;

// The command path, decided on the server: the device must exist and be enabled, the canonical
// node must exist, the caller needs `control` on it, the descriptor must declare the command, and
// the route is resolved fresh. The journal records the attempt, never the refusal.
public class DeviceCommandServiceTests
{
  private const string DeviceId = "11111111-1111-1111-1111-111111111111";
  private const string Kind = "test_sensor";
  private const string Integration = "test";
  private const string CommandId = "set_value";
  private const string RequestId = "request-1";
  private const string User = "alice";
  private const string AppId = "test-adapter";
  private const string AdapterDown = "adapter is down";
  private const string PlacementNode = "node-a";

  private sealed class FakeCatalog(
    DeviceSummaryInfo? summary,
    IReadOnlyList<DeviceKindDescriptor> kinds,
    IntegrationRoute? route) : IDeviceCatalog
  {
    public Task<DeviceInfo?> GetAsync(string deviceId, CancellationToken ct) =>
      Task.FromResult(summary is null ? null : new DeviceInfo(summary, null, null));

    public Task<DeviceSummaryInfo?> GetSummaryAsync(string deviceId, CancellationToken ct) =>
      Task.FromResult(summary);

    public Task<List<DeviceSummaryInfo>> ListAsync(
      string? kind, string? integration, string? containerId, CancellationToken ct) =>
      Task.FromResult(new List<DeviceSummaryInfo>());

    public Task<IReadOnlyList<DeviceKindDescriptor>> ListKindsAsync(CancellationToken ct) =>
      Task.FromResult(kinds);

    public Task<IntegrationRoute?> ResolveRouteAsync(
      string integrationId, string deviceId, CancellationToken ct) =>
      Task.FromResult(route);

    public Task<string?> VersionAsync(CancellationToken ct) =>
      Task.FromResult<string?>(string.Empty);

    public void Invalidate(string deviceId) { }

    public void InvalidateKinds() { }

    public void InvalidateAll() { }
  }

  private sealed class FakeAdapter : IAdapterCommandClient
  {
    public List<ExecuteCommandRequest> Requests { get; } = [];
    public List<TimeSpan> Timeouts { get; } = [];
    public List<string?> Servers { get; } = [];
    public Exception? Error { get; init; }
    public ExecuteCommandResponse Response { get; init; } = new() { Accepted = true };

    public Task<ExecuteCommandResponse> ExecuteAsync(
      string appId, ExecuteCommandRequest request, TimeSpan timeout, CancellationToken ct,
      string? serverId = null)
    {
      Requests.Add(request);
      Timeouts.Add(timeout);
      Servers.Add(serverId);
      if (Error is not null)
        throw Error;
      return Task.FromResult(Response);
    }
  }

  private sealed class FakeJournal : IDeviceCommandJournal
  {
    public List<DeviceCommandEntry> Entries { get; } = [];

    public Task WriteAsync(DeviceCommandEntry entry, CancellationToken ct)
    {
      Entries.Add(entry);
      return Task.CompletedTask;
    }
  }

  private sealed record Fixture(
    DeviceCommandService Service, FakeAdapter Adapter, FakeJournal Journal);

  private static DeviceKindDescriptor Descriptor(uint timeoutSeconds = 5, bool idempotent = true)
  {
    var descriptor = new DeviceKindDescriptor { Kind = Kind, Integration = Integration };
    descriptor.Commands.Add(new CommandDescriptor
    {
      Id = CommandId,
      Idempotent = idempotent,
      TimeoutSeconds = timeoutSeconds,
    });
    return descriptor;
  }

  private static IntegrationRoute Route(bool available = true) => new()
  {
    IntegrationId = Integration,
    AppId = AppId,
    Available = available,
    PlacementNode = PlacementNode,
  };

  private static async Task<Fixture> CreateAsync(
    bool enabled = true,
    bool withNode = true,
    bool grantControl = false,
    IntegrationRoute? route = null,
    DeviceKindDescriptor? descriptor = null,
    Exception? adapterError = null)
  {
    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options;
    var db = new VmsMapDbContext(options);

    var summary = new DeviceSummaryInfo(
      DeviceId, Kind, Integration, "probe", enabled, Guid.NewGuid(), 1, string.Empty);
    var canonicalId = DeviceObjectId.For(Kind, DeviceId, DeviceObjectId.DevicePart, string.Empty);
    if (withNode)
    {
      await new MapDb(db).UpdateHierarchyAsync([
        new BaseMarkerDTO { id = canonicalId, name = "probe" },
      ]);
      db.DeviceNodes.Add(new DBDeviceNode
      {
        object_id = Guid.Parse(canonicalId),
        source_kind = Kind,
        source_id = DeviceId,
        part_kind = DeviceObjectId.DevicePart,
      });
      await db.SaveChangesAsync();
    }

    if (grantControl)
    {
      db.Rights.Add(new DBRight
      {
        object_id = Guid.Parse(canonicalId),
        subject = User,
        action = RightActions.Control,
      });
      await db.SaveChangesAsync();
    }

    var adapter = new FakeAdapter { Error = adapterError };
    var journal = new FakeJournal();
    var service = new DeviceCommandService(
      db,
      new FakeCatalog(summary, [descriptor ?? Descriptor()], route ?? Route()),
      new RightsService(db),
      adapter,
      journal,
      NullLogger<DeviceCommandService>.Instance);

    return new Fixture(service, adapter, journal);
  }

  private static CallerContext Caller(bool unrestricted = false) =>
    new(User, [], unrestricted);

  private static Task<DeviceCommandOutcome> ExecuteAsync(
    Fixture fixture, string requestId = RequestId, bool unrestricted = false) =>
    fixture.Service.ExecuteAsync(
      DeviceId, CommandId, new Struct(), requestId, Caller(unrestricted), default);

  [Fact]
  public async Task ADisabledDeviceIsRefused()
  {
    var fixture = await CreateAsync(enabled: false);

    var error = await Assert.ThrowsAsync<RpcException>(() => ExecuteAsync(fixture));

    Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
    Assert.Empty(fixture.Adapter.Requests);
    Assert.Empty(fixture.Journal.Entries);
  }

  [Fact]
  public async Task ADeviceWithoutANodeIsRefused()
  {
    var fixture = await CreateAsync(withNode: false);

    var error = await Assert.ThrowsAsync<RpcException>(() => ExecuteAsync(fixture));

    Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
    Assert.Empty(fixture.Adapter.Requests);
  }

  [Fact]
  public async Task ACallerWithoutControlIsRefused()
  {
    var fixture = await CreateAsync(grantControl: false);

    var error = await Assert.ThrowsAsync<RpcException>(() => ExecuteAsync(fixture));

    Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
    Assert.Empty(fixture.Adapter.Requests);
  }

  [Fact]
  public async Task AnUnknownCommandIsRefused()
  {
    var fixture = await CreateAsync(
      grantControl: true,
      descriptor: new DeviceKindDescriptor { Kind = Kind, Integration = Integration });

    var error = await Assert.ThrowsAsync<RpcException>(() => ExecuteAsync(fixture));

    Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    Assert.Empty(fixture.Adapter.Requests);
  }

  [Fact]
  public async Task AnUnavailableRouteIsRefused()
  {
    var fixture = await CreateAsync(grantControl: true, route: Route(available: false));

    var error = await Assert.ThrowsAsync<RpcException>(() => ExecuteAsync(fixture));

    Assert.Equal(StatusCode.Unavailable, error.StatusCode);
    Assert.Empty(fixture.Adapter.Requests);
  }

  [Fact]
  public async Task AnEmptyRequestIdIsRefused()
  {
    var fixture = await CreateAsync(grantControl: true);

    var error = await Assert.ThrowsAsync<RpcException>(
      () => ExecuteAsync(fixture, requestId: string.Empty));

    Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    Assert.Empty(fixture.Adapter.Requests);
  }

  [Fact]
  public async Task ACommandReachesTheAdapterWithItsRequestId()
  {
    var fixture = await CreateAsync(grantControl: true);

    var outcome = await ExecuteAsync(fixture);

    Assert.True(outcome.Accepted);
    Assert.Equal(RequestId, outcome.RequestId);

    var request = Assert.Single(fixture.Adapter.Requests);
    Assert.Equal(CommandId, request.CommandId);
    Assert.Equal(RequestId, request.RequestId);
    Assert.Equal(DeviceId, request.Device.DeviceId);
    Assert.Equal((uint)5, request.TimeoutSeconds);

    var entry = Assert.Single(fixture.Journal.Entries);
    Assert.Equal("accepted", entry.Outcome);
    Assert.Equal(RequestId, entry.RequestId);
    Assert.Equal(User, entry.User);
  }

  [Fact]
  public async Task AnAdapterTimeoutIsJournalledAndKeepsTheRequestIdForTheRetry()
  {
    var fixture = await CreateAsync(
      grantControl: true,
      adapterError: new RpcException(new Status(
        StatusCode.DeadlineExceeded, "adapter did not answer")));

    var first = await Assert.ThrowsAsync<RpcException>(() => ExecuteAsync(fixture));
    Assert.Equal(StatusCode.DeadlineExceeded, first.StatusCode);

    var second = await Assert.ThrowsAsync<RpcException>(() => ExecuteAsync(fixture));
    Assert.Equal(StatusCode.DeadlineExceeded, second.StatusCode);

    Assert.All(fixture.Adapter.Requests, request => Assert.Equal(RequestId, request.RequestId));
    Assert.All(fixture.Journal.Entries, entry => Assert.Equal("timeout", entry.Outcome));
    Assert.All(fixture.Journal.Entries, entry => Assert.Equal(RequestId, entry.RequestId));
  }

  [Fact]
  public async Task ANonIdempotentCommandWithAnAmbiguousFailureIsJournalledAsUnknown()
  {
    var fixture = await CreateAsync(
      grantControl: true,
      descriptor: Descriptor(idempotent: false),
      adapterError: new RpcException(new Status(
        StatusCode.DeadlineExceeded, "adapter did not answer")));

    var error = await Assert.ThrowsAsync<RpcException>(() => ExecuteAsync(fixture));

    Assert.Equal(StatusCode.DeadlineExceeded, error.StatusCode);
    Assert.Contains("unknown", error.Status.Detail, StringComparison.OrdinalIgnoreCase);
    var entry = Assert.Single(fixture.Journal.Entries);
    Assert.Equal("unknown", entry.Outcome);
    Assert.Equal(RequestId, entry.RequestId);
    Assert.Equal(AppId, entry.TargetAppId);
    Assert.Equal(PlacementNode, entry.PlacementNode);
    Assert.Equal((uint)5, entry.TimeoutSeconds);
    Assert.Equal(PlacementNode, Assert.Single(fixture.Adapter.Servers));
  }

  [Fact]
  public async Task AnAdapterErrorBecomesUnavailable()
  {
    var fixture = await CreateAsync(
      grantControl: true,
      adapterError: new RpcException(new Status(StatusCode.Unavailable, AdapterDown)));

    var error = await Assert.ThrowsAsync<RpcException>(() => ExecuteAsync(fixture));

    Assert.Equal(StatusCode.Unavailable, error.StatusCode);
    var entry = Assert.Single(fixture.Journal.Entries);
    Assert.Equal("error", entry.Outcome);
    Assert.Equal(AdapterDown, entry.Error);
  }

  [Fact]
  public async Task TheDeclaredTimeoutIsClamped()
  {
    var fixture = await CreateAsync(
      grantControl: true,
      descriptor: Descriptor(timeoutSeconds: 1000));

    await ExecuteAsync(fixture);

    Assert.Equal(
      TimeSpan.FromSeconds(DeviceCommandService.MaxTimeoutSeconds),
      Assert.Single(fixture.Adapter.Timeouts));
    Assert.Equal(
      (uint)DeviceCommandService.MaxTimeoutSeconds,
      Assert.Single(fixture.Adapter.Requests).TimeoutSeconds);
  }

  [Fact]
  public async Task AZeroTimeoutTakesTheDefault()
  {
    var fixture = await CreateAsync(
      grantControl: true,
      descriptor: Descriptor(timeoutSeconds: 0));

    await ExecuteAsync(fixture);

    Assert.Equal(
      TimeSpan.FromSeconds(DeviceCommandService.DefaultTimeoutSeconds),
      Assert.Single(fixture.Adapter.Timeouts));
  }

  [Fact]
  public void TheControlActionIsOfferedForDevices()
  {
    Assert.Contains(RightActions.Control, RightActions.For(NodeKind.Device));
  }
}
