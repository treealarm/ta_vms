using Grpc.Core;

namespace VmsIntegration.Contracts;

// Transport-shaped failures from Dapr or an unreachable target: the call never reached an answer
// from VmsCfg, so the adapter keeps retrying instead of treating the deployment as refused.
// A malformed or contradictory answer (InvalidArgument, FailedPrecondition, PermissionDenied)
// is not in this set and remains fatal.
internal static class IntegrationRpcStatus
{
  public static bool IsTransient(StatusCode statusCode) =>
    statusCode is StatusCode.Unavailable
      or StatusCode.DeadlineExceeded
      or StatusCode.Unknown
      or StatusCode.Internal
      or StatusCode.Aborted;
}
