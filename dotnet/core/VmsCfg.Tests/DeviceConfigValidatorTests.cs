using System.Text.Json.Nodes;
using VmsIntegration.Manifest;

namespace VmsCfg.Tests;

// The stored configuration of a manifest-driven kind is checked against the field descriptors the
// manifest declares. These tests state which objects are acceptable and what the stored form is.
public class DeviceConfigValidatorTests
{
  private const string SensorKind = "test_sensor";
  private const string LabelField = "label";
  private const string ThresholdField = "threshold";

  private static ManifestKind SensorKindDescriptor() => new()
  {
    Kind = SensorKind,
    Config =
    [
      new ManifestField
      {
        Name = LabelField,
        Type = "string",
        Required = true,
        Pattern = "^.{1,64}$",
      },
      new ManifestField
      {
        Name = ThresholdField,
        Type = "integer",
        DefaultValue = "10",
        Min = "0",
        Max = "1000",
      },
    ],
  };

  [Fact]
  public void ADeclaredValueIsAcceptedAndAnAbsentOptionalTakesItsDefault()
  {
    var input = new JsonObject { [LabelField] = "sensor-a" };

    var valid = DeviceConfigValidator.TryNormalize(
      SensorKindDescriptor(), input, out var normalized, out var errors);

    Assert.True(valid, Describe(errors));
    Assert.Equal("sensor-a", normalized[LabelField]!.GetValue<string>());
    Assert.Equal(10, normalized[ThresholdField]!.GetValue<long>());
  }

  [Fact]
  public void AnUnknownFieldIsRefused()
  {
    var input = new JsonObject
    {
      [LabelField] = "sensor-a",
      ["unexpected"] = true,
    };

    var valid = DeviceConfigValidator.TryNormalize(
      SensorKindDescriptor(), input, out _, out var errors);

    Assert.False(valid);
    Assert.Contains(errors, e => e.Code == "unknown_field" && e.Path == "unexpected");
  }

  [Fact]
  public void AMissingRequiredFieldIsRefused()
  {
    var valid = DeviceConfigValidator.TryNormalize(
      SensorKindDescriptor(), new JsonObject(), out _, out var errors);

    Assert.False(valid);
    Assert.Contains(errors, e => e.Code == "required" && e.Path == LabelField);
  }

  [Theory]
  [InlineData("not-a-number")]
  [InlineData("1.5")]
  public void AnIntegerFieldRejectsANonInteger(string value)
  {
    var field = new ManifestField { Name = ThresholdField, Type = "integer" };
    var kind = new ManifestKind { Kind = SensorKind, Config = [field] };

    var valid = DeviceConfigValidator.TryNormalize(
      kind,
      new JsonObject { [ThresholdField] = JsonValue.Create(value) },
      out _, out var errors);

    Assert.False(valid);
    Assert.Contains(errors, e => e.Code == "type" && e.Path == ThresholdField);
  }

  [Theory]
  [InlineData(-1)]
  [InlineData(1001)]
  public void AnIntegerFieldEnforcesItsRange(int value)
  {
    var kind = new ManifestKind { Kind = SensorKind, Config = SensorKindDescriptor().Config };

    var valid = DeviceConfigValidator.TryNormalize(
      kind,
      new JsonObject { [LabelField] = "sensor-a", [ThresholdField] = value },
      out _, out var errors);

    Assert.False(valid);
    Assert.Contains(errors, e => e.Code == "range" && e.Path == ThresholdField);
  }

  [Fact]
  public void AStringFieldEnforcesItsPattern()
  {
    var input = new JsonObject { [LabelField] = new string('x', 65) };

    var valid = DeviceConfigValidator.TryNormalize(
      SensorKindDescriptor(), input, out _, out var errors);

    Assert.False(valid);
    Assert.Contains(errors, e => e.Code == "pattern" && e.Path == LabelField);
  }

  [Fact]
  public void AnEnumFieldRejectsAMemberOutsideTheDeclaredSet()
  {
    var kind = new ManifestKind
    {
      Kind = SensorKind,
      Config =
      [
        new ManifestField
        {
          Name = "mode",
          Type = "enum",
          EnumValues = ["open", "closed"],
        },
      ],
    };

    var valid = DeviceConfigValidator.TryNormalize(
      kind, new JsonObject { ["mode"] = "half" }, out _, out var errors);

    Assert.False(valid);
    Assert.Contains(errors, e => e.Code == "enum" && e.Path == "mode");
  }

  [Fact]
  public void CanonicalizationSortsKeysAndKeepsArrayOrder()
  {
    var left = JsonNode.Parse("""{"b":2,"a":{"d":4,"c":3},"list":[2,1]}""");
    var right = JsonNode.Parse("""{"a":{"c":3,"d":4},"list":[2,1],"b":2}""");

    Assert.Equal(JsonCanonicalizer.Canonicalize(left), JsonCanonicalizer.Canonicalize(right));
    Assert.Contains("\"list\":[2,1]", JsonCanonicalizer.Canonicalize(left));
  }

  private static string Describe(IReadOnlyList<ManifestError> errors) =>
    string.Join("; ", errors.Select(e => $"{e.Path}:{e.Code} {e.Message}"));
}
