namespace web_srv.Types.Dto;

public class LogResponseDto
{
  public List<LogEntryDto> Logs { get; set; } = [];
  public bool HasMore { get; set; }
  // Per-logger failures (a Node logger that did not answer, or a Site logger that failed), kept
  // separate from the healthy entries so an unreachable node is visible instead of silently absent.
  public List<LogSourceFailureDto> UnavailableSources { get; set; } = [];
}

public class LogSourceFailureDto
{
  public string SourceKey { get; set; } = string.Empty;
  public string LoggerId { get; set; } = string.Empty;
  public string? ServerId { get; set; }
  public bool IsLocal { get; set; }
  public string Error { get; set; } = string.Empty;
}
