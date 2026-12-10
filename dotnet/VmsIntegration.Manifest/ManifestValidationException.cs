namespace VmsIntegration.Manifest;

public sealed class ManifestValidationException : Exception
{
  public ManifestValidationException(IReadOnlyList<ManifestError> errors)
    : base(errors.Count == 0
      ? "manifest is invalid"
      : string.Join("; ", errors.Select(e => $"{e.Path}: {e.Message}")))
  {
    Errors = errors;
  }

  public IReadOnlyList<ManifestError> Errors { get; }
}
