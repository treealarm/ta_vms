using Grpc.Core;

namespace VmsCfg;

// Registration and heartbeat are the two calls where an adapter names itself. The sidecar puts
// the caller's Dapr app id into the metadata from its mTLS identity (or, with mTLS off, from the
// calling sidecar — a trusted network); the app_id in the request body is only an assertion to
// compare against it. Reading the header is isolated here so the rule can be tested without
// building the whole CfgService with its dependencies.
public static class IntegrationCaller
{
  public const string MetadataKey = "dapr-caller-app-id";

  public static string FromContext(ServerCallContext context)
  {
    var values = context.RequestHeaders
      .Where(entry => entry.Key == MetadataKey)
      .Select(entry => entry.Value)
      .ToList();

    if (values.Count != 1 || string.IsNullOrEmpty(values[0]))
    {
      throw new RpcException(new Status(
        StatusCode.PermissionDenied,
        $"'{MetadataKey}' must be present exactly once"));
    }

    return values[0]!;
  }
}
