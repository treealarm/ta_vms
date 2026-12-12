using System.Collections.Concurrent;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using Vms.Integration;
using VmsIntegration.Contracts;
using VmsIntegration.Testing;

namespace Company.Integration.Tests;

// The sample's own semantics: deduplication and its side effects, the disabled device, and the
// generation/revision a snapshot carries. ContractTests covers the shape shared by every adapter.
public class IntegrationServiceTests
{
  private const string DeviceId = "sensor-1";
  private const string FirstRequestId = "req-1";
  private const string SecondRequestId = "req-2";
  private const long FirstValue = 100;
  private const long SecondValue = 600;
  private const int DevicePollIntervalMs = 100;

  [Fact]
  public async Task ARepeatedRequestIdDoesNotExecuteOrPublishAgain()
  {
    var (service, registry, _) = Build(TestDevices.Configured(DeviceId));
    var changes = 0;
    service.StateChanged += _ => Interlocked.Increment(ref changes);

    var first = await service.ExecuteCommand(Command(FirstRequestId, FirstValue), null!);
    Assert.True(first.Accepted);
    Assert.Equal(1, Volatile.Read(ref changes));

    // The same identity with different parameters returns the first execution's answer and
    // changes nothing: no event and therefore no snapshot follows it.
    var repeated = await service.ExecuteCommand(Command(FirstRequestId, SecondValue), null!);
    Assert.True(repeated.Accepted);
    Assert.Equal(first.Result, repeated.Result);
    Assert.Equal(1, Volatile.Read(ref changes));

    Assert.True(registry.TryGet(DeviceId, out var device));
    Assert.Equal(FirstValue, device.Value);
  }

  [Fact]
  public async Task ANewRequestIdExecutesAgain()
  {
    var (service, registry, _) = Build(TestDevices.Configured(DeviceId));
    var changes = 0;
    service.StateChanged += _ => Interlocked.Increment(ref changes);

    Assert.True((await service.ExecuteCommand(Command(FirstRequestId, FirstValue), null!)).Accepted);
    Assert.True((await service.ExecuteCommand(Command(SecondRequestId, SecondValue), null!)).Accepted);

    Assert.Equal(2, Volatile.Read(ref changes));
    Assert.True(registry.TryGet(DeviceId, out var device));
    Assert.Equal(SecondValue, device.Value);
  }

  [Fact]
  public async Task ACommandWithoutARequestIdIsRefused()
  {
    var (service, registry, _) = Build(TestDevices.Configured(DeviceId));
    var changes = 0;
    service.StateChanged += _ => Interlocked.Increment(ref changes);

    var answer = await service.ExecuteCommand(Command(string.Empty, SecondValue), null!);

    Assert.False(answer.Accepted);
    Assert.Contains("request_id", answer.Error, StringComparison.Ordinal);
    Assert.Equal(0, Volatile.Read(ref changes));
    Assert.True(registry.TryGet(DeviceId, out var device));
    Assert.Equal(TestDevices.InitialValue, device.Value);
  }

  [Fact]
  public async Task ATransitionKeepsTheStateItCaused()
  {
    var (service, registry, _) = Build(TestDevices.Configured(DeviceId));
    var transitions = new List<DeviceTransition>();
    service.StateChanged += transitions.Add;

    Assert.True((await service.ExecuteCommand(Command(FirstRequestId, SecondValue), null!)).Accepted);
    Assert.True((await service.ExecuteCommand(Command(SecondRequestId, FirstValue), null!)).Accepted);

    // The second command has already moved the device back to SAMPLE_OK. The first transition must
    // still say SAMPLE_ALARM: it is the state at execution, not the state read at publication.
    Assert.Collection(
      transitions,
      alarm => Assert.Equal(SampleDeviceRegistry.AlarmState, alarm.State),
      normal => Assert.Equal(SampleDeviceRegistry.OkState, normal.State));

    Assert.True(registry.TryGet(DeviceId, out var device));
    Assert.Equal(FirstValue, device.Value);
  }

