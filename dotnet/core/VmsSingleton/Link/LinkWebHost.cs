using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using VmsLog;

namespace VmsSingleton.Link;

/// <summary>Wiring for the two separate HTTP/2 listeners: the local Dapr listener and the mTLS
/// link entry. Routes are restricted by the port the request arrived on, not by a Host header.</summary>
public static class LinkWebHost
{
  public static void ConfigureLinkListener(
    KestrelServerOptions kestrel, LinkOptions options, LinkTlsMaterial material)
  {
    kestrel.ListenLocalhost(options.LinkPort, listen =>
    {
      listen.Protocols = HttpProtocols.Http2;
      listen.UseHttps(https =>
      {
        https.ServerCertificate = material.Certificate;
        https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
        https.ClientCertificateValidation = material.ValidateClientCertificate;
      });
    });
  }

  public static void ValidateStartup(IServiceProvider services, LinkOptions options)
  {
    var membership = services.GetRequiredService<ILinkMembership>();
    var document = membership.LoadAsync(CancellationToken.None).GetAwaiter().GetResult();
    if (options.Role == LinkOptions.RoleSite)
    {
      if (!string.Equals(document.Site.Identity, options.Identity, StringComparison.Ordinal))
        throw new InvalidOperationException(
          $"VMS_LINK_IDENTITY '{options.Identity}' does not match membership Site identity '{document.Site.Identity}'");
      return;
    }

    var self = document.FindByIdentity(options.Identity)
      ?? throw new InvalidOperationException(
        $"Link identity '{options.Identity}' is not present in membership fixture '{options.MembershipPath}'");
    // Membership that is not active is a normal state: the exchange simply does not open while
    // local services keep running. Missing or inconsistent configuration still fails startup.
    var resolver = services.GetRequiredService<ILocalServiceResolver>();
    if (!self.Services.TryGetValue(LinkRoutes.ServiceKindFs, out var configured) ||
        string.IsNullOrWhiteSpace(configured))
      throw new InvalidOperationException(
        $"Link member '{self.ServerId}' has no '{LinkRoutes.ServiceKindFs}' service in membership fixture '{options.MembershipPath}'");
    var fsAppId = resolver.ResolveAppId(LinkRoutes.ServiceKindFs);
    if (!string.Equals(configured, fsAppId, StringComparison.OrdinalIgnoreCase))
      throw new InvalidOperationException(
        $"MEDIA_SERVER_PAIRS fs app id '{fsAppId}' does not match membership fixture '{configured}' for '{self.ServerId}'");
  }

  public static void UseLinkRouting(WebApplication app, LinkOptions options, bool isNode)
  {
    app.UseWhen(
      context => context.Connection.LocalPort == options.LocalPort,
      branch =>
      {
        branch.UseVmsDaprAppToken();
        branch.Use(async (context, next) =>
        {
          if (!IsAllowedLocalPath(context.Request.Path, isNode))
          {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
          }
          await next();
        });
      });

    app.UseWhen(
      context => context.Connection.LocalPort == options.LinkPort,
      branch =>
      {
        branch.Use(async (context, next) =>
        {
          if (!IsAllowedLinkPath(context.Request.Path, isNode))
          {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
          }
          var cert = context.Connection.ClientCertificate
            ?? await context.Connection.GetClientCertificateAsync();
          if (cert is null)
          {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
          }
          await next();
        });
      });
  }

  internal static bool IsAllowedLocalPath(PathString path, bool isNode)
  {
    var value = path.Value ?? string.Empty;
    if (value.StartsWith("/vms.singleton.SingletonService/", StringComparison.Ordinal))
      return true;
    // The Node's local ONVIF adapter records transitions and retention operations in the ingress
    // journal through this sidecar call before publishing or calling VmsFs (plan 47e §2.3, §3.1).
    if (isNode && value.StartsWith(
          "/" + Vms.Reactions.ReactionsService.Descriptor.FullName + "/", StringComparison.Ordinal))
      return true;
    return !isNode && LinkRoutes.IsAllowed(value);
  }

  private static bool IsAllowedLinkPath(PathString path, bool isNode)
  {
    var value = path.Value ?? string.Empty;
    return isNode
      ? LinkRoutes.IsAllowed(value) || value == LinkRoutes.Probe
      : value == LinkRoutes.OpenSession ||
        value == LinkRoutes.PrepareNodeConfigArtifact ||
        value == LinkRoutes.FetchNodeConfigArtifact ||
        value == LinkRoutes.DeliverOutboundBatch ||
        value == LinkRoutes.GetOutboundStreamState ||
        value == LinkRoutes.DeliverState ||
        value == LinkRoutes.ReportIntegrationObservations;
  }
}
