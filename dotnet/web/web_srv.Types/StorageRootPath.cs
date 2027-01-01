namespace web_srv.Types;

/// <summary>Outcome of resolving a storage path on this node to its physical location.</summary>
public sealed record StoragePathResolution(bool Succeeded, string Path, string Error)
{
  public static StoragePathResolution Ok(string path) => new(true, path, string.Empty);

  public static StoragePathResolution Failed(string error) => new(false, string.Empty, error);
}

/// <summary>
/// Local storage path rules shared by the node's directory picker and configuration apply.
/// </summary>
/// <remarks>
/// A storage root is accepted only inside the node's configured storage base
/// (<see cref="BaseEnvironmentVariable"/>) after resolving the base and every component of the
/// candidate root. Directory boundaries and the host's path case rules are honoured. Symbolic
/// links and junctions inside the base are rejected for now: they can be re-pointed between
/// selection, validation and commit, and the archive must not follow that change. A path that
/// cannot be checked (missing or inaccessible base, unreadable component, unsupported reparse
/// point, link loop) is refused before a writability probe writes anything.
/// </remarks>
public static class StorageRootPath
{
  public const string BaseEnvironmentVariable = "VMS_STORAGE_BASE_PATH";
  private const string BaseNotConfiguredMessage = "Storage base is not configured on this node";
  private const int MaxLinkDepth = 32;

  private static StringComparison PathComparison =>
    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

  public static string? ConfiguredBase() =>
    Environment.GetEnvironmentVariable(BaseEnvironmentVariable);

  /// <summary>Resolves the configured base to its physical, existing directory.</summary>
  public static StoragePathResolution ResolveBase(string? configuredBase)
  {
    if (string.IsNullOrWhiteSpace(configuredBase))
      return StoragePathResolution.Failed(BaseNotConfiguredMessage);
    var raw = configuredBase.Trim();
    var formatError = CheckLocalAbsolute(raw, "Storage base", configuredBase);
    if (formatError is not null)
      return StoragePathResolution.Failed(formatError);
    if (!TryCanonicalize(raw, canonicalBase: null, 0, out var canonical, out _, out var error))
      return StoragePathResolution.Failed(
        $"Storage base '{configuredBase}' cannot be verified: {error}");
    bool isDirectory;
    try
    {
      isDirectory = Directory.Exists(canonical);
    }
    catch (Exception ex)
    {
      return StoragePathResolution.Failed(
        $"Storage base '{configuredBase}' cannot be verified: {ex.Message}");
    }
    if (!isDirectory)
      return StoragePathResolution.Failed(
        $"Storage base '{configuredBase}' does not exist or is not a directory on this node");
    return StoragePathResolution.Ok(canonical);
  }

  /// <summary>
  /// Resolves a candidate storage root against an already-resolved canonical base. The root must
  /// be a local absolute path, physically within the base, and must not traverse a symbolic link
  /// or junction inside the base.
  /// </summary>
  public static StoragePathResolution ResolveRoot(string canonicalBase, string? rootPath)
  {
    if (string.IsNullOrWhiteSpace(rootPath))
      return StoragePathResolution.Failed("storage root path is missing");
    var raw = rootPath.Trim();
    var formatError = CheckLocalAbsolute(raw, "Storage root", rootPath);
    if (formatError is not null)
      return StoragePathResolution.Failed(formatError);
    var baseCanonical = TrimTrailingSeparators(canonicalBase);
    if (!TryCanonicalize(
          raw, baseCanonical, 0, out var canonical, out var linkInsideBase, out var error))
      return StoragePathResolution.Failed(
        $"Storage root '{rootPath}' cannot be verified: {error}");
    if (!IsWithin(canonical, baseCanonical))
      return StoragePathResolution.Failed(
        $"Storage root '{rootPath}' is outside this node's allowed storage base '{canonicalBase}'");
    if (linkInsideBase)
      return StoragePathResolution.Failed(
        $"Storage root '{rootPath}' traverses a symbolic link or junction inside the storage base '{canonicalBase}'");
    return StoragePathResolution.Ok(canonical);
  }

  /// <summary>
  /// Whether two already-resolved physical paths are equal or one contains the other, using the
  /// host's directory boundary and case rules.
  /// </summary>
  public static bool PhysicalPathsOverlap(string left, string right)
  {
    if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
      return false;
    var l = TrimTrailingSeparators(left);
    var r = TrimTrailingSeparators(right);
    return string.Equals(l, r, PathComparison) || IsWithin(l, r) || IsWithin(r, l);
  }

  /// <summary>
  /// Whether the entry itself is a symbolic link or junction (any reparse point), without
  /// following it. Returns false when the entry does not exist or cannot be inspected.
  /// </summary>
  public static bool IsLinkOrJunction(string path)
  {
    try
    {
      return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }
    catch (Exception)
    {
      return false;
    }
  }

  private static string? CheckLocalAbsolute(string value, string label, string original)
  {
    if (value.Contains('\0'))
      return $"{label} '{original}' contains a NUL character";
    if (!Path.IsPathFullyQualified(value))
      return $"{label} '{original}' must be an absolute local path";
    return null;
  }

