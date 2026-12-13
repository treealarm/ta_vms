using System.Text.Json.Nodes;
using VmsIntegration.Manifest;

namespace VmsCfg.Tests;

// The manifest schema is the contract an adapter declares once. These tests state which documents
// are acceptable before any of it reaches a database or a running adapter.
public class IntegrationManifestValidationTests
{
  private const string IntegrationId = "test";
  private const string SensorKind = "test_sensor";
  private const string SensorState = "TEST_SENSOR_OPEN";
  private const string ProbeType = "probe";

  [Fact]
  public void TheSameManifestProducesTheSameCanonicalJson()
  {
    var document = ManifestParser.Parse(BaseManifest);
    var canonical = ManifestParser.ToCanonicalJson(document);

    var reparse = ManifestParser.Parse(canonical);

    Assert.Equal(canonical, ManifestParser.ToCanonicalJson(reparse));
  }

  [Fact]
  public void OmittedDefaultsAndExplicitDefaultsCanonicaliseAlike()
  {
    var explicitDefaults = Manifest();
    var kind = FirstKind(explicitDefaults);
    kind["container"] = "root";
    kind["config_storage"] = "generic";
    kind["config_schema_version"] = 1;

    Assert.Equal(
      ManifestParser.ToCanonicalJson(ManifestParser.Parse(BaseManifest)),
      ManifestParser.ToCanonicalJson(ManifestParser.Parse(explicitDefaults.ToJsonString())));
  }

  [Fact]
  public void AnInstanceSchemaIsValidatedLikeAKindConfiguration()
  {
    var manifest = Manifest();
    manifest["integration"]!["instance"] = JsonNode.Parse("""
      {
        "config": [
          { "name": "poll interval", "type": "integer", "required": true },
          { "name": "unknown_type", "type": "timestamp" },
          { "name": "optional", "type": "integer", "required": false, "default_value": "0" }
        ]
      }
      """);

    var errors = Invalid(manifest.ToJsonString());

    Assert.Contains(errors, e =>
      e.Path == "integration.instance.config[0].name" && e.Code == "format");
    Assert.Contains(errors, e =>
      e.Path == "integration.instance.config[1].type" && e.Code == "unknown_value");
  }

  [Fact]
  public void TheInstanceSchemaAndTitleKeyCanonicalise()
  {
    var manifest = Manifest();
    manifest["integration"]!["title_key"] = "integration.test";
    manifest["integration"]!["instance"] = JsonNode.Parse(
      """{ "config": [{ "name": "local_ip", "type": "string", "required": false }] }""");

    var canonical = ManifestParser.ToCanonicalJson(
      ManifestParser.Parse(manifest.ToJsonString()));

    Assert.Contains("\"title_key\":\"integration.test\"", canonical);
    Assert.Contains("\"instance\":{\"config\":[{\"name\":\"local_ip\"", canonical);
    Assert.Equal(canonical,
      ManifestParser.ToCanonicalJson(ManifestParser.Parse(canonical)));
  }

  [Fact]
  public void AnIntegrationIdIsRequired()
  {
    var manifest = Manifest();
    manifest["integration"]!.AsObject().Remove("id");

    Assert.Contains(Invalid(manifest.ToJsonString()), e =>
      e.Path == "integration.id" && e.Code == "required");
  }

  [Fact]
  public void AnUnsupportedApiVersionIsRejected()
  {
    var manifest = Manifest();
    manifest["integration"]!["api_version"] = 2;

    Assert.Contains(Invalid(manifest.ToJsonString()), e =>
      e.Path == "integration.api_version" && e.Code == "unsupported");
  }

  [Fact]
  public void AnUnknownKeyIsRejected()
  {
    var manifest = Manifest();
    FirstKind(manifest)["unexpected"] = true;

    var errors = Invalid(manifest.ToJsonString());

    var error = Assert.Single(errors);
    Assert.Equal("invalid_json", error.Code);
    Assert.Contains("unexpected", error.Message);
  }

