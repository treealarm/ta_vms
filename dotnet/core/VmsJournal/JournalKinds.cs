namespace VmsJournal;

/// <summary>Fact kinds carried by the 47g outbound journal.</summary>
public static class JournalFactKinds
{
  public const string RetentionEpisode = "retention.episode";
  public const string RetentionTombstone = "retention.tombstone";
  public const string SourceOutage = "source.outage";
  public const string SourceOutageTombstone = "source.outage.tombstone";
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
        JournalFactKinds.SourceOutage or JournalFactKinds.SourceOutageTombstone => Map,
      _ => throw new ArgumentOutOfRangeException(nameof(factKind), factKind, "unknown journal fact kind"),
    };

  public static bool IsKnownFactKind(string factKind) =>
    factKind is JournalFactKinds.RetentionEpisode or JournalFactKinds.RetentionTombstone or
      JournalFactKinds.SourceOutage or JournalFactKinds.SourceOutageTombstone;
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