  [Fact]
  public async Task ConcurrentCommandsEachCaptureTheirOwnTransition()
  {
    var (service, registry, _) = Build(TestDevices.Configured(DeviceId));
    var transitions = new ConcurrentQueue<DeviceTransition>();
    service.StateChanged += transitions.Enqueue;

    var alarm = Task.Run(() => service.ExecuteCommand(Command(FirstRequestId, SecondValue), null!));
    var normal = Task.Run(() => service.ExecuteCommand(Command(SecondRequestId, FirstValue), null!));
    var answers = await Task.WhenAll(alarm, normal);

    Assert.All(answers, answer => Assert.True(answer.Accepted));
    Assert.Equal(2, transitions.Count);
    Assert.Equal(1, transitions.Count(transition =>
      transition.State == SampleDeviceRegistry.AlarmState));
    Assert.Equal(1, transitions.Count(transition =>
      transition.State == SampleDeviceRegistry.OkState));

    Assert.True(registry.TryGet(DeviceId, out var device));
    Assert.Contains(device.Value, new[] { FirstValue, SecondValue });
  }

  [Fact]
  public async Task ThePollerPublishesTransitionsInExecutionOrder()
  {
    using var cfg = FakeCfgHost.Start();
    cfg.Service.Devices[DeviceId] = TestDevices.RegistryDevice(DeviceId);
    cfg.Service.Assignments[DeviceId] = TestDevices.AppId;

    var options = new VmsIntegrationOptions
    {
      IntegrationId = IntegrationHost.IntegrationId,
      AppId = TestDevices.AppId,
      CfgAppId = "vmscfg",
      Version = "test",
      ManifestPath = TestDevices.ManifestPath,
      PubSubName = string.Empty,
      DevicePollInterval = TimeSpan.FromMilliseconds(DevicePollIntervalMs),
    };

    using var provider = new ServiceCollection().BuildServiceProvider();
    var source = new IntegrationDeviceSource(
      provider, cfg.Client, options, NullLogger<IntegrationDeviceSource>.Instance);
    var registry = new SampleDeviceRegistry();
    var service = new IntegrationService(registry, TimeProvider.System, options);
    var publisher = new RecordingPublisher();
    var poller = new SamplePoller(
      source, registry, service, publisher, NullLogger<SamplePoller>.Instance);

    try
    {
      await source.StartAsync(CancellationToken.None);
      await Until.Async(() => source.Current.Count == 1);

      await poller.StartAsync(CancellationToken.None);

      Assert.True(
        (await service.ExecuteCommand(Command(FirstRequestId, SecondValue), null!)).Accepted);
      Assert.True(
        (await service.ExecuteCommand(Command(SecondRequestId, FirstValue), null!)).Accepted);

      await Until.Async(() => publisher.Events.Count == 2);

      Assert.Collection(
        publisher.Events.ToArray(),
        alarm => Assert.Equal(SampleDeviceRegistry.AlarmState, alarm.State),
        normal => Assert.Equal(SampleDeviceRegistry.OkState, normal.State));
    }
    finally
    {
      await poller.StopAsync(CancellationToken.None);
      poller.Dispose();
      await source.StopAsync(CancellationToken.None);
      source.Dispose();
    }
  }

  [Fact]
  public async Task ACommandToADisabledDeviceIsRefused()
  {
    var (service, registry, _) = Build(TestDevices.Configured(DeviceId, enabled: false));
    var changes = 0;
    service.StateChanged += _ => Interlocked.Increment(ref changes);

    var answer = await service.ExecuteCommand(Command(FirstRequestId, SecondValue), null!);

    Assert.False(answer.Accepted);
    Assert.Contains("disabled", answer.Error, StringComparison.OrdinalIgnoreCase);
    Assert.Equal(0, Volatile.Read(ref changes));
    Assert.True(registry.TryGet(DeviceId, out var device));
    Assert.Equal(TestDevices.InitialValue, device.Value);
  }