  [Fact]
  public void ADuplicateJsonKeyIsRejected()
  {
    var json = BaseManifest.Replace("\"api_version\": 1", "\"api_version\": 1, \"api_version\": 2");

    Assert.Contains(Invalid(json), e =>
      e.Code == "duplicate_key" && e.Message.Contains("api_version"));
  }

  [Fact]
  public void AKindNameMustBeASnakeCaseIdentifier()
  {
    var manifest = Manifest();
    FirstKind(manifest)["kind"] = "test-sensor";

    Assert.Contains(Invalid(manifest.ToJsonString()), e =>
      e.Path == "kinds[0].kind" && e.Code == "format");
  }

  [Fact]
  public void ASecretFieldIsRejected()
  {
    var manifest = Manifest();
    ConfigField(manifest, "label")["type"] = "secret";

    Assert.Contains(Invalid(manifest.ToJsonString()), e =>
      e.Code == "secret_not_supported");
  }

  [Fact]
  public void AnEnumFieldNeedsValuesAndOtherTypesMustNotHaveThem()
  {
    var noValues = Manifest();
    ConfigField(noValues, "label")["type"] = "enum";
    Assert.Contains(Invalid(noValues.ToJsonString()), e =>
      e.Code == "required" && e.Path.EndsWith("enum_values"));

    var foreignValues = Manifest();
    ConfigField(foreignValues, "label")["enum_values"] = new JsonArray("one");
    Assert.Contains(Invalid(foreignValues.ToJsonString()), e =>
      e.Code == "unknown_value" && e.Path.EndsWith("enum_values"));
  }

  [Fact]
  public void AnIntegerRangeAndItsDefaultAreChecked()
  {
    var inverted = Manifest();
    var threshold = ConfigField(inverted, "threshold");
    threshold["min"] = "10";
    threshold["max"] = "0";
    Assert.Contains(Invalid(inverted.ToJsonString()), e =>
      e.Code == "range" && e.Path.EndsWith("min"));

    var outside = Manifest();
    ConfigField(outside, "threshold")["default_value"] = "1001";
    Assert.Contains(Invalid(outside.ToJsonString()), e =>
      e.Code == "range" && e.Path.EndsWith("default_value"));
  }

  [Fact]
  public void APatternIsValidatedAndAppliesToTheDefault()
  {
    var broken = Manifest();
    ConfigField(broken, "label")["pattern"] = "[";
    Assert.Contains(Invalid(broken.ToJsonString()), e =>
      e.Code == "format" && e.Path.EndsWith("pattern"));

    var notMatching = Manifest();
    var label = ConfigField(notMatching, "label");
    label["default_value"] = "";
    Assert.Contains(Invalid(notMatching.ToJsonString()), e =>
      e.Code == "pattern" && e.Path.EndsWith("default_value"));
  }

  [Fact]
  public void AGeneratedIdentityNeedsANamespaceAndFields()
  {
    var manifest = Manifest();
    FirstKind(manifest)["identity"] = JsonNode.Parse("""{ "rule": "uuid5" }""");

    var errors = Invalid(manifest.ToJsonString());

    Assert.Contains(errors, e => e.Path.EndsWith("identity.namespace") && e.Code == "required");
    Assert.Contains(errors, e => e.Path.EndsWith("identity.fields") && e.Code == "required");
  }

  [Fact]
  public void AKindMayBeDeclaredOnlyOnce()
  {
    var manifest = Manifest();
    manifest["kinds"]!.AsArray().Add(FirstKind(manifest).DeepClone());

    Assert.Contains(Invalid(manifest.ToJsonString()), e =>
      e.Code == "duplicate" && e.Path == "kinds[1].kind");
  }

