using System.Collections;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Grpc.Core;

namespace VmsSingleton.Link;

/// <summary>
/// Scope checks shared by the Node and the Site for the typed link methods that do not need a
/// bespoke filter. Protobuf descriptors are used only to find the object identity fields:
/// camera_id/source_id, camera_ids/clip_uids and clip_uid. A request naming an object outside the
/// member scope is refused before it reaches the owner; a response or streamed row outside the
/// scope is removed (or, for a single-object response, refused).
/// </summary>
public static class LinkScopeFilter
{
  private const string CameraIdField = "camera_id";
  private const string SourceIdField = "source_id";
  private const string CameraIdsField = "camera_ids";
  private const string ClipUidField = "clip_uid";
  private const string ClipUidsField = "clip_uids";
  private const string SourceKindField = "source_kind";

  public static void ValidateRequest(IMessage message, LinkMembershipScope scope)
  {
    if (message.Descriptor.FindFieldByName(SourceKindField) is { } kindField)
    {
      // PurgeDeviceHistoryBatch names a generic device; only source_kind=camera is a camera object.
      var kind = kindField.Accessor.GetValue(message) as string;
      if (!string.Equals(kind, "camera", StringComparison.Ordinal))
        return;
    }

    foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
    {
      if (field.IsRepeated)
      {
        if (field.FieldType == FieldType.Message)
        {
          if (field.Accessor.GetValue(message) is IEnumerable items)
            foreach (var item in items)
              if (item is IMessage nested)
                ValidateRequest(nested, scope);
          continue;
        }
        if (field.FieldType != FieldType.String)
          continue;
        if (field.Name is CameraIdsField or ClipUidsField)
          ValidateRepeatedIdentifier(message, field, scope);
        continue;
      }

      if (field.FieldType == FieldType.Message)
      {
        if (field.Accessor.GetValue(message) is IMessage nested)
          ValidateRequest(nested, scope);
        continue;
      }
      if (field.FieldType != FieldType.String)
        continue;
      var value = field.Accessor.GetValue(message) as string;
      if (string.IsNullOrWhiteSpace(value))
        continue;
      if (field.Name is CameraIdField or SourceIdField && !scope.AllowsCamera(value))
        throw new RpcException(new Status(
          StatusCode.PermissionDenied, $"camera '{value}' is outside the link scope"));
      if (field.Name == ClipUidField && !scope.AllowsClip(value))
        throw new RpcException(new Status(
          StatusCode.PermissionDenied, $"clip '{value}' is outside the link scope"));
    }
  }

  private static void ValidateRepeatedIdentifier(
    IMessage message, FieldDescriptor field, LinkMembershipScope scope)
  {
    if (field.Accessor.GetValue(message) is not IEnumerable items)
      return;
    var values = new List<string>();
    foreach (var item in items)
      if (item is string value)
        values.Add(value);
    if (values.Count == 0)
      return;
    var isCamera = field.Name == CameraIdsField;
    var allowed = values.Where(value =>
        isCamera ? scope.AllowsCamera(value) : scope.AllowsClip(value))
      .ToList();
    if (allowed.Count == 0)
      throw new RpcException(new Status(
        StatusCode.PermissionDenied,
        $"{(isCamera ? "cameras" : "clips")} are outside the link scope"));
    if (allowed.Count == values.Count)
      return;
    // Keep only allowed ids. An emptied list would mean "no restriction" in the proto, so the
    // all-disallowed case was refused above.
    var fieldValue = field.Accessor.GetValue(message)!;
    ClearRepeated(fieldValue);
    var add = RepeatedAddMethod(fieldValue);
    foreach (var value in allowed)
      add.Invoke(fieldValue, [value]);
  }

  /// <summary>Validates a unary response and drops disallowed objects from repeated lists. A
  /// single-object response naming an object outside the scope is refused.</summary>
  public static void FilterResponse(IMessage response, LinkMembershipScope scope)
  {
    if (!IsAllowedMessage(response, scope, requireCamera: false, topLevel: true))
      throw new RpcException(new Status(
        StatusCode.PermissionDenied, "response contains an object outside the link scope"));
    FilterRepeatedLists(response, scope, requireCamera: false);
  }

  /// <summary>Checks one streamed row. Returns false when the row must not leave the contour.</summary>
  public static bool IsAllowedStreamRow(IMessage row, LinkMembershipScope scope) =>
    IsAllowedMessage(row, scope, requireCamera: true, topLevel: false);

  private static void FilterRepeatedLists(IMessage message, LinkMembershipScope scope, bool requireCamera)
  {
    foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
    {
      if (field.IsRepeated && field.FieldType == FieldType.Message &&
          field.Accessor.GetValue(message) is IEnumerable items)
      {
        var original = items.Cast<object>().ToList();
        var fieldValue = field.Accessor.GetValue(message)!;
        var keep = original.Where(item =>
          item is IMessage nested && IsAllowedMessage(nested, scope, requireCamera, topLevel: false)).ToList();
        foreach (var item in keep)
          if (item is IMessage nested)
            FilterRepeatedLists(nested, scope, requireCamera);
        if (keep.Count != original.Count)
        {
          ClearRepeated(fieldValue);
          var add = RepeatedAddMethod(fieldValue);
          foreach (var item in keep)
            add.Invoke(fieldValue, [item]);
        }
      }
      else if (!field.IsRepeated && field.FieldType == FieldType.Message &&
               field.Accessor.GetValue(message) is IMessage nested)
      {
        FilterRepeatedLists(nested, scope, requireCamera);
      }
    }
  }

  private static bool IsAllowedMessage(
    IMessage message, LinkMembershipScope scope, bool requireCamera, bool topLevel)
  {
    if (message.Descriptor.FindFieldByName(SourceKindField) is not null)
      return true; // device purge request/response carries no camera scope here

    foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
    {
      if (field.IsRepeated)
        continue; // repeated lists are filtered recursively in FilterRepeatedLists
      if (field.FieldType == FieldType.Message)
      {
        if (field.Accessor.GetValue(message) is IMessage nested &&
            !IsAllowedMessage(nested, scope, requireCamera, false))
          return false;
        continue;
      }
      if (field.FieldType != FieldType.String)
        continue;
      var value = field.Accessor.GetValue(message) as string;
      if (field.Name == CameraIdField)
      {
        if (requireCamera && string.IsNullOrWhiteSpace(value))
          return false;
        if (!string.IsNullOrWhiteSpace(value) && !scope.AllowsCamera(value))
          return false;
      }
      else if (field.Name == SourceIdField)
      {
        if (requireCamera && string.IsNullOrWhiteSpace(value))
          return false;
        if (!string.IsNullOrWhiteSpace(value) && !scope.AllowsCamera(value))
          return false;
      }
      else if (field.Name == ClipUidField &&
               !string.IsNullOrWhiteSpace(value) && !scope.AllowsClip(value))
      {
        return false;
      }
    }
    return true;
  }

  private static System.Reflection.MethodInfo RepeatedAddMethod(object repeatedField) =>
    repeatedField.GetType()
      .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
      .Single(m => m.Name == "Add" && m.GetParameters().Length == 1 &&
                   !(m.GetParameters()[0].ParameterType.IsGenericType &&
                     m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>)));

  private static void ClearRepeated(object repeatedField)
  {
    var clear = repeatedField.GetType().GetMethod("Clear", Type.EmptyTypes)
      ?? throw new InvalidOperationException($"repeated field {repeatedField.GetType().Name} has no Clear");
    clear.Invoke(repeatedField, null);
  }
}