  [Fact]
  public async Task ARepeatedRequestIdAfterTheWindowExecutesAgain()
  {
    var (service, registry, clock) = Build(TestDevices.Configured(DeviceId));
    var changes = 0;
    service.StateChanged += _ => Interlocked.Increment(ref changes);

    Assert.True((await service.ExecuteCommand(Command(FirstRequestId, FirstValue), null!)).Accepted);
    clock.Advance(TimeSpan.FromMinutes(6));

    Assert.True((await service.ExecuteCommand(Command(FirstRequestId, SecondValue), null!)).Accepted);

    Assert.Equal(2, Volatile.Read(ref changes));
    Assert.True(registry.TryGet(DeviceId, out var device));
    Assert.Equal(SecondValue, device.Value);
  }

  [Fact]
  public async Task ASnapshotCarriesTheCurrentGenerationAndRevision()
  {
    var (_, registry, _) = Build(TestDevices.Configured(DeviceId, generation: TestDevices.Generation, revision: 1));

    var first = registry.Snapshot(DeviceId);
    Assert.Equal(TestDevices.Generation, first.Generation);
    Assert.Equal(1ul, first.ConfigRevision);

    registry.Apply([TestDevices.Configured(DeviceId, generation: TestDevices.Generation, revision: 2)]);

    var second = registry.Snapshot(DeviceId);
    Assert.Equal(TestDevices.Generation, second.Generation);
    Assert.Equal(2ul, second.ConfigRevision);
  }

  [Fact]
  public async Task ValidateConfigChecksTheDeclaredFields()
  {
    var (service, _, _) = Build();

    var missingLabel = await service.ValidateConfig(new ValidateConfigRequest
    {
      Config = new Struct { Fields = { [TestDevices.ValueField] = Value.ForNumber(10) } },
    }, null!);
    Assert.False(missingLabel.Valid);
    Assert.Contains(missingLabel.Errors, error => error.Field == TestDevices.LabelField && error.Code == "required");

    var unknownField = await service.ValidateConfig(new ValidateConfigRequest
    {
      Config = new Struct
      {
        Fields =
        {
          [TestDevices.LabelField] = Value.ForString(TestDevices.Label),
          ["unexpected"] = Value.ForBool(true),
        },
      },
    }, null!);
    Assert.False(unknownField.Valid);
    Assert.Contains(
      unknownField.Errors, error => error.Field == "unexpected" && error.Code == "unknown_field");
  }

  private static (IntegrationService Service, SampleDeviceRegistry Registry, ManualTimeProvider Clock)
    Build(params IntegrationDevice[] devices)
  {
    var registry = new SampleDeviceRegistry();
    registry.Apply(devices);

    var clock = new ManualTimeProvider();
    var options = new VmsIntegrationOptions
    {
      IntegrationId = IntegrationHost.IntegrationId,
      AppId = TestDevices.AppId,
      CfgAppId = "vmscfg",
      Version = "test",
      ManifestPath = TestDevices.ManifestPath,
    };

    return (new IntegrationService(registry, clock, options), registry, clock);
  }

  private static ExecuteCommandRequest Command(string requestId, long value) => new()
  {
    Device = new DeviceRef
    {
      DeviceId = DeviceId,
      Kind = IntegrationHost.Kind,
      Integration = IntegrationHost.IntegrationId,
    },
    CommandId = "set_value",
    RequestId = requestId,
    Params = new Struct { Fields = { [TestDevices.ValueField] = Value.ForNumber(value) } },
  };

  private sealed class ManualTimeProvider : TimeProvider
  {
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
  }
}

// A registry outage must not look like an empty registry: the last successful set stays and the
// next successful poll replaces it. The SDK's own tests cover the transport; this checks the
// contract the template's README states.
public class DeviceSourceTests
{
  private const string DeviceId = "sensor-1";
  private const int DevicePollIntervalMs = 100;

