using VmsMap.Domain;

namespace VmsMap.Adapter
{
  /// <summary>
  /// Dispatches a device message to the translator of its kind. The pair is the key: a camera keeps
  /// its camera translator, a fire panel served by BACnet gets the fire translator, and every other
  /// manifest-driven kind goes to the generic one — including a fire panel served by another
  /// integration, which must not be handled with BACnet's semantics.
  /// </summary>
  internal sealed class DeviceEventReconciler(
    CameraDeviceTranslator cameraTranslator,
    GenericDeviceTranslator genericTranslator,
    FirePanelTranslator firePanelTranslator)
  {
    /// <summary>
    /// A snapshot applied without the gate. Only tests use this; production snapshots go through
    /// <see cref="DeviceSnapshotGate"/> and
    /// <see cref="ApplySnapshotAsync(DeviceContext, DeviceSnapshotMessage, CancellationToken)"/>.
    /// </summary>
    internal Task ApplySnapshotUncheckedAsync(
      DeviceSnapshotMessage message, CancellationToken ct)
    {
      if (string.IsNullOrWhiteSpace(message.SourceId))
        return Task.CompletedTask;

      var kind = string.IsNullOrWhiteSpace(message.SourceKind)
        ? DeviceObjectId.CameraSource
        : message.SourceKind;
      var integration = string.Equals(kind, FirePanelTranslator.Kind, StringComparison.Ordinal)
        ? FirePanelTranslator.Integration
        : string.Empty;

      var summary = new Clients.DeviceSummaryInfo(
        message.SourceId!, kind, integration, message.Name ?? message.SourceId!,
        Enabled: true, Generation: null, ConfigRevision: 0, ContainerId: string.Empty);
      var descriptor = FirePanelTranslator.Handles(kind, integration)
        ? FirePanelTranslator.DescribeKind()
        : new Vms.Cfg.DeviceKindDescriptor { Kind = kind, Integration = integration };
      var context = new DeviceContext(
        summary, descriptor,
        DeviceObjectId.For(kind, message.SourceId!, DeviceObjectId.DevicePart, string.Empty));
      return ApplySnapshotAsync(context, message, ct);
    }

    /// <summary>A snapshot whose gate has already accepted it, routed by (kind, integration).</summary>
    public Task ApplySnapshotAsync(
      DeviceContext context, DeviceSnapshotMessage message, CancellationToken ct) =>
      string.Equals(context.Summary.Kind, DeviceObjectId.CameraSource, StringComparison.Ordinal)
        ? cameraTranslator.ApplySnapshotAsync(context, message, ct)
        : FirePanelTranslator.Handles(context.Summary.Kind, context.Summary.Integration)
          ? firePanelTranslator.ApplySnapshotAsync(context, message, ct)
          : genericTranslator.ApplySnapshotAsync(context, message, ct);

    /// <summary>An event whose gate has already accepted it, routed by (kind, integration).</summary>
    public Task ApplyEventAsync(
      DeviceContext context, DeviceEventMessage message, CancellationToken ct) =>
      string.Equals(context.Summary.Kind, DeviceObjectId.CameraSource, StringComparison.Ordinal)
        ? cameraTranslator.ApplyEventAsync(context, message, ct)
        : FirePanelTranslator.Handles(context.Summary.Kind, context.Summary.Integration)
          ? firePanelTranslator.ApplyEventAsync(context, message, ct)
          : genericTranslator.ApplyEventAsync(context, message, ct);
  }
}