  // Walks the path component by component, resolving every link/junction as it goes. Looking at
  // each component (rather than FileSystemInfo.LinkTarget on the final path only) prevents an
  // intermediate link from redirecting the walk outside the base, and walking ".." after the
  // links it follows matches the operating system's own resolution order.
  private static bool TryCanonicalize(
    string path, string? canonicalBase, int depth,
    out string canonical, out bool linkInsideBase, out string error)
  {
    canonical = string.Empty;
    linkInsideBase = false;
    error = string.Empty;
    if (depth > MaxLinkDepth)
    {
      error = "too many levels of symbolic links";
      return false;
    }

    var normalized = OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path;
    var root = Path.GetPathRoot(normalized);
    if (string.IsNullOrEmpty(root))
    {
      error = "path has no root";
      return false;
    }

    var current = TrimTrailingSeparators(root);
    var remainder = normalized[root.Length..];
    char[] separators =
      [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];
    foreach (var component in remainder.Split(separators, StringSplitOptions.RemoveEmptyEntries))
    {
      if (component == ".")
        continue;
      if (component == "..")
      {
        current = ParentDirectory(current);
        continue;
      }

      var candidate = Path.Combine(current, component);
      if (!TryInspectComponent(candidate, out var linkTarget, out var componentError))
      {
        error = $"'{candidate}': {componentError}";
        return false;
      }
      if (linkTarget is null)
      {
        current = candidate;
        continue;
      }

      if (canonicalBase is not null && IsWithin(candidate, canonicalBase))
        linkInsideBase = true;
      if (!TryResolveLinkTarget(candidate, linkTarget, out var targetPath, out var linkError))
      {
        error = $"symbolic link '{candidate}' cannot be resolved: {linkError}";
        return false;
      }
      if (!TryCanonicalize(
            targetPath, canonicalBase, depth + 1,
            out var resolvedTarget, out var targetLinkInside, out var targetError))
      {
        error = targetError;
        return false;
      }
      linkInsideBase |= targetLinkInside;
      current = resolvedTarget;
    }

    canonical = TrimTrailingSeparators(current);
    return true;
  }

  private static bool TryInspectComponent(
    string path, out string? linkTarget, out string error)
  {
    linkTarget = null;
    error = string.Empty;
    FileAttributes attributes;
    try
    {
      attributes = File.GetAttributes(path);
    }
    catch (FileNotFoundException)
    {
      return true;
    }
    catch (DirectoryNotFoundException)
    {
      return true;
    }
    catch (Exception ex) when (
      ex is UnauthorizedAccessException or IOException or NotSupportedException
        or ArgumentException)
    {
      error = ex.Message;
      return false;
    }

    var isReparsePoint = (attributes & FileAttributes.ReparsePoint) != 0;
    try
    {
      linkTarget = new DirectoryInfo(path).LinkTarget ?? new FileInfo(path).LinkTarget;
    }
    catch (Exception ex) when (
      ex is UnauthorizedAccessException or IOException or NotSupportedException
        or ArgumentException)
    {
      error = ex.Message;
      return false;
    }
    if (isReparsePoint && linkTarget is null)
    {
      error = "unsupported reparse point";
      return false;
    }
    return true;
  }

  private static bool TryResolveLinkTarget(
    string linkPath, string linkTarget, out string targetPath, out string error)
  {
    targetPath = string.Empty;
    error = string.Empty;
    try
    {
      var resolved = ResolveLink(new DirectoryInfo(linkPath))
        ?? ResolveLink(new FileInfo(linkPath));
      if (resolved is not null)
      {
        targetPath = resolved.FullName;
        return true;
      }
    }
    catch (Exception ex) when (
      ex is UnauthorizedAccessException or IOException or NotSupportedException
        or ArgumentException)
    {
      error = ex.Message;
      return false;
    }

    if (string.IsNullOrWhiteSpace(linkTarget))
    {
      error = "link target is empty";
      return false;
    }
    var parent = Path.GetDirectoryName(TrimTrailingSeparators(linkPath));
    if (string.IsNullOrEmpty(parent))
    {
      error = "link has no parent directory";
      return false;
    }
    targetPath = Path.IsPathFullyQualified(linkTarget)
      ? linkTarget
      : Path.Combine(parent, linkTarget);
    return true;
  }

  private static FileSystemInfo? ResolveLink(FileSystemInfo info) =>
    info.LinkTarget is not null ? info.ResolveLinkTarget(returnFinalTarget: false) : null;

  private static string ParentDirectory(string path)
  {
    var root = TrimTrailingSeparators(Path.GetPathRoot(path) ?? path);
    var trimmed = TrimTrailingSeparators(path);
    if (string.Equals(trimmed, root, PathComparison))
      return root;
    var parent = Path.GetDirectoryName(trimmed);
    if (string.IsNullOrEmpty(parent))
      return root;
    var trimmedParent = TrimTrailingSeparators(parent);
    return string.Equals(trimmedParent, root, PathComparison) ? root : trimmedParent;
  }

  private static bool IsWithin(string candidate, string root)
  {
    var c = TrimTrailingSeparators(candidate);
    var r = TrimTrailingSeparators(root);
    if (string.Equals(c, r, PathComparison))
      return true;
    if (r.Length == 0)
      return false;
    var endsWithSeparator = r.EndsWith(Path.DirectorySeparatorChar)
      || (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar
          && r.EndsWith(Path.AltDirectorySeparatorChar));
    var prefix = endsWithSeparator ? r : r + Path.DirectorySeparatorChar;
    return c.StartsWith(prefix, PathComparison);
  }

  private static string TrimTrailingSeparators(string path)
  {
    var root = Path.GetPathRoot(path) ?? string.Empty;
    if (root.Length > 0 && path.Length <= root.Length)
      return path;
    var trimmed = path.TrimEnd('/', '\\');
    if (root.Length > 0)
    {
      var rootTrimmed = root.TrimEnd('/', '\\');
      if (trimmed.Length <= rootTrimmed.Length)
        return root;
    }
    return trimmed;
  }
}
