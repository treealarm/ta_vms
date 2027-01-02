using System.Text.Json;
using System.Text.Json.Serialization;

namespace VmsJournal;

/// <summary>
/// The executable map slice carried inside a Node configuration artifact (plan 47d §1, 47e §2).
/// VmsMap assembles it from its own resolver and rules; the Node never receives the map tree, only
/// the computed arming state and the ordered boundaries at which it changes.
/// </summary>
public sealed record MapSliceDocument
{
  public const int CurrentSchemaVersion = 1;

  public int SchemaVersion { get; init; } = CurrentSchemaVersion;
  public string ServerId { get; init; } = string.Empty;
  public MapSliceArmingPlan Arming { get; init; } = new();
  /// <summary>
  /// The identity of every device part the map holds for this node's devices: the local rule
  /// handler resolves subscription selectors and journal-like facts to map object ids without
  /// ever receiving the map tree.
  /// </summary>
  public IReadOnlyList<MapSliceDevicePart> Parts { get; init; } = [];
}

/// <summary>One map node standing for a device part, as a computed identity only.</summary>
public sealed record MapSliceDevicePart
{
  public string ObjectId { get; init; } = string.Empty;
  public string SourceKind { get; init; } = string.Empty;
  public string SourceId { get; init; } = string.Empty;
  public string PartKind { get; init; } = string.Empty;
  public string PartToken { get; init; } = string.Empty;
}

public sealed record MapSliceArmingPlan
{
  public IReadOnlyList<MapSliceArmingSubject> Subjects { get; init; } = [];
  public IReadOnlyList<MapSliceArmingTransition> Transitions { get; init; } = [];
}

public sealed record MapSliceArmingSubject
{
  public string ObjectId { get; init; } = string.Empty;
  public string SourceKind { get; init; } = string.Empty;
  public string SourceId { get; init; } = string.Empty;
  public string PartKind { get; init; } = string.Empty;
  public string PartToken { get; init; } = string.Empty;
  public bool Armed { get; init; }
  public string Mode { get; init; } = "inherit";
  public string Source { get; init; } = "none";
  public string SourceObjectId { get; init; } = string.Empty;
  public bool Bypassed { get; init; }
  public DateTime? BypassUntil { get; init; }
  /// <summary>The input's alarm rule computed by the map: whether its condition raises and which contact is the trigger.</summary>
  public bool AlarmEnabled { get; init; }
  public string? TriggerOn { get; init; }
}

public sealed record MapSliceArmingTransition
{
  public string ObjectId { get; init; } = string.Empty;
  public string SourceKind { get; init; } = string.Empty;
  public string SourceId { get; init; } = string.Empty;
  public string PartKind { get; init; } = string.Empty;
  public string PartToken { get; init; } = string.Empty;
  public DateTime At { get; init; }
  public bool Armed { get; init; }
  public string Mode { get; init; } = "inherit";
  public string Source { get; init; } = "none";
  public string SourceObjectId { get; init; } = string.Empty;
  public bool Bypassed { get; init; }
  public DateTime? BypassUntil { get; init; }
  public IReadOnlyList<string> ReasonObjectIds { get; init; } = [];
}

