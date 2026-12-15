namespace VmsIntegration.Manifest;

// Path names the document location an author has to edit; Code is a stable token a caller can
// map to a gRPC status without parsing the English message.
public sealed record ManifestError(string Path, string Code, string Message);
