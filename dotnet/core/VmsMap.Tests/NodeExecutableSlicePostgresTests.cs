using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using VmsMap.Domain;

namespace VmsMap.Tests;

/// <summary>
/// Plan 47d §1 executable map slice publication: one revision maps to one immutable byte set,
/// a losing replica returns the saved descriptor, a conflicting byte set is refused, and a newer
/// revision prunes older bytes so a fetcher of a vanished version starts over with the new one.
/// Needs PostgreSQL; skipped unless VMS_MAP_TEST_DSN is set.
/// </summary>
public class NodeExecutableSlicePostgresTests
{
  private static readonly IReadOnlyList<MapSliceInputVersion> Inputs =
    [new MapSliceInputVersion("device:camera-1", "1")];

  [Fact]
  public async Task PublishIsCasPerRevisionConflictsAreRefusedAndNewerRevisionPrunesOldBytes()
  {
    await using var connection = await MapPostgres.OpenAsync();
    if (connection is null)
      return;
    var serverId = "slice-node-" + Guid.NewGuid().ToString("N")[..10];
    var store = new NodeExecutableSliceStore(connection.Db);
    var revision1 = Encoding.UTF8.GetBytes("{\"slice\":1}");
    var revision1Again = Encoding.UTF8.GetBytes("{\"slice\":1}");
    var different = Encoding.UTF8.GetBytes("{\"slice\":\"different\"}");
    var revision2 = Encoding.UTF8.GetBytes("{\"slice\":2}");

    var published = await store.PublishAsync(serverId, 1, Inputs, revision1, CancellationToken.None);
    Assert.Equal(1UL, published.Revision);
    Assert.Equal(revision1.LongLength, published.Length);

    // A second replica loses the CAS and returns the saved descriptor and bytes.
    var loser = await store.PublishAsync(serverId, 1, Inputs, revision1Again, CancellationToken.None);
    Assert.Equal(published.Sha256, loser.Sha256);
    Assert.Equal(published.Length, loser.Length);
    var stored1 = await store.GetAsync(serverId, 1, CancellationToken.None);
    Assert.NotNull(stored1);
    Assert.Equal(revision1, stored1!.Payload);

    var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      store.PublishAsync(serverId, 1, Inputs, different, CancellationToken.None));
    Assert.Contains("already exists", conflict.Message);

    var second = await store.PublishAsync(serverId, 2, Inputs, revision2, CancellationToken.None);
    Assert.Equal(2UL, second.Revision);
    Assert.Null(await store.GetAsync(serverId, 1, CancellationToken.None));
    var stored2 = await store.GetAsync(serverId, 2, CancellationToken.None);
    Assert.Equal(revision2, stored2!.Payload);

    var stale = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      store.PublishAsync(serverId, 1, Inputs, revision1, CancellationToken.None));
    Assert.Contains("older than current", stale.Message);
  }

  [Fact]
  public async Task ServicePublishesAssemblerResultAndStoresConfirmedInputVersions()
  {
    await using var connection = await MapPostgres.OpenAsync();
    if (connection is null)
      return;
    var serverId = "slice-service-" + Guid.NewGuid().ToString("N")[..10];
    var payload = Encoding.UTF8.GetBytes("""{"rules":"fixture"}""");
    var confirmed = new List<MapSliceInputVersion>
    {
      new("armed:camera-1", "true"),
      new("device:camera-1", "2"),
    };
    var assembler = new FixtureAssembler(payload, confirmed);
    var service = new NodeExecutableSliceService(
      new NodeExecutableSliceStore(connection.Db), assembler);

    var descriptor = await service.GetOrPublishAsync(
      serverId, [new MapSliceInputVersion("device:camera-1", "2")], CancellationToken.None);
    Assert.Equal(7UL, descriptor.Revision);
    Assert.Equal(confirmed, descriptor.InputVersions);
    var stored = await service.FindAsync(serverId, 7, CancellationToken.None);
    Assert.NotNull(stored);
    Assert.Equal(payload, stored!.Payload);
    Assert.Equal(1, assembler.Calls);
  }

  private sealed class FixtureAssembler(
    byte[] payload, IReadOnlyList<MapSliceInputVersion> confirmed) : INodeExecutableSliceAssembler
  {
    public int Calls { get; private set; }

    public Task<NodeExecutableSliceAssembly> AssembleAsync(
      string serverId, IReadOnlyList<MapSliceInputVersion> inputVersions, CancellationToken ct)
    {
      Calls++;
      return Task.FromResult(new NodeExecutableSliceAssembly(7, confirmed, payload));
    }
  }
}
