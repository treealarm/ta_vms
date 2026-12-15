using System.Text.Json.Nodes;
using VmsIntegration.Manifest;

namespace VmsCfg.Tests;

// Who names a device is part of the contract: a caller answers with a UUID, the server mints one,
// and uuid5 derives the same id on every adapter that sees the same panel.
public class DeviceIdentityTests
{
  private const string PanelNamespace = "panel-a";
  private const string SerialField = "serial";
  private const string CallerId = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";

  // RFC 4122 reference: uuid.uuid5(UUID('0f6f7d0e-...'), 'panel-a|42') in any conforming library.
  private const string ExpectedUuid5 = "c52d32ad-8e27-5122-a413-4a7c671a7587";

  [Fact]
  public void TheCallerRuleKeepsTheCallersUuidAndRequiresOne()
  {
    var identity = new ManifestIdentity { Rule = "caller" };

    Assert.True(DeviceIdentity.TryResolve(identity, CallerId, new JsonObject(), out var id, out _));
    Assert.Equal(CallerId, id);

    Assert.False(DeviceIdentity.TryResolve(identity, "not-a-uuid", new JsonObject(), out _, out var error));
    Assert.False(string.IsNullOrEmpty(error));
  }

  [Fact]
  public void TheServerRuleMintsAnIdAndRefusesARequestedOne()
  {
    var identity = new ManifestIdentity { Rule = "server" };

    Assert.True(DeviceIdentity.TryResolve(identity, null, new JsonObject(), out var id, out _));
    Assert.True(Guid.TryParse(id, out _));

    Assert.False(DeviceIdentity.TryResolve(identity, CallerId, new JsonObject(), out _, out _));
  }

  [Fact]
  public void TheUuid5RuleDerivesTheRfcValueFromTheDeclaredFields()
  {
    var identity = new ManifestIdentity
    {
      Rule = "uuid5",
      Namespace = PanelNamespace,
      Fields = [SerialField],
    };
    var config = (JsonObject)JsonNode.Parse("""{"serial": 42}""")!;

    Assert.True(DeviceIdentity.TryResolve(identity, null, config, out var id, out _));
    Assert.Equal(ExpectedUuid5, id);

    // The same panel seen twice gets the same id; a different serial does not.
    Assert.True(DeviceIdentity.TryResolve(identity, null, config, out var again, out _));
    Assert.Equal(id, again);

    var other = (JsonObject)JsonNode.Parse("""{"serial": 43}""")!;
    Assert.True(DeviceIdentity.TryResolve(identity, null, other, out var different, out _));
    Assert.NotEqual(id, different);
  }

  [Fact]
  public void TheServerRuleCanRestoreAPreviousIdInCanonicalForm()
  {
    var identity = new ManifestIdentity { Rule = "server" };
    var spelled = ExpectedUuid5.ToUpperInvariant();

    Assert.True(DeviceIdentity.TryResolve(
      identity, null, new JsonObject(), out var id, out _, restoreId: spelled));
    Assert.Equal(ExpectedUuid5, id);

    Assert.False(DeviceIdentity.TryResolve(
      identity, null, new JsonObject(), out _, out _, restoreId: "not-a-uuid"));
  }

  [Fact]
  public void TheUuid5RuleRequiresTheRestoredIdToMatchTheDerivedOne()
  {
    var identity = new ManifestIdentity
    {
      Rule = "uuid5",
      Namespace = PanelNamespace,
      Fields = [SerialField],
    };
    var config = (JsonObject)JsonNode.Parse("""{"serial": 42}""")!;

    Assert.True(DeviceIdentity.TryResolve(
      identity, null, config, out var id, out _, restoreId: ExpectedUuid5));
    Assert.Equal(ExpectedUuid5, id);

    Assert.False(DeviceIdentity.TryResolve(
      identity, null, config, out _, out var error, restoreId: CallerId));
    Assert.Contains("does not match", error);
  }

  [Fact]
  public void TheCallerRuleRefusesARestoreId()
  {
    var identity = new ManifestIdentity { Rule = "caller" };

    Assert.False(DeviceIdentity.TryResolve(
      identity, CallerId, new JsonObject(), out _, out var error, restoreId: CallerId));
    Assert.Contains("not allowed", error);
  }

  [Fact]
  public void TheUuid5RuleRejectsARequestedIdAndAMissingField()
  {
    var identity = new ManifestIdentity
    {
      Rule = "uuid5",
      Namespace = PanelNamespace,
      Fields = [SerialField],
    };

    Assert.False(DeviceIdentity.TryResolve(identity, CallerId, new JsonObject(), out _, out _));
    Assert.False(DeviceIdentity.TryResolve(identity, null, new JsonObject(), out _, out _));
  }
}
