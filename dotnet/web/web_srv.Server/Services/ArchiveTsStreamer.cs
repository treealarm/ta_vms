using System.Runtime.CompilerServices;
using Dapr.Client;
using Grpc.Core;
using Vms.Fs;

namespace web_srv;

public sealed class ArchiveTsStreamer(ServerPairRegistry registry) : IArchiveTsStreamer
{
  private static readonly TimeSpan StatTimeout = TimeSpan.FromSeconds(5);

  public async Task<ArchiveStreamResult> OpenAsync(
    string clipUid, ulong offset, ulong length, string? rangeHeader, CancellationToken ct)
  {
    // The clip UID, not a path, selects the historical owner: every allowed FS pair is asked by
    // UID (bounded fan-out), and only the answering Node resolves the file path for stat and read.
    var lookup = await registry.FanOutFsAsync(
      (c, o) => c.GetRecordingByUidAsync(
        new GetRecordingByUidRequest { ClipUids = { clipUid } }, o).ResponseAsync, ct);
    var owners = lookup.Results
      .Where(r => r.Value.Recordings.Any(rec => ClipMatches(rec.ClipUid, clipUid)))
      .ToList();

    if (owners.Count == 0)
    {
      if (!lookup.Complete)
        return new ArchiveStreamResult.Error("archive owner lookup was incomplete");
      return new ArchiveStreamResult.NotFound("clip not found");
    }
    if (owners.Count > 1)
      return new ArchiveStreamResult.Error("clip is owned by more than one archive source");

    var ownerHit = owners[0];
    var owner = ownerHit.Client;
    StatArchiveTsResponse stat;
    try
    {
      stat = await owner.StatArchiveTsAsync(
        new StatArchiveTsRequest { ClipUid = clipUid },
        new CallOptions(deadline: DateTime.UtcNow.Add(StatTimeout), cancellationToken: ct));
    }
    catch (RpcException ex)
    {
      return ex.StatusCode == StatusCode.NotFound
        ? new ArchiveStreamResult.NotFound(ex.Status.Detail)
        : new ArchiveStreamResult.Error(ex.Status.Detail);
    }

    if (!stat.Exists)
      return new ArchiveStreamResult.NotFound("clip not found");

    var fileSize = stat.SizeBytes;
    if (offset > fileSize)
      return new ArchiveStreamResult.BadRequest("offset past end of file");

    var maxFromBase = fileSize - offset;
    var entityLen = length > 0 ? Math.Min(length, maxFromBase) : maxFromBase;

    var httpRange = ParseHttpRange(rangeHeader, entityLen);

    var req = new ReadArchiveTsRequest { ClipUid = clipUid };
    if (httpRange is not null)
    {
      req.Offset = offset + httpRange.Start;
      req.Length = httpRange.Length;
    }
    else
    {
      req.Offset = offset;
      if (length > 0)
        req.Length = entityLen;
    }

    RangeInfo? range = httpRange is not null ? new RangeInfo(httpRange.Start, httpRange.Length, entityLen) : null;
    var contentLength = (long)(httpRange?.Length ?? entityLen);

    var contentType = string.IsNullOrWhiteSpace(stat.ContentType)
      ? ContentType(stat.FilePath)
      : stat.ContentType;
    return new ArchiveStreamResult.Ok(contentType, contentLength, range, StreamChunksAsync(owner, req, ct));
  }

  private static bool ClipMatches(string? left, string? right) =>
    Guid.TryParse(left, out var a) && Guid.TryParse(right, out var b) ? a == b
      : string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

  private static async IAsyncEnumerable<ReadOnlyMemory<byte>> StreamChunksAsync(
    FsService.FsServiceClient fsClient,
    ReadArchiveTsRequest req,
    [EnumeratorCancellation] CancellationToken ct)
  {
    using var call = fsClient.ReadArchiveTs(req, cancellationToken: ct);
    var stream = call.ResponseStream;
    while (await stream.MoveNext(ct))
    {
      var chunk = stream.Current;
      if (chunk.Data.Length > 0)
        yield return chunk.Data.Memory;
    }
  }

  private static string ContentType(string filePath) =>
    filePath.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ? "video/x-matroska" :
    filePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? "video/mp4" :
    "video/mp2t";

  private static HttpRange? ParseHttpRange(string? hdr, ulong entityLen)
  {
    hdr = hdr?.Trim() ?? "";
    if (hdr.Length == 0 || entityLen == 0)
      return null;
    const string prefix = "bytes=";
    if (!hdr.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
      return null;

    var s = hdr.AsSpan(prefix.Length).Trim();
    var comma = s.IndexOf(',');
    if (comma >= 0)
      s = s[..comma].Trim();

    var dash = s.IndexOf('-');
    if (dash < 0)
      return null;

    var startStr = s[..dash].Trim();
    var endStr = s[(dash + 1)..].Trim();
    if (startStr.Length == 0)
      return null;

    if (!ulong.TryParse(startStr, out var start) || start >= entityLen)
      return null;

    ulong rngLen;
    if (endStr.Length == 0)
      rngLen = entityLen - start;
    else
    {
      if (!ulong.TryParse(endStr, out var end) || end < start || end >= entityLen)
        return null;
      rngLen = end - start + 1;
    }

    return new HttpRange(start, rngLen);
  }
}
