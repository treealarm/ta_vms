using VmsIntegration.Manifest;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace VmsIntegration.Contracts;

// YAML is the author's convenience; JSON is the contract. The loader is where the first becomes
// the second, and where a broken or unknown-keyed document fails at startup instead of feeding an
// endless registration retry.
public sealed class IntegrationManifestLoader
{
  public ManifestDocument LoadYaml(string path)
  {
    var deserializer = new DeserializerBuilder()
      .WithNamingConvention(UnderscoredNamingConvention.Instance)
      .Build();

    ManifestDocument? document;
    try
    {
      document = deserializer.Deserialize<ManifestDocument>(File.ReadAllText(path));
    }
    catch (YamlException ex)
    {
      throw new ManifestValidationException(
        [new ManifestError(string.Empty, "invalid_yaml", ex.Message)]);
    }

    if (document is null)
    {
      throw new ManifestValidationException(
        [new ManifestError(string.Empty, "invalid_yaml", "manifest is empty")]);
    }

    var errors = ManifestParser.NormalizeAndValidate(document);
    if (errors.Count > 0)
    {
      throw new ManifestValidationException(errors);
    }

    return document;
  }

  public ManifestDocument LoadJson(string path) =>
    ManifestParser.Parse(File.ReadAllText(path));

  public static string ToCanonicalJson(ManifestDocument document) =>
    ManifestParser.ToCanonicalJson(document);
}