  [Fact]
  public void AStateCodeMayBeDeclaredOnlyOncePerKind()
  {
    var manifest = Manifest();
    FirstKind(manifest)["states"] = JsonNode.Parse($$"""
      [
        { "code": "{{SensorState}}", "class": "warning" },
        { "code": "{{SensorState}}", "class": "warning" }
      ]
      """);

    Assert.Contains(Invalid(manifest.ToJsonString()), e =>
      e.Code == "duplicate" && e.Path == "kinds[0].states[1].code");
  }

  [Fact]
  public void AStateCodeHasOneClassAcrossKinds()
  {
    var manifest = Manifest();
    var second = FirstKind(manifest).DeepClone().AsObject();
    second["kind"] = "other_sensor";
    second["states"] = JsonNode.Parse(
      $$"""[{ "code": "{{SensorState}}", "class": "alarm" }]""");
    manifest["kinds"]!.AsArray().Add(second);

    Assert.Contains(Invalid(manifest.ToJsonString()), e =>
      e.Code == "state_conflict" && e.Path == "kinds[1].states[0].class");
  }

  [Fact]
  public void TypedStorageBelongsToTheCameraKindAlone()
  {
    var manifest = Manifest();
    FirstKind(manifest)["config_storage"] = "typed";

    var errors = Invalid(manifest.ToJsonString());

    Assert.Contains(errors, e => e.Code == "typed_not_owned");
    Assert.Contains(errors, e => e.Code == "typed_config_not_empty");
  }

  [Fact]
  public void UnknownCapabilitiesAndExtensionsAreAccepted()
  {
    var manifest = Manifest();
    var kind = FirstKind(manifest);
    kind["capabilities"] = JsonNode.Parse("""[{ "id": "warp_drive", "version": 7 }]""");
    kind["extensions"] = JsonNode.Parse(
      """[{ "id": "radar.tracking", "version": 2, "schema": "radar.tracking.v2" }]""");

    var document = ManifestParser.Parse(manifest.ToJsonString());

    Assert.Equal("warp_drive", document.Kinds[0].Capabilities[0].Id);
    Assert.Equal("radar.tracking", document.Kinds[0].Extensions[0].Id);
  }

  [Fact]
  public void LimitsAreEnforced()
  {
    var manifest = Manifest();
    var features = new JsonArray();
    for (var i = 0; i <= ManifestLimits.MaxFeaturesPerKind; i++)
    {
      features.Add($"feature_{i}");
    }

    FirstKind(manifest)["features"] = features;

    Assert.Contains(Invalid(manifest.ToJsonString()), e =>
      e.Code == "limit" && e.Path == "kinds[0].features");
  }

  [Fact]
  public void AnOversizedManifestIsRejectedBeforeParsing()
  {
    var oversized = "{\"pad\":\"" + new string('x', ManifestLimits.MaxManifestBytes) + "\"}";

    var errors = Invalid(oversized);

    var error = Assert.Single(errors);
    Assert.Equal("limit", error.Code);
  }

  [Fact]
  public void ObjectTypesMustNotContainCycles()
  {
    var manifest = Manifest();
    FirstKind(manifest)["object_types"] = JsonNode.Parse("""
      [
        { "kind": "zone", "title_key": "deviceObject.zone", "parent": "loop" },
        { "kind": "loop", "title_key": "deviceObject.loop", "parent": "zone" }
      ]
      """);

    Assert.Contains(Invalid(manifest.ToJsonString()), e => e.Code == "cycle");
  }

  [Fact]
  public void ObjectTypeNestingIsBounded()
  {
    var manifest = Manifest();
    var types = new JsonArray();
    for (var i = 0; i <= ManifestLimits.MaxObjectTypeDepth; i++)
    {
      var type = new JsonObject
      {
        ["kind"] = $"level_{i}",
        ["title_key"] = $"deviceObject.level{i}",
      };
      if (i > 0)
      {
        type["parent"] = $"level_{i - 1}";
      }

      types.Add(type);
    }

    FirstKind(manifest)["object_types"] = types;

    Assert.Contains(Invalid(manifest.ToJsonString()), e => e.Code == "depth");
  }

