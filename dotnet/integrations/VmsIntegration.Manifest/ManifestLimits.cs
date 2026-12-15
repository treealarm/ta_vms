namespace VmsIntegration.Manifest;

// Limits are part of the contract, not tuning: a manifest that exceeds one is rejected rather
// than truncated, so an adapter never runs with a fragment of its own declaration.
public static class ManifestLimits
{
  // The contract versions this Core understands. A manifest written for another version is
  // refused: an old Core cannot serve a newer schema, and accepting it would defer the failure
  // to the first device.
  public const int SupportedApiVersion = 1;

  public const int MaxManifestBytes = 262_144;
  public const int MaxKindsPerIntegration = 32;
  public const int MaxFieldsPerKind = 128;
  public const int MaxInstanceFieldsPerIntegration = 32;
  public const int MaxFeaturesPerKind = 64;
  public const int MaxCapabilitiesPerKind = 32;
  public const int MaxExtensionsPerKind = 32;
  public const int MaxStatesPerKind = 256;
  public const int MaxObjectTypesPerKind = 64;
  public const int MaxCommandsPerKind = 64;
  public const int MaxParamsPerCommand = 32;
  public const int MaxPatternLength = 512;
  public const int MaxVersionLength = 64;
  public const int MaxObjectTypeDepth = 8;
  public const int DefaultCommandTimeoutSeconds = 10;
  public const int MaxCommandTimeoutSeconds = 300;
}
