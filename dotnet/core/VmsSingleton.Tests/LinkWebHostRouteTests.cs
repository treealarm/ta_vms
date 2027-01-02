using Microsoft.AspNetCore.Http;
using Vms.Reactions;
using VmsSingleton.Link;

namespace VmsSingleton.Tests;

public sealed class LinkWebHostRouteTests
{
  private const string AcceptFact = "/AcceptFact";

  private static string ReactionsPath() =>
    "/" + ReactionsService.Descriptor.FullName + AcceptFact;

  [Fact]
  public void NodeLocalListenerAllowsTheReactionsIngressService()
  {
    Assert.True(LinkWebHost.IsAllowedLocalPath(ReactionsPath(), isNode: true));
    Assert.True(LinkWebHost.IsAllowedLocalPath(
      "/vms.singleton.SingletonService/GetDebugEntityStates", isNode: true));
    Assert.False(LinkWebHost.IsAllowedLocalPath("/vms.fs.FsService/RetainEvent", isNode: true));
  }

  [Fact]
  public void SiteLocalListenerDoesNotExposeTheReactionsIngressService()
  {
    Assert.False(LinkWebHost.IsAllowedLocalPath(ReactionsPath(), isNode: false));
  }
}
