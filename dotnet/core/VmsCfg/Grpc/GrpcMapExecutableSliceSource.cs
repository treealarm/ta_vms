using Grpc.Core;
using VmsMapProto = Vms.Map;

namespace VmsCfg;

/// <summary>
/// Production client for the VmsMap executable slice API. The map owner publishes immutable
/// revisions; a NotFound while fetching parts means the revision was pruned and restarts the
/// Site assembly with a newer one.
/// </summary>
internal sealed class GrpcMapExecutableSliceSource(VmsMapProto.MapService.MapServiceClient client)
  : IMapExecutableSliceSource
{
  public async Task<MapExecutableSliceInfo> GetSliceAsync(
    string serverId, IReadOnlyList<MapInputVersion> inputVersions, CancellationToken ct)
  {
    var request = new VmsMapProto.GetNodeExecutableSliceRequest { ServerId = serverId };
    request.InputVersions.AddRange(inputVersions.Select(v => new VmsMapProto.MapInputVersion
    {
      Name = v.Name,
      Version = v.Version,
    }));
    var reply = await client.GetNodeExecutableSliceAsync(request, cancellationToken: ct);
    return new MapExecutableSliceInfo(
      reply.ServerId,
      reply.Revision,
      reply.InputVersions.Select(v => new MapInputVersion(v.Name, v.Version)).ToList(),
      (long)reply.Length,
      reply.Sha256);
  }

  public async IAsyncEnumerable<MapExecutableSlicePart> FetchAsync(
    string serverId, ulong revision,
    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
  {
    using var call = client.FetchNodeExecutableSlice(
      new VmsMapProto.FetchNodeExecutableSliceRequest { ServerId = serverId, Revision = revision },
      cancellationToken: ct);
    var stream = call.ResponseStream;
    while (true)
    {
      try
      {
        if (!await stream.MoveNext(ct))
          yield break;
      }
      catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
      {
        throw new MapSliceVersionMissingException(ex.Status.Detail);
      }
      var chunk = stream.Current;
      yield return new MapExecutableSlicePart(
        (long)chunk.Offset, (long)chunk.TotalLength, chunk.Data.ToByteArray());
    }
  }
}