  [Fact]
  public async Task ARegistryOutageKeepsTheLastSetAndResumes()
  {
    using var cfg = FakeCfgHost.Start();
    cfg.Service.Devices[DeviceId] = TestDevices.RegistryDevice(DeviceId);
    cfg.Service.Assignments[DeviceId] = TestDevices.AppId;

    var options = new VmsIntegrationOptions
    {
      IntegrationId = IntegrationHost.IntegrationId,
      AppId = TestDevices.AppId,
      CfgAppId = "vmscfg",
      Version = "test",
      ManifestPath = TestDevices.ManifestPath,
      PubSubName = string.Empty,
      DevicePollInterval = TimeSpan.FromMilliseconds(DevicePollIntervalMs),
    };

    using var provider = new ServiceCollection().BuildServiceProvider();
    var source = new IntegrationDeviceSource(
      provider, cfg.Client, options, NullLogger<IntegrationDeviceSource>.Instance);

    var changes = 0;
    source.Changed += _ => Interlocked.Increment(ref changes);

    try
    {
      await source.StartAsync(CancellationToken.None);
      await Until.Async(() => source.Current.Count == 1);

      var before = Volatile.Read(ref changes);

      // Several failed polls: the set must not be emptied and Changed must not fire.
      for (var i = 0; i < 10; i++)
        cfg.Service.ListDeviceFailures.Enqueue(StatusCode.Unavailable);

      await Task.Delay(350);

      Assert.Single(source.Current);
      Assert.Equal(before, Volatile.Read(ref changes));

      // Once the failures are consumed, the next successful poll reports again.
      await Until.Async(() => Volatile.Read(ref changes) > before);
      Assert.Single(source.Current);
    }
    finally
    {
      await source.StopAsync(CancellationToken.None);
      source.Dispose();
    }
  }
}

// Waits for a condition the adapter reaches asynchronously; a fixed sleep would be flaky.
internal static class Until
{
  public static async Task Async(Func<bool> condition, int timeoutMilliseconds = 10_000)
  {
    var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
    while (!condition())
    {
      if (DateTime.UtcNow > deadline)
        throw new TimeoutException("the expected condition was not reached in time");

      await Task.Delay(20);
    }
  }
}

// Captures what the poller actually publishes, in the order it does so.
internal sealed class RecordingPublisher : IDeviceStatePublisher
{
  public ConcurrentQueue<DeviceEventReport> Events { get; } = new();
  public ConcurrentQueue<DeviceSnapshotReport> Snapshots { get; } = new();

  public Task PublishSnapshotAsync(DeviceSnapshotReport snapshot, CancellationToken ct)
  {
    Snapshots.Enqueue(snapshot);
    return Task.CompletedTask;
  }

  public Task PublishEventAsync(DeviceEventReport evt, CancellationToken ct)
  {
    Events.Enqueue(evt);
    return Task.CompletedTask;
  }
}

internal static class TestDevices
{
  public const long InitialValue = 10;
  public const string AppId = "test-adapter";
  public const string ManifestPath = "manifest.yml";
  public const string Generation = "g1";
  public const string Label = "sensor";
  public const string LabelField = "label";
  public const string ValueField = "value";

  public static IntegrationDevice Configured(
    string id,
    string label = Label,
    long value = InitialValue,
    bool enabled = true,
    string generation = Generation,
    ulong revision = 1)
  {
    var device = RegistryDevice(id, label, value, enabled, generation, revision);
    return new IntegrationDevice(device.Summary, device.Generic.Fields);
  }

  public static Device RegistryDevice(
    string id,
    string label = Label,
    long value = InitialValue,
    bool enabled = true,
    string generation = Generation,
    ulong revision = 1) => new()
  {
    Summary = new DeviceSummary
    {
      Id = id,
      Kind = IntegrationHost.Kind,
      Integration = IntegrationHost.IntegrationId,
      Name = label,
      Enabled = enabled,
      Generation = generation,
      ConfigRevision = revision,
    },
    Generic = new GenericConfig
    {
      Fields = new Struct
      {
        Fields =
        {
          [TestDevices.LabelField] = Value.ForString(label),
          [TestDevices.ValueField] = Value.ForNumber(value),
        },
      },
    },
  };
}
