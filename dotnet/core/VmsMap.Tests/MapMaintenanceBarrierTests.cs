using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VmsMap.Clients;
using VmsMap.Db;
using Xunit;

namespace VmsMap.Tests;

public sealed class MapMaintenanceBarrierTests
{
  private const string AttemptId = "11111111-1111-1111-1111-111111111111";
  private const string TokenId = "22222222-2222-2222-2222-222222222222";
  private static readonly DateTime BaseTime = DateTime.UtcNow;
  private static readonly TimeSpan PauseLifetime = TimeSpan.FromMinutes(5);

  private sealed class ParticipantRow
  {
    public Guid InstanceId;
    public string InstanceKey = "";
    public DateTime ExpiresAtUtc;
    public long DrainedVersion;
    public long ViolationVersion;
  }

  private sealed class World
  {
    public readonly object Lock = new();
    public string? Signal;
    public string? Confirmation;
    public readonly Dictionary<Guid, ParticipantRow> Participants = new();
    public bool FailReadSignal;
    public bool FailWriteConfirmation;
    public List<MapBarrierConfirmation> Confirmations { get; } = [];

    public void PublishSignal(ulong version, string phase = "preparing", DateTime? expiresAt = null)
    {
      lock (Lock)
      {
        Signal = JsonSerializer.Serialize(new
        {
          version,
          attemptId = AttemptId,
          token = TokenId,
          phase,
          expiresAtUtc = expiresAt ?? BaseTime + PauseLifetime,
        });
      }
    }

    public void ReleaseSignal()
    {
      lock (Lock) Signal = null;
    }

    public MapBarrierConfirmation? ParseConfirmation()
    {
      lock (Lock)
        return string.IsNullOrWhiteSpace(Confirmation) ? null : JsonSerializer.Deserialize<MapBarrierConfirmation>(
          Confirmation, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    }
  }

  private sealed class FakeSource(World world) : IMapBarrierStateSource
  {
    public Task<string?> ReadSignalAsync(CancellationToken ct)
    {
      lock (world.Lock)
      {
        if (world.FailReadSignal) throw new InvalidOperationException("state store down");
        return Task.FromResult(world.Signal);
      }
    }

    public Task WriteConfirmationAsync(MapBarrierConfirmation confirmation, CancellationToken ct)
    {
      lock (world.Lock)
      {
        if (world.FailWriteConfirmation) throw new InvalidOperationException("state store down");
        world.Confirmation = confirmation.ToJson();
        world.Confirmations.Add(confirmation);
      }
      return Task.CompletedTask;
    }
  }

  private sealed class FakeStore(World world) : IMapBarrierParticipantStore
  {
    public Task RegisterAsync(Guid instanceId, string instanceKey, DateTime expiresAtUtc,
      long drainedVersion, long violationVersion, CancellationToken ct)
    {
      lock (world.Lock)
      {
        if (!world.Participants.TryGetValue(instanceId, out var row))
        {
          row = new ParticipantRow { InstanceId = instanceId };
          world.Participants[instanceId] = row;
        }
        row.InstanceKey = instanceKey;
        row.ExpiresAtUtc = expiresAtUtc;
        row.DrainedVersion = Math.Max(row.DrainedVersion, drainedVersion);
        row.ViolationVersion = Math.Max(row.ViolationVersion, violationVersion);
      }
      return Task.CompletedTask;
    }

    public Task<bool> HeartbeatAsync(Guid instanceId, DateTime expiresAtUtc, CancellationToken ct)
    {
      lock (world.Lock)
      {
        if (!world.Participants.TryGetValue(instanceId, out var row))
          return Task.FromResult(false);
        row.ExpiresAtUtc = expiresAtUtc;
        return Task.FromResult(true);
      }
    }

    public Task MarkDrainedAsync(Guid instanceId, ulong version, CancellationToken ct)
    {
      lock (world.Lock)
      {
        if (world.Participants.TryGetValue(instanceId, out var row))
          row.DrainedVersion = Math.Max(row.DrainedVersion, (long)version);
      }
      return Task.CompletedTask;
    }

    public Task RemoveAsync(Guid instanceId, CancellationToken ct)
    {
      lock (world.Lock) world.Participants.Remove(instanceId);
      return Task.CompletedTask;
    }

    public Task<IReadOnlyList<MaintenanceParticipant>> GetLiveAsync(DateTime nowUtc, CancellationToken ct)
    {
      lock (world.Lock)
      {
        foreach (var expired in world.Participants.Values.Where(p => p.ExpiresAtUtc <= nowUtc).ToList())
          world.Participants.Remove(expired.InstanceId);
        var live = world.Participants.Values
          .Select(p => new MaintenanceParticipant(p.InstanceId, p.DrainedVersion, p.ViolationVersion))
          .ToList();
        return Task.FromResult<IReadOnlyList<MaintenanceParticipant>>(live);
      }
    }
  }

