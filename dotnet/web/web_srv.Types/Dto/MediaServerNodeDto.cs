namespace web_srv.Types.Dto
{
  public record MediaServerNodeDto
  {
    required public string ServerId { get; init; }
    public string Status { get; init; } = "online";
    public string? FsId { get; init; }
    // The VmsOnvif instance that shares this node's camera network. The device tree matches it
    // against a builtin instance's app id to find the server a camera belongs to.
    public string OnvifId { get; init; } = string.Empty;
    // The node's default MediaMTX destination, or empty; cameras without an override inherit it.
    public string MediaMtxServerId { get; init; } = string.Empty;
  }
}
