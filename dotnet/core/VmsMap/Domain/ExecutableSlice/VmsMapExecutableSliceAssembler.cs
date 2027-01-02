using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VmsJournal;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain.Arming;

namespace VmsMap.Domain;

/// <summary>
/// Real 47e assembler of a Node's executable map slice: for the device ids VmsCfg asked about it
/// computes each armable part's effective arming from the map tables and the container walk, plus
/// every boundary at which that answer changes. Only the computed plan travels — never the tree.
/// </summary>
public sealed class VmsMapExecutableSliceAssembler(
  VmsMapDbContext db,
  ICameraStateSource cameraState) : INodeExecutableSliceAssembler
{
  private const string DevicePrefix = "device:";

  public async Task<NodeExecutableSliceAssembly> AssembleAsync(
    string serverId, IReadOnlyList<MapSliceInputVersion> inputVersions, CancellationToken ct)
  {
    serverId = serverId?.Trim() ?? string.Empty;
    if (serverId.Length == 0)
      throw new InvalidOperationException("server_id must not be empty");

    var confirmed = inputVersions
      .OrderBy(v => v.Name, StringComparer.Ordinal)
      .ThenBy(v => v.Version, StringComparer.Ordinal)
      .Select(v => new MapSliceInputVersion(v.Name, v.Version))
      .ToList();
    var sourceIds = confirmed
      .Where(v => v.Name.StartsWith(DevicePrefix, StringComparison.Ordinal))
      .Select(v => v.Name[DevicePrefix.Length..])
      .Where(id => !string.IsNullOrWhiteSpace(id))
      .Distinct(StringComparer.Ordinal)
      .OrderBy(id => id, StringComparer.Ordinal)
      .ToList();

    var (plan, parts) = sourceIds.Count == 0
      ? (new MapSliceArmingPlan(), new List<MapSliceDevicePart>())
      : await BuildArmingPlanAsync(sourceIds, ct);

    var document = new MapSliceDocument
    {
      SchemaVersion = MapSliceDocument.CurrentSchemaVersion,
      ServerId = serverId,
      Arming = plan,
      Parts = parts,
    };
    MapSliceCodec.Validate(document);
    var payload = MapSliceCodec.Serialize(document);
    var revision = await AllocateRevisionAsync(serverId, confirmed, payload, ct);
    return new NodeExecutableSliceAssembly(revision, confirmed, payload);
  }

  private async Task<(MapSliceArmingPlan Plan, IReadOnlyList<MapSliceDevicePart> Parts)>
    BuildArmingPlanAsync(IReadOnlyList<string> sourceIds, CancellationToken ct)
  {
    var allNodes = await db.DeviceNodes.AsNoTracking()
      .Where(n => sourceIds.Contains(n.source_id))
      .OrderBy(n => n.source_id)
      .ThenBy(n => n.part_kind)
      .ThenBy(n => n.part_token)
      .ToListAsync(ct);
    if (allNodes.Count == 0)
      return (new MapSliceArmingPlan(), []);

    var parts = allNodes.Select(n => new MapSliceDevicePart
    {
      ObjectId = Utils.ConvertGuidToObjectId(n.object_id),
      SourceKind = n.source_kind,
      SourceId = n.source_id,
      PartKind = n.part_kind,
      PartToken = n.part_token ?? string.Empty,
    }).ToList();

    var nodes = allNodes
      .Where(n => n.part_kind == DeviceObjectId.DevicePart ||
                  n.part_kind == DeviceObjectId.DigitalInputPart)
      .ToList();
    if (nodes.Count == 0)
      return (new MapSliceArmingPlan(), parts);

    var subjectGuids = nodes.Select(n => n.object_id).Distinct().ToList();
    var settings = await db.DeviceObjectSettings.AsNoTracking()
      .Where(s => subjectGuids.Contains(s.object_id))
      .ToListAsync(ct);
    var settingsByGuid = settings.ToDictionary(s => s.object_id);

    var subjectRows = nodes.Select(node =>
    {
      settingsByGuid.TryGetValue(node.object_id, out var row);
      return new ExecutableSlice.ArmingPlanSubjectRow(
        ObjectId: Utils.ConvertGuidToObjectId(node.object_id),
        SourceKind: node.source_kind,
        SourceId: node.source_id,
        PartKind: node.part_kind,
        PartToken: node.part_token ?? string.Empty,
        Mode: row?.arm_mode ?? ArmMode.Inherit,
        BypassUntil: row?.bypass_until,
        RestoreMode: row?.restore_mode,
        AlarmEnabled: row?.alarm_enabled ?? false,
        TriggerOn: row?.trigger_on);
    }).ToList();

    var chains = await LoadSpaceChainsAsync(sourceIds, ct);
    var states = await cameraState.GetStatesAsync(sourceIds, ct);
    var flags = sourceIds.ToDictionary(
      id => id,
      id => states.TryGetValue(id, out var state) && state.Armed,
      StringComparer.Ordinal);
    return (ExecutableSlice.ArmingPlanBuilder.Build(subjectRows, chains, flags), parts);
  }

  /// <summary>
  /// Walks up from each device's reference replica, nearest space first, reading the arming row at
  /// every level. One query per tree level covers every device still looking, as the resolver's
  /// own walk does.
  /// </summary>
  private async Task<Dictionary<string, IReadOnlyList<ExecutableSlice.ArmingPlanContainerRow>>>
    LoadSpaceChainsAsync(IReadOnlyList<string> sourceIds, CancellationToken ct)
  {
    var chains = new Dictionary<string, List<ExecutableSlice.ArmingPlanContainerRow>>(
      StringComparer.Ordinal);
    var references = await db.DevicePlacements.AsNoTracking()
      .Where(p => sourceIds.Contains(p.device_id) && p.is_reference)
      .Select(p => new { p.device_id, p.object_id })
      .ToListAsync(ct);
    if (references.Count == 0)
      return new Dictionary<string, IReadOnlyList<ExecutableSlice.ArmingPlanContainerRow>>(
        StringComparer.Ordinal);

    var replicaIds = references.Select(r => r.object_id).Distinct().ToList();
    var replicaParents = await db.Markers.AsNoTracking()
      .Where(m => replicaIds.Contains(m.id))
      .Select(m => new { m.id, m.parent_id })
      .ToListAsync(ct);
    var parentOfReplica = replicaParents
      .Where(m => m.parent_id.HasValue)
      .ToDictionary(m => m.id, m => m.parent_id!.Value);

    var current = new Dictionary<string, Guid>(StringComparer.Ordinal);
    var visited = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
    foreach (var reference in references)
    {
      if (!parentOfReplica.TryGetValue(reference.object_id, out var space))
        continue;
      if (current.ContainsKey(reference.device_id))
        continue;
      current[reference.device_id] = space;
      visited[reference.device_id] = [space];
      chains[reference.device_id] = [];
    }

    while (current.Count > 0)
    {
      var level = current.Values.Distinct().ToList();
      var armings = await db.ObjectArming.AsNoTracking()
        .Where(a => level.Contains(a.object_id))
        .ToListAsync(ct);
      var armingByNode = armings.ToDictionary(a => a.object_id);

      var nextIds = new List<string>();
      foreach (var (sourceId, nodeId) in current)
      {
        armingByNode.TryGetValue(nodeId, out var row);
        chains[sourceId].Add(new ExecutableSlice.ArmingPlanContainerRow(
          Utils.ConvertGuidToObjectId(nodeId),
          row?.armed,
          row?.bypass_until,
          row?.restore_mode));
        nextIds.Add(sourceId);
      }

      var stillLooking = current.Values.Distinct().ToList();
      var links = await db.Markers.AsNoTracking()
        .Where(m => stillLooking.Contains(m.id))
        .Select(m => new { m.id, m.parent_id })
        .ToListAsync(ct);
      var nextOf = links
        .Where(l => l.parent_id.HasValue)
        .ToDictionary(l => l.id, l => l.parent_id!.Value);

      foreach (var sourceId in nextIds)
      {
        var nodeId = current[sourceId];
        if (nextOf.TryGetValue(nodeId, out var parent) && visited[sourceId].Add(parent))
          current[sourceId] = parent;
        else
          current.Remove(sourceId);
      }
    }

    return chains.ToDictionary(
      kv => kv.Key,
      kv => (IReadOnlyList<ExecutableSlice.ArmingPlanContainerRow>)kv.Value,
      StringComparer.Ordinal);
  }

  /// <summary>
  /// Same immutable revision for the same payload and input versions, a new one otherwise. The
  /// store's publish is the conflict point; a racing replica that lost re-assembles and retries.
  /// </summary>
  private async Task<ulong> AllocateRevisionAsync(
    string serverId, IReadOnlyList<MapSliceInputVersion> confirmed, byte[] payload,
    CancellationToken ct)
  {
    var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    var latest = await db.NodeExecutableSlices.AsNoTracking()
      .Where(s => s.server_id == serverId)
      .OrderByDescending(s => s.revision)
      .FirstOrDefaultAsync(ct);
    if (latest is null)
      return 1;
    if (latest.revision == long.MaxValue)
      throw new InvalidOperationException($"map slice revision for '{serverId}' is exhausted");
    if (string.Equals(latest.sha256, sha, StringComparison.Ordinal) &&
        latest.length == payload.LongLength &&
        SameVersions(ParseInputVersions(latest.input_versions), confirmed))
      return (ulong)latest.revision;
    return (ulong)(latest.revision + 1);
  }

  private static IReadOnlyList<MapSliceInputVersion> ParseInputVersions(string json)
  {
    if (string.IsNullOrWhiteSpace(json))
      return [];
    return JsonSerializer.Deserialize<List<MapSliceInputVersion>>(json, MapSliceCodec.Json) ?? [];
  }

  private static bool SameVersions(
    IReadOnlyList<MapSliceInputVersion> left, IReadOnlyList<MapSliceInputVersion> right)
  {
    if (left.Count != right.Count)
      return false;
    for (var i = 0; i < left.Count; i++)
    {
      if (!string.Equals(left[i].Name, right[i].Name, StringComparison.Ordinal) ||
          !string.Equals(left[i].Version, right[i].Version, StringComparison.Ordinal))
        return false;
    }
    return true;
  }
}
