using Grpc.Core;

namespace VmsSingleton.Link;

/// <summary>Site-side typed gateway for the generic link methods: the same generated request and
/// response types as the Node, forwarded over the member's active mTLS session with scope filters
/// applied on both ends.</summary>
public sealed class SiteLinkDynamicGateway(SiteLinkService link)
{
  internal UnaryServerMethod<TRequest, TResponse> MakeUnaryHandler<TRequest, TResponse>(
    LinkMethodSpec spec) where TRequest : class where TResponse : class =>
    (request, context) => link.ForwardGenericUnaryAsync<TRequest, TResponse>(spec, request, context);

  internal ServerStreamingServerMethod<TRequest, TResponse> MakeServerStreamingHandler<TRequest, TResponse>(
    LinkMethodSpec spec) where TRequest : class where TResponse : class =>
    (request, stream, context) =>
      link.ForwardGenericServerStreamAsync<TRequest, TResponse>(spec, request, stream, context);
}
