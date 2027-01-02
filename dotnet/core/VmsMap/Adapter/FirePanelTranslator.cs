using Microsoft.EntityFrameworkCore;
using VmsMap.Db;
using VmsJournal;
using VmsMap.Domain;

namespace VmsMap.Adapter
{
  /// <summary>
  /// The fire semantics of a panel snapshot. The tree, the parts, the cursors, the states, the
  /// features and the fault of a vanished zone are the generic translator's work; this one adds
  /// only what a fire panel means: it reconciles the fire alarm rows from the zone states, and
  /// clears FIRE_* from a zone the panel no longer lists while leaving its open alarm row alone.
  /// </summary>
  /// <remarks>
  /// An unreachable panel changes nothing here: losing the connection is not the condition
  /// clearing. A zone reported with a value the profile does not know keeps its alarm row too —
  /// "we do not know" is not NORM.
  /// </remarks>
  internal sealed class FirePanelTranslator(
    VmsMapDbContext db,
    GenericDeviceTranslator generic,
    FireAlarmService alarms,
    ObjectStateWriter states)
  {
    public const string Kind = DeviceObjectId.FirePanelSource;
    public const string Integration = "bacnet";

    public const string Norm = FirePanelStates.Norm;
    public const string FireAlarm = FirePanelStates.FireAlarm;
    public const string FirePrealarm = FirePanelStates.FirePrealarm;
    public const string FireFault = FirePanelStates.FireFault;

    /// <summary>
    /// Whether a message belongs to this translator. The pair is the key: the same kind served by
    /// another integration keeps the generic path. An empty integration is the unchecked test
    /// path, which has no catalog summary to ask.
    /// </summary>
    public static bool Handles(string? kind, string? integration) =>
      string.Equals(kind, Kind, StringComparison.Ordinal)
      && (string.IsNullOrEmpty(integration)
          || string.Equals(integration, Integration, StringComparison.Ordinal));

    public static bool IsKnown(string? state) => FirePanelStates.IsKnown(state);

    /// <summary>
    /// The descriptor the unchecked test path uses: the same state vocabulary the manifest
    /// declares, so a test snapshot resolves its codes instead of showing UNKNOWN.
    /// </summary>
    internal static Vms.Cfg.DeviceKindDescriptor DescribeKind()
    {
      var descriptor = new Vms.Cfg.DeviceKindDescriptor
      {
        Kind = Kind,
        Integration = Integration,
        ConfigStorage = "generic",
      };
      descriptor.States.Add(new Vms.Cfg.StateDescriptor { Code = Norm, Class = "normal" });
      descriptor.States.Add(new Vms.Cfg.StateDescriptor { Code = FireAlarm, Class = "alarm" });
      descriptor.States.Add(new Vms.Cfg.StateDescriptor { Code = FirePrealarm, Class = "warning" });
      descriptor.States.Add(new Vms.Cfg.StateDescriptor { Code = FireFault, Class = "warning" });
      return descriptor;
    }

    public async Task ApplySnapshotAsync(
      DeviceContext context, DeviceSnapshotMessage message, CancellationToken ct)
    {
      // A snapshot the generic pass rejected — stale, or without a parts list — is no observation
      // of the panel: reconciling its zones would let an overtaken FIRE_ALARM resurrect an alarm
      // the panel has already cleared.
      if (!await generic.ApplySnapshotAsync(context, message, ct))
        return;

      if (!message.Reachable)
        return;

      var kind = context.Summary.Kind;
      var id = context.Summary.Id;
      var zones = (message.Parts ?? Array.Empty<DeviceSnapshotPartMessage>())
        .Where(part => string.Equals(
          part.Kind, DeviceObjectId.ZonePart, StringComparison.Ordinal))
        .Where(part => !string.IsNullOrWhiteSpace(part.Token))
        .GroupBy(part => part.Token!, StringComparer.Ordinal)
        .Select(group => group.Last())
        .ToList();

      var toReconcile = new List<(Guid ObjectId, string? State)>();
      foreach (var zone in zones)
      {
        if (!zone.Present || !IsKnown(zone.State))
          continue;

        var objectId = DeviceObjectId.For(kind, id, DeviceObjectId.ZonePart, zone.Token!);
        if (Utils.ConvertObjectIdToGuid(objectId) is { } guid)
          toReconcile.Add((guid, zone.State));
      }

      // The generic pass has already marked a zone absent and raised its fault. The fire row
      // stays open — only the zone's own fire states go away.
      var absent = await db.DeviceNodes.AsNoTracking()
        .Where(node => node.source_kind == kind
                       && node.source_id == id
                       && node.part_kind == DeviceObjectId.ZonePart
                       && !node.present)
        .Select(node => node.object_id)
        .ToListAsync(ct);

      foreach (var objectId in absent)
      {
        await states.ChangeAsync(
          Utils.ConvertGuidToObjectId(objectId),
          add: [],
          remove: [FireAlarm, FirePrealarm, FireFault],
          ct);
      }

      await alarms.ApplyAsync(toReconcile, ct);
    }

    public async Task ApplyEventAsync(
      DeviceContext context, DeviceEventMessage message, CancellationToken ct)
    {
      // An out-of-order event the generic pass dropped is not an observation either.
      if (!await generic.ApplyEventAsync(context, message, ct))
        return;

      if (!string.Equals(message.PartKind, DeviceObjectId.ZonePart, StringComparison.Ordinal)
          || string.IsNullOrWhiteSpace(message.Token)
          || !IsKnown(message.State))
      {
        return;
      }

      var objectId = DeviceObjectId.For(
        context.Summary.Kind, context.Summary.Id, DeviceObjectId.ZonePart, message.Token);
      if (Utils.ConvertObjectIdToGuid(objectId) is { } guid)
        await alarms.ApplyAsync([(guid, message.State)], ct);
    }
  }
}
