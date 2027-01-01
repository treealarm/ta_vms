using System.Reflection;
using Grpc.Core;

namespace VmsSingleton.Link;

/// <summary>Builds grpc ServerServiceDefinitions from the typed descriptors in
/// <see cref="LinkMethodCatalog"/>. Each method keeps its generated request/response types; the
/// gateway object supplies the generic handler pair.</summary>
public static class LinkDynamicBinding
{
  public static IReadOnlyList<ServerServiceDefinition> BuildDefinitions(object gateway)
  {
    var gatewayType = gateway.GetType();
    var builderType = typeof(ServerServiceDefinition.Builder);
    var addMethods = builderType
      .GetMethods(BindingFlags.Public | BindingFlags.Instance)
      .Where(m => m.Name == "AddMethod" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2)
      .ToList();

    var definitions = new List<ServerServiceDefinition>();
    foreach (var (serviceName, specs) in LinkMethodCatalog.ServiceGroups)
    {
      if (specs.Count > 0 &&
          (specs[0].ServiceMarker == typeof(Vms.Fs.FsService) ||
           specs[0].ServiceMarker == typeof(Vms.Control.CameraControlService) ||
           specs[0].ServiceMarker == typeof(Vms.Live.LiveSessionService)))
        continue; // served by typed FS/media/live gateways
      var builder = ServerServiceDefinition.CreateBuilder();
      foreach (var spec in specs)
      {
        var handlerDelegateType = spec.MethodType == MethodType.Unary
          ? typeof(UnaryServerMethod<,>)
          : typeof(ServerStreamingServerMethod<,>);
        var handlerType = handlerDelegateType.MakeGenericType(spec.RequestType, spec.ResponseType);
        var factoryName = spec.MethodType == MethodType.Unary
          ? "MakeUnaryHandler"
          : "MakeServerStreamingHandler";
        var make = gatewayType
          .GetMethod(factoryName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
          ?? throw new InvalidOperationException(
            $"{gatewayType.Name} has no {factoryName} handler factory");
        var handler = (Delegate)make
          .MakeGenericMethod(spec.RequestType, spec.ResponseType)
          .Invoke(gateway, [spec])!;
        var addMethod = addMethods.Single(m =>
            m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(Method<,>) &&
            m.GetParameters()[1].ParameterType.GetGenericTypeDefinition() == handlerDelegateType);
        addMethod
          .MakeGenericMethod(spec.RequestType, spec.ResponseType)
          .Invoke(builder, [spec.Method, handler]);
      }
      definitions.Add(builder.Build());
    }
    return definitions;
  }
}