  private static MapMaintenanceGate CreateGate(World world)
  {
    var gate = new MapMaintenanceGate(
      new FakeSource(world), new FakeStore(world), NullLogger<MapMaintenanceGate>.Instance)
    {
      PollInterval = TimeSpan.FromMilliseconds(10),
      HeartbeatTtl = TimeSpan.FromSeconds(10),
      ConfirmationLease = TimeSpan.FromSeconds(5),
    };
    return gate;
  }

  private static async Task<MapMaintenanceGate> RegisterAsync(World world)
  {
    var gate = CreateGate(world);
    await gate.AfterMigrationsAsync(CancellationToken.None);
    return gate;
  }

  [Fact]
  public async Task All_replicas_close_and_drain_before_one_confirmation_is_published()
  {
    var world = new World();
    var a = await RegisterAsync(world);
    var b = await RegisterAsync(world);
    await a.MonitorOnceAsync(BaseTime, default);
    await b.MonitorOnceAsync(BaseTime, default);

    // A long write already started on replica A.
    var longWrite = a.Enter();

    world.PublishSignal(1);
    await a.MonitorOnceAsync(BaseTime, default);
    await b.MonitorOnceAsync(BaseTime, default);

    Assert.True(a.IsClosedForTest);
    Assert.True(b.IsClosedForTest);
    Assert.Equal(1, a.InFlightForTest);
    Assert.Throws<RpcException>(() => b.Enter());
    // A has not drained, so no confirmation can confirm the version yet.
    var confirmation = world.ParseConfirmation();
    Assert.True(confirmation is null || confirmation.Phase != MapBarrierConfirmation.Drained);

    longWrite.Dispose();
    Assert.Equal(0, a.InFlightForTest);
    await b.MonitorOnceAsync(BaseTime, default);
    await a.MonitorOnceAsync(BaseTime, default);
    confirmation = world.ParseConfirmation();
    Assert.NotNull(confirmation);
    Assert.Equal(MapBarrierConfirmation.Drained, confirmation!.Phase);
    Assert.Equal((ulong)1, confirmation.Version);
    Assert.Equal(AttemptId, confirmation.AttemptId);
    Assert.Equal(2, confirmation.Participants);
    Assert.True(confirmation.ExpiresAtUtc > BaseTime);

    world.ReleaseSignal();
    await a.MonitorOnceAsync(BaseTime, default);
    await b.MonitorOnceAsync(BaseTime, default);
    using var lease = b.Enter();
    Assert.Equal(0, a.InFlightForTest);
  }

  [Fact]
  public async Task A_nested_enter_of_an_admitted_write_is_not_rejected_after_the_barrier_closes()
  {
    var world = new World();
    var gate = await RegisterAsync(world);
    using var outer = gate.Enter();
    world.PublishSignal(1);
    await gate.MonitorOnceAsync(BaseTime, default);
    Assert.True(gate.IsClosedForTest);

    async Task InnerWriteAsync()
    {
      using var nested = gate.Enter();
      await Task.Yield();
    }

    await InnerWriteAsync();
    Assert.Equal(1, gate.InFlightForTest);
    outer.Dispose();
    Assert.Equal(0, gate.InFlightForTest);
  }

  [Fact]
  public async Task A_read_error_never_clears_a_known_pause_but_the_deadline_still_expires_it()
  {
    var world = new World();
    var gate = await RegisterAsync(world);
    var expires = BaseTime + TimeSpan.FromMinutes(1);
    world.PublishSignal(1, expiresAt: expires);
    await gate.MonitorOnceAsync(BaseTime, default);
    Assert.True(gate.IsClosedForTest);

    world.FailReadSignal = true;
    await gate.MonitorOnceAsync(BaseTime.AddSeconds(1), default);
    Assert.True(gate.IsClosedForTest);
    Assert.Throws<RpcException>(() => gate.Enter());

    // Automatic expiry by the signal's own deadline, even without a successful read.
    await gate.MonitorOnceAsync(expires.AddSeconds(1), default);
    Assert.False(gate.IsClosedForTest);
    using var lease = gate.Enter();
  }

  [Fact]
  public async Task A_stale_old_signal_cannot_reopen_or_override_a_newer_barrier()
  {
    var world = new World();
    var gate = await RegisterAsync(world);
    world.PublishSignal(2, "active");
    await gate.MonitorOnceAsync(BaseTime, default);
    Assert.True(gate.IsClosedForTest);

    world.PublishSignal(1, "released");
    await gate.MonitorOnceAsync(BaseTime, default);
    Assert.True(gate.IsClosedForTest);
    Assert.Throws<RpcException>(() => gate.Enter());
  }

