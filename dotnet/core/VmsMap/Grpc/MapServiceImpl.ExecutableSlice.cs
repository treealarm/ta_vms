using Google.Protobuf;
using Grpc.Core;
using VmsMap.Domain;
using MapProto = Vms.Map;

namespace VmsMap.Grpc;

public partial class MapServiceImpl
{
  private const int ExecutableSliceChunkBytes = 1024 * 1024;

  public override async Task<MapProto.NodeExecutableSliceDescriptor> GetNodeExecutableSlice(
    MapProto.GetNodeExecutableSliceRequest request, ServerCallContext context)
  {
    if (_executableSlices is null)
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition,
        "node executable slice assembly is connected in plan 47e"));
    if (string.IsNullOrWhiteSpace(request.ServerId))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "server_id is required"));
    try
    {
      var descriptor = await _executableSlices.GetOrPublishAsync(
        request.ServerId.Trim(),
        request.InputVersions.Select(v => new MapSliceInputVersion(v.Name, v.Version)).ToList(),
        context.CancellationToken);
      var response = new MapProto.NodeExecutableSliceDescriptor
      {
        ServerId = descriptor.ServerId,
        Revision = descriptor.Revision,
        Length = (ulong)descriptor.Length,
        Sha256 = descriptor.Sha256,
      };
      response.InputVersions.AddRange(descriptor.InputVersions.Select(v => new MapProto.MapInputVersion
      {
        Name = v.Name,
        Version = v.Version,
      }));
      return response;
    }
    catch (InvalidOperationException ex)
    {
      throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
    }
  }

  public override async Task FetchNodeExecutableSlice(
    MapProto.FetchNodeExecutableSliceRequest request,
    IServerStreamWriter<MapProto.NodeExecutableSliceChunk> responseStream,
    ServerCallContext context)
  {
    if (_executableSlices is null)
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition,
        "node executable slice assembly is connected in plan 47e"));
    if (string.IsNullOrWhiteSpace(request.ServerId) || request.Revision == 0 ||
        request.Revision > long.MaxValue)
      throw new RpcException(new Status(StatusCode.InvalidArgument, "invalid slice scope"));
    var stored = await _executableSlices.FindAsync(
      request.ServerId.Trim(), request.Revision, context.CancellationToken);
    if (stored is null)
      throw new RpcException(new Status(
        StatusCode.NotFound,
        $"node executable slice '{request.ServerId}' revision {request.Revision} is no longer available"));

    var payload = stored.Payload;
    var ct = context.CancellationToken;
    for (long offset = 0; offset < payload.LongLength; offset += ExecutableSliceChunkBytes)
    {
      ct.ThrowIfCancellationRequested();
      var count = (int)Math.Min(ExecutableSliceChunkBytes, payload.LongLength - offset);
      await responseStream.WriteAsync(new MapProto.NodeExecutableSliceChunk
      {
        Data = ByteString.CopyFrom(payload, (int)offset, count),
        Offset = (ulong)offset,
        TotalLength = (ulong)payload.LongLength,
      }, ct);
    }
  }
}
