namespace VmsJournal;

/// <summary>Fact kinds carried by the 47g outbound journal.</summary>
public static class JournalFactKinds
{
  public const string RetentionEpisode = "retention.episode";
  public const string RetentionTombstone = "retention.tombstone";
  public const string SourceOutage = "source.outage";
  public const string SourceOutageTombstone = "source.outage.tombstone";
  // Content-free marker written by the source when storage budget exhaustion dropped facts and
  // ordinary numbering resumes. The receiver keeps the reported gap as incompleteness until an
  // operator confirms it; the missing changes themselves are not recoverable.
  public const string JournalGap = "journal.gap";
  // Plan 47e §2: history/observations sent up from a Node's local reactions and arming handler.
  // Site records it as history only and never replays a physical action (no second retention).
  public const string ReactionFact = "reaction.fact";
}

/// <summary>Receiving owner kinds: SiteLink routes every fact kind to exactly one owner.</summary>
public static class JournalReceivers
{
  public const string Map = "vmsmap";
  public const string Analytics = "vmsanalytics";
  public const string Cfg = "vmscfg";

  public static string ForFactKind(string factKind) =>
    factKind switch
    {
      JournalFactKinds.RetentionEpisode or JournalFactKinds.RetentionTombstone or
        JournalFactKinds.SourceOutage or JournalFactKinds.SourceOutageTombstone or
        JournalFactKinds.ReactionFact => Map,
      _ => throw new ArgumentOutOfRangeException(nameof(factKind), factKind, "unknown journal fact kind"),
    };

  /// <summary>
  /// Whether a fact kind may travel on a stream addressed to <paramref name="receiver"/>. The gap
  /// marker describes the stream itself, so every receiving owner accepts it on its own streams.
  /// </summary>
  public static bool AllowsFactKind(string receiver, string factKind)
  {
    if (string.Equals(factKind, JournalFactKinds.JournalGap, StringComparison.Ordinal))
      return receiver is Map or Analytics or Cfg;
    return string.Equals(ForFactKind(factKind), receiver, StringComparison.Ordinal);
  }

  public static bool IsKnownFactKind(string factKind) =>
    factKind is JournalFactKinds.RetentionEpisode or JournalFactKinds.RetentionTombstone or
      JournalFactKinds.SourceOutage or JournalFactKinds.SourceOutageTombstone or
      JournalFactKinds.JournalGap or JournalFactKinds.ReactionFact;
}

public static class JournalLimits
{
  /// <summary>At most this many facts (entries) in one batch.</summary>
  public const int MaxBatchFacts = 256;

  /// <summary>At most this many payload bytes in one batch.</summary>
  public const int MaxBatchBytes = 1024 * 1024;

  /// <summary>Facts larger than this are split into verified parts sharing the fact UUID.</summary>
  public const int MaxPartBytes = 256 * 1024;

  // Proto messages add a little framing per entry; keep a batch under the byte ceiling even when
  // the payload sizes alone fit exactly.
  public const int MaxEntryOverheadBytes = 2 * 1024;

  public static int EffectiveMaxFacts(uint requested) =>
    requested == 0 ? MaxBatchFacts : (int)Math.Min(requested, MaxBatchFacts);

  public static int EffectiveMaxBytes(uint requested) =>
    requested == 0 ? MaxBatchBytes : (int)Math.Min(requested, MaxBatchBytes);
}

public static class JournalSha256
{
  public static string Hex(byte[] data) =>
    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();

  public static string Hex(ReadOnlySpan<byte> data) =>
    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();

  public static bool IsHexDigest(string? value) =>
    value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