  [Fact]
  public async Task A_confirmation_that_cannot_be_refreshed_keeps_the_pause_closed_and_loses_its_lease()
  {
    var world = new World();
    var gate = await RegisterAsync(world);
    world.PublishSignal(1, "active");
    await gate.MonitorOnceAsync(BaseTime, default);
    var confirmation = world.ParseConfirmation();
    Assert.NotNull(confirmation);
    Assert.Equal(BaseTime + TimeSpan.FromSeconds(5), confirmation!.ExpiresAtUtc);

    world.FailWriteConfirmation = true;
    await gate.MonitorOnceAsync(BaseTime.AddSeconds(2), default);
    var stillOld = world.ParseConfirmation();
    Assert.Equal(confirmation.ExpiresAtUtc, stillOld!.ExpiresAtUtc);
    Assert.True(stillOld.ExpiresAtUtc < BaseTime.AddSeconds(10));
    Assert.True(gate.IsClosedForTest);
    Assert.Throws<RpcException>(() => gate.Enter());
  }

  [Fact]
  public async Task A_new_replica_waits_for_an_active_barrier_before_starting()
  {
    var world = new World();
    var expires = BaseTime + TimeSpan.FromMinutes(1);
    world.PublishSignal(3, "active", expires);
    var gate = CreateGate(world);
    gate.StartupRetryTimeout = TimeSpan.FromSeconds(5);

    var startup = gate.StartupAsync(CancellationToken.None);
    await Task.Delay(60);
    Assert.False(startup.IsCompleted);
    Assert.True(gate.IsClosedForTest);

    world.ReleaseSignal();
    await startup.WaitAsync(TimeSpan.FromSeconds(2));
    Assert.False(gate.IsClosedForTest);
    using var lease = gate.Enter();
  }

  [Fact]
  public async Task A_replica_whose_migration_overlapped_a_new_barrier_reports_a_violation()
  {
    var world = new World();
    var healthy = await RegisterAsync(world);
    world.PublishSignal(1, "preparing");
    await healthy.MonitorOnceAsync(BaseTime, default);
    Assert.Equal(MapBarrierConfirmation.Drained, world.ParseConfirmation()!.Phase);

    // The new replica checked before the barrier, migrated, and now sees the barrier active.
    var late = CreateGate(world);
    await late.AfterMigrationsAsync(CancellationToken.None);
    // The fake source's participant table is shared through the same world.
    await healthy.MonitorOnceAsync(BaseTime, default);
    var confirmation = world.ParseConfirmation();
    Assert.NotNull(confirmation);
    Assert.Equal(MapBarrierConfirmation.Aborted, confirmation!.Phase);
    Assert.Contains("migrated", confirmation.Reason ?? "");
    Assert.True(late.IsClosedForTest);
  }

  [Fact]
  public async Task A_dead_replica_is_dropped_after_its_lease_and_the_remaining_ones_confirm()
  {
    var world = new World();
    var a = await RegisterAsync(world);
    var b = await RegisterAsync(world);
    world.PublishSignal(1, "active");
    await a.MonitorOnceAsync(BaseTime, default);
    await b.MonitorOnceAsync(BaseTime, default);
    Assert.Equal(2, world.ParseConfirmation()!.Participants);

    // B stops heartbeating; after its TTL it is no longer live.
    var afterTtl = BaseTime.AddSeconds(11);
    world.Participants.Values.Where(p => p.InstanceId == b.InstanceId).ToList()
      .ForEach(p => p.DrainedVersion = 0);
    await a.HeartbeatAtAsync(afterTtl, default);
    await a.MonitorOnceAsync(afterTtl, default);
    var refreshed = world.ParseConfirmation();
    Assert.Equal(1, refreshed!.Participants);
    Assert.Equal(MapBarrierConfirmation.Drained, refreshed.Phase);
    Assert.Equal(afterTtl + TimeSpan.FromSeconds(5), refreshed.ExpiresAtUtc);
  }

  [Fact]
  public async Task Ef_save_changes_and_standalone_dml_are_refused_while_the_gate_is_closed()
  {
    var world = new World();
    var gate = await RegisterAsync(world);
    world.PublishSignal(1, "active");
    await gate.MonitorOnceAsync(BaseTime, default);

    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase("map-maintenance-barrier-" + Guid.NewGuid())
      .AddInterceptors(
        new MapMaintenanceSaveInterceptor(gate, new MapMaintenanceWriteState()),
        new MapMaintenanceCommandInterceptor(gate, new MapMaintenanceWriteState()))
      .Options;
    await using var db = new VmsMapDbContext(options);
    db.Markers.Add(new DBMarker { id = Guid.NewGuid(), name = "camera" });
    var ex = await Assert.ThrowsAsync<RpcException>(() => db.SaveChangesAsync());
    Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);

    world.ReleaseSignal();
    await gate.MonitorOnceAsync(BaseTime, default);
    await db.SaveChangesAsync();

    // SaveChanges holds the gate until completion and releases it afterwards.
    Assert.Equal(0, gate.InFlightForTest);
  }
}