public static class MapSliceCodec
{
  public static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    PropertyNameCaseInsensitive = true,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
  };

  public static readonly IReadOnlyList<string> KnownModes = ["inherit", "armed", "disarmed"];
  public static readonly IReadOnlyList<string> KnownSources =
    ["explicit", "space", "camera", "none"];

  public static byte[] Serialize(MapSliceDocument document) =>
    JsonSerializer.SerializeToUtf8Bytes(Normalize(document), Json);

  public static MapSliceDocument Deserialize(byte[] payload)
  {
    MapSliceDocument? document;
    try
    {
      document = JsonSerializer.Deserialize<MapSliceDocument>(payload, Json);
    }
    catch (JsonException ex)
    {
      throw new InvalidDataException($"map slice payload is not valid JSON: {ex.Message}", ex);
    }
    if (document is null)
      throw new InvalidDataException("map slice payload is empty");
    return Normalize(document);
  }

  public static void Validate(MapSliceDocument document)
  {
    if (document.SchemaVersion != MapSliceDocument.CurrentSchemaVersion)
      throw new InvalidDataException(
        $"map slice schema_version {document.SchemaVersion} is not supported");
    if (string.IsNullOrWhiteSpace(document.ServerId))
      throw new InvalidDataException("map slice server_id is missing");

    var parts = new Dictionary<string, MapSliceDevicePart>(StringComparer.Ordinal);
    foreach (var part in document.Parts)
    {
      ValidateIdentity(part.ObjectId, part.SourceKind, part.SourceId, part.PartKind);
      if (!parts.TryAdd(part.ObjectId, part))
        throw new InvalidDataException(
          $"map slice lists device part '{part.ObjectId}' more than once");
    }

    var subjects = new Dictionary<string, MapSliceArmingSubject>(StringComparer.Ordinal);
    foreach (var subject in document.Arming.Subjects)
    {
      ValidateIdentity(subject.ObjectId, subject.SourceKind, subject.SourceId, subject.PartKind);
      if (!subjects.TryAdd(subject.ObjectId, subject))
        throw new InvalidDataException(
          $"map slice lists arming subject '{subject.ObjectId}' more than once");
      ValidateState(subject.Mode, subject.Source);
      ValidateUtc(subject.BypassUntil, "subject bypass_until");
      if (subject.TriggerOn is not (null or "" or "open" or "closed"))
        throw new InvalidDataException(
          $"map slice subject '{subject.ObjectId}' has unknown trigger_on '{subject.TriggerOn}'");
      if (parts.TryGetValue(subject.ObjectId, out var part) &&
          (!string.Equals(part.SourceKind, subject.SourceKind, StringComparison.Ordinal) ||
           !string.Equals(part.SourceId, subject.SourceId, StringComparison.Ordinal) ||
           !string.Equals(part.PartKind, subject.PartKind, StringComparison.Ordinal) ||
           !string.Equals(part.PartToken, subject.PartToken, StringComparison.Ordinal)))
        throw new InvalidDataException(
          $"map slice subject '{subject.ObjectId}' disagrees with its device part identity");
    }

    foreach (var transition in document.Arming.Transitions)
    {
      ValidateIdentity(
        transition.ObjectId, transition.SourceKind, transition.SourceId, transition.PartKind);
      if (!subjects.TryGetValue(transition.ObjectId, out var subject))
        throw new InvalidDataException(
          $"map slice transition names unknown arming subject '{transition.ObjectId}'");
      if (!string.Equals(subject.SourceKind, transition.SourceKind, StringComparison.Ordinal) ||
          !string.Equals(subject.SourceId, transition.SourceId, StringComparison.Ordinal) ||
          !string.Equals(subject.PartKind, transition.PartKind, StringComparison.Ordinal) ||
          !string.Equals(subject.PartToken, transition.PartToken, StringComparison.Ordinal))
        throw new InvalidDataException(
          $"map slice transition identity does not match subject '{transition.ObjectId}'");
      if (transition.At == default)
        throw new InvalidDataException("map slice transition has no boundary time");
      ValidateUtc(transition.At, "transition at");
      ValidateUtc(transition.BypassUntil, "transition bypass_until");
      ValidateState(transition.Mode, transition.Source);
      foreach (var reason in transition.ReasonObjectIds)
      {
        if (string.IsNullOrWhiteSpace(reason))
          throw new InvalidDataException("map slice transition has an empty reason object id");
      }
    }
  }

  private static void ValidateIdentity(
    string objectId, string sourceKind, string sourceId, string partKind)
  {
    if (string.IsNullOrWhiteSpace(objectId))
      throw new InvalidDataException("map slice arming subject has no object_id");
    if (string.IsNullOrWhiteSpace(sourceKind))
      throw new InvalidDataException($"map slice subject '{objectId}' has no source_kind");
    if (string.IsNullOrWhiteSpace(sourceId))
      throw new InvalidDataException($"map slice subject '{objectId}' has no source_id");
    if (string.IsNullOrWhiteSpace(partKind))
      throw new InvalidDataException($"map slice subject '{objectId}' has no part_kind");
  }

  private static void ValidateState(string mode, string source)
  {
    if (!KnownModes.Contains(mode, StringComparer.Ordinal))
      throw new InvalidDataException($"map slice arming mode '{mode}' is unknown");
    if (!KnownSources.Contains(source, StringComparer.Ordinal))
      throw new InvalidDataException($"map slice arming source '{source}' is unknown");
  }

  private static void ValidateUtc(DateTime? value, string what)
  {
    if (value is { Kind: not DateTimeKind.Utc })
      throw new InvalidDataException($"map slice {what} is not a UTC time");
  }

  private static MapSliceDocument Normalize(MapSliceDocument document) => document with
  {
    Parts = document.Parts
      .OrderBy(p => p.ObjectId, StringComparer.Ordinal)
      .ToList(),
    Arming = document.Arming with
    {
      Subjects = document.Arming.Subjects
        .OrderBy(s => s.ObjectId, StringComparer.Ordinal)
        .Select(s => s with
        {
          BypassUntil = NormalizeUtc(s.BypassUntil),
          TriggerOn = string.IsNullOrWhiteSpace(s.TriggerOn) ? null : s.TriggerOn,
        })
        .ToList(),
      Transitions = document.Arming.Transitions
        .OrderBy(t => t.At)
        .ThenBy(t => t.ObjectId, StringComparer.Ordinal)
        .Select(t => t with
        {
          At = NormalizeUtc(t.At)!.Value,
          BypassUntil = NormalizeUtc(t.BypassUntil),
          ReasonObjectIds = t.ReasonObjectIds
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList(),
        })
        .ToList(),
    },
  };

  private static DateTime? NormalizeUtc(DateTime? value) => value switch
  {
    null => null,
    { Kind: DateTimeKind.Utc } utc => utc,
    { Kind: DateTimeKind.Unspecified } unspecified =>
      DateTime.SpecifyKind(unspecified, DateTimeKind.Utc),
    { } local => local.ToUniversalTime(),
  };
}
