namespace VmsMap.Db;

public sealed class DBNodeExecutableSlice
{
  public string server_id { get; set; } = string.Empty;
  public long revision { get; set; }
  public string input_versions { get; set; } = "[]";
  public string sha256 { get; set; } = string.Empty;
  public long length { get; set; }
  public byte[] payload { get; set; } = [];
}
