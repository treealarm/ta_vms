using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VmsJournal;

namespace VmsCfg;

/// <summary>
/// Compiles the subscriptions a Node can evaluate on its own into the local rules carried by
/// its config artifact (plan 47e §3.2): transitions of its digital inputs and fire panel zones
/// acting with <c>retain_recording</c> on its own cameras. The map slice supplies the computed
/// part identities, arming conditions and input polarities; VmsCfg supplies the subscriptions and
/// targets. Anything a Node cannot evaluate here — another node's camera, a relay, a map action,
/// a non-input event or a selector over a field the local facts do not carry — stays Site-only.
/// </summary>
public static class LocalReactionCompiler
{
  internal const string DigitalInputPartKind = "digital_input";
  internal const string ZonePartKind = "zone";
  internal const string FirePanelSourceKind = "fire_panel";

  internal static readonly HashSet<string> SensorEventProps = new(StringComparer.Ordinal)
  {
    "source_kind", "source_id", "camera_id", "part_kind", "token", "polarity_known",
    "contact", "observed_at",
  };

  internal static readonly HashSet<string> DeviceStateEventProps = new(StringComparer.Ordinal)
  {
    "source_kind", "source_id", "part_kind", "token", "state",
  };

  public static async Task<IReadOnlyList<LocalReaction>> CompileAsync(
    VmsCfgDbContext db,
    IReadOnlyCollection<string> nodeCameraIds,
    MapSliceDocument? mapSlice,
    CancellationToken ct)
  {
    if (mapSlice is null)
      return [];
    var cameras = nodeCameraIds.ToHashSet(StringComparer.Ordinal);
    var rows = await db.EventSubscriptions.AsNoTracking()
      .Include(s => s.Actions)
      .Where(s => s.Enabled)
      .OrderBy(s => s.Id)
      .ToListAsync(ct);

    var reactions = new List<LocalReaction>();
    foreach (var row in rows)
    {
      var compiled = Compile(row, cameras, mapSlice);
      if (compiled is not null)
        reactions.Add(compiled);
    }
    return reactions;
  }

  private static LocalReaction? Compile(
    DbEventSubscription row, HashSet<string> nodeCameras, MapSliceDocument mapSlice)
  {
    if (row.EventName is not (LocalReactionEvents.Sensor or LocalReactionEvents.DeviceState))
      return null;
    if (row.CooldownMs < 0)
      return null;

    LocalReactionSelector selector;
    try
    {
      selector = SubscriptionJson.ParseSelector(row.SourceFilter);
    }
    catch (JsonException)
    {
      return null;
    }
    if (selector.MinConfidence is not null)
      return null;

    var parts = mapSlice.Parts.ToDictionary(p => p.ObjectId, StringComparer.Ordinal);
    if (row.EventName == LocalReactionEvents.Sensor)
    {
      if (selector.Kinds.Any(kind => !string.Equals(kind, DigitalInputPartKind, StringComparison.Ordinal)))
        return null;
      foreach (var objectId in selector.ObjectIds)
      {
        if (!parts.TryGetValue(objectId, out var part) ||
            part.PartKind != DigitalInputPartKind ||
            part.SourceKind != "camera")
          return null;
      }
      if (selector.CameraIds.Any(camera => !nodeCameras.Contains(camera)))
        return null;
      if (selector.Props.Keys.Any(key => !SensorEventProps.Contains(key)))
        return null;
      if (row.ArmedCondition != EventSubscriptionRules.Any)
      {
        var subjects = mapSlice.Arming.Subjects
          .Where(s => s.PartKind == DigitalInputPartKind)
          .Select(s => s.ObjectId)
          .ToHashSet(StringComparer.Ordinal);
        if (subjects.Count == 0 || selector.ObjectIds.Any(id => !subjects.Contains(id)))
          return null;
      }
    }
    else
    {
      // Panel zone transitions carry no camera id or arming condition the slice could compute;
      // the selector must name panel zones or the panel source kind explicitly.
      if (row.ArmedCondition != EventSubscriptionRules.Any)
        return null;
      if (selector.Kinds.Count > 0 || selector.CameraIds.Count > 0)
        return null;
      foreach (var objectId in selector.ObjectIds)
      {
        if (!parts.TryGetValue(objectId, out var part) ||
            part.PartKind != ZonePartKind ||
            part.SourceKind != FirePanelSourceKind)
          return null;
      }
      var scopedToPanel = selector.ObjectIds.Count > 0 ||
        (selector.Props.TryGetValue("source_kind", out var sourceKind) &&
         string.Equals(sourceKind, FirePanelSourceKind, StringComparison.Ordinal));
      if (!scopedToPanel)
        return null;
      if (selector.Props.Keys.Any(key => !DeviceStateEventProps.Contains(key)))
        return null;
    }

    var actions = new List<LocalReactionAction>();
    foreach (var action in row.Actions.OrderBy(a => a.Position))
    {
      if (!string.Equals(action.Kind, EventSubscriptionRules.RetainRecording, StringComparison.Ordinal))
        return null;

      JsonElement parameters;
      try
      {
        parameters = SubscriptionJson.ParseObject(action.Params);
      }
      catch (JsonException)
      {
        return null;
      }
      if (parameters.ValueKind != JsonValueKind.Object ||
          !parameters.TryGetProperty("cameras", out var cameras) ||
          cameras.ValueKind != JsonValueKind.Array)
        return null;

      foreach (var item in cameras.EnumerateArray())
      {
        var camera = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        if (string.IsNullOrEmpty(camera))
          return null;
        if (string.Equals(camera, EventSubscriptionRules.SourceCamera, StringComparison.Ordinal))
        {
          // A panel zone fact carries no camera_id to resolve source_camera against.
          if (row.EventName != LocalReactionEvents.Sensor)
            return null;
          continue;
        }
        if (!nodeCameras.Contains(camera))
          return null;
      }

      actions.Add(new LocalReactionAction
      {
        Position = action.Position,
        Kind = action.Kind,
        Parameters = parameters,
      });
    }
    if (actions.Count == 0)
      return null;

    return new LocalReaction
    {
      SubscriptionId = row.Id.ToString("D"),
      Name = row.Name,
      Version = row.Version,
      EventName = row.EventName,
      ArmedCondition = row.ArmedCondition,
      CooldownMs = row.CooldownMs,
      Selector = selector,
      Actions = actions,
      Scope = LocalReactionScopes.Local,
    };
  }
}