  [Fact]
  public void AnObjectTypeParentMustBeDeclared()
  {
    var manifest = Manifest();
    FirstKind(manifest)["object_types"] = JsonNode.Parse(
      """[{ "kind": "zone", "title_key": "deviceObject.zone", "parent": "missing" }]""");

    Assert.Contains(Invalid(manifest.ToJsonString()), e =>
      e.Code == "unknown_value" && e.Path == "kinds[0].object_types[0].parent");
  }

  [Fact]
  public void ObjectTypeIdentifiersAreValidated()
  {
    var manifest = Manifest();
    FirstKind(manifest)["object_types"] = JsonNode.Parse(
      """[{ "kind": "Zone", "title_key": "bad key" }]""");

    var errors = Invalid(manifest.ToJsonString());

    Assert.Contains(errors, e =>
      e.Path == "kinds[0].object_types[0].kind" && e.Code == "format");
    Assert.Contains(errors, e =>
      e.Path == "kinds[0].object_types[0].title_key" && e.Code == "format");
  }

  [Fact]
  public void CommandIdentifiersAreValidated()
  {
    var manifest = Manifest();
    FirstKind(manifest)["commands"] = JsonNode.Parse(
      """[{ "id": "set threshold", "title_key": "command.setThreshold" }]""");

    Assert.Contains(Invalid(manifest.ToJsonString()), e =>
      e.Path == "kinds[0].commands[0].id" && e.Code == "format");
  }

  [Fact]
  public void IdentityFieldsAreUniqueSnakeCaseNames()
  {
    var manifest = Manifest();
    FirstKind(manifest)["identity"] = JsonNode.Parse("""
      {
        "rule": "uuid5",
        "namespace": "bacnet",
        "fields": ["device_instance", "Device Instance", "device_instance"]
      }
      """);

    var errors = Invalid(manifest.ToJsonString());

    Assert.Contains(errors, e => e.Code == "format" && e.Path.EndsWith("identity.fields"));
    Assert.Contains(errors, e => e.Code == "duplicate" && e.Path.EndsWith("identity.fields"));
  }

  private static JsonObject Manifest() => JsonNode.Parse(BaseManifest)!.AsObject();

  private static JsonObject FirstKind(JsonObject manifest) =>
    manifest["kinds"]!.AsArray()[0]!.AsObject();

  private static JsonObject ConfigField(JsonObject manifest, string name) =>
    FirstKind(manifest)["config"]!.AsArray()
      .Single(field => (string?)field!["name"] == name)!
      .AsObject();

  private static IReadOnlyList<ManifestError> Invalid(string json)
  {
    Assert.False(ManifestParser.TryParse(json, out _, out var errors));
    Assert.NotEmpty(errors);
    return errors;
  }

  private static readonly string BaseManifest = $$"""
    {
      "integration": { "id": "{{IntegrationId}}", "api_version": 1 },
      "kinds": [
        {
          "kind": "{{SensorKind}}",
          "title_key": "deviceKind.testSensor",
          "icon": "sensor",
          "container": "root",
          "config_storage": "generic",
          "config_schema_version": 1,
          "connection_loss_state": "OFFLINE",
          "identity": { "rule": "server" },
          "config": [
            { "name": "label", "type": "string", "required": true, "pattern": ".{1,64}" },
            { "name": "threshold", "type": "integer", "required": false,
              "default_value": "10", "min": "0", "max": "1000" }
          ],
          "features": ["telemetry"],
          "capabilities": [{ "id": "discovery", "version": 1 }],
          "extensions": [],
          "states": [{ "code": "{{SensorState}}", "class": "warning" }],
          "object_types": [{ "kind": "{{ProbeType}}", "title_key": "deviceObject.probe" }],
          "map": { "placeable": true, "children_placeable": false },
          "commands": [
            { "id": "ping", "title_key": "command.ping", "idempotent": true, "params": [] }
          ]
        }
      ]
    }
    """;
}
