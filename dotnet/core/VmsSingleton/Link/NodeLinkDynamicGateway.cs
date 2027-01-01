using Grpc.Core;

namespace VmsSingleton.Link;

/// <summary>Node-side typed gateway for the generic link methods. Each admitted call is routed to
/// the local pair service by its route kind and filtered against the member scope again.</summary>
public sealed class NodeLinkDynamicGateway(NodeLinkService link)
{
  internal UnaryServerMethod<TRequest, TResponse> MakeUnaryHandler<TRequest, TResponse>(
    LinkMethodSpec spec) where TRequest : class where TResponse : class =>
    (request, context) => link.ForwardGenericUnaryAsync<TRequest, TResponse>(spec, request, context);

  internal ServerStreamingServerMethod<TRequest, TResponse> MakeServerStreamingHandler<TRequest, TResponse>(
    LinkMethodSpec spec) where TRequest : class where TResponse : class =>
    (request, stream, context) =>
      link.ForwardGenericServerStreamAsync<TRequest, TResponse>(spec, request, stream, context);
}
