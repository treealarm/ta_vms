using VmsFs;

namespace VmsFs.Tests;

/// <summary>
/// The storage-root picker on a node may only choose inside the locally configured storage base.
/// The base itself is selectable, nested directories are listed, and anything outside — including
/// a path that walks out with ".." or a symlink pointing outside — is refused.
/// </summary>
public sealed class WritableDirectoryBrowserTests : IDisposable
{
  private const string StorageBaseEnv = "VMS_STORAGE_BASE_PATH";
  private const string MediaStorageDirectoryName = "media_storage";
  private const string CamerasDirectoryName = "cameras";
  private const string OutsideDirectoryName = "outside";
  private const string DeepDirectoryName = "deep";
  private const string RealDirectoryName = "real";
  private const string OutsideMessagePart = "outside";
  private const string FirstStorageName = "storage-a";
  private const string SecondStorageName = "storage-b";
  private const string EscapeLinkName = "escape";
  private const string AliasLinkName = "alias";
  private readonly string? _savedBase;
  private readonly string _root;
  private readonly string _base;
  private readonly string _nested;
  private readonly string _outside;

  public WritableDirectoryBrowserTests()
  {
    _savedBase = Environment.GetEnvironmentVariable(StorageBaseEnv);
    _root = Path.Combine(Path.GetTempPath(), "ta-vms-browser-" + Guid.NewGuid().ToString("N"));
    _base = Path.Combine(_root, MediaStorageDirectoryName);
    _nested = Path.Combine(_base, CamerasDirectoryName);
    _outside = Path.Combine(_root, OutsideDirectoryName);
    Directory.CreateDirectory(_nested);
    Directory.CreateDirectory(_outside);
    Environment.SetEnvironmentVariable(StorageBaseEnv, _base);
  }

  [Fact]
  public void An_empty_request_lists_the_storage_base_as_the_single_selectable_root()
  {
    var listing = WritableDirectoryBrowser.List("", storageBaseOnly: true);

    var entry = Assert.Single(listing.Entries);
    Assert.Equal(Path.GetFullPath(_base), entry.Path);
    Assert.True(entry.Writable);
    Assert.True(listing.Writable);
  }

  [Fact]
  public void A_path_inside_the_storage_base_is_listed_with_its_children()
  {
    var listing = WritableDirectoryBrowser.List(Path.Combine(_base, CamerasDirectoryName), storageBaseOnly: true);

    Assert.True(listing.Writable);
    Assert.Equal(Path.GetFullPath(_nested), listing.Path);
    Assert.Equal(Path.GetFullPath(_base), listing.ParentPath);
  }

  [Fact]
  public void A_path_outside_the_storage_base_is_refused()
  {
    var listing = WritableDirectoryBrowser.List(_outside, storageBaseOnly: true);

    Assert.False(listing.Writable);
    Assert.Empty(listing.Entries);
    Assert.Contains(OutsideMessagePart, listing.Message, StringComparison.OrdinalIgnoreCase);

    var escaped = WritableDirectoryBrowser.List(
      Path.Combine(_base, "..", OutsideDirectoryName), storageBaseOnly: true);
    Assert.False(escaped.Writable);
    Assert.Contains(OutsideMessagePart, escaped.Message, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void The_storage_base_is_canonicalized_through_intermediate_links()
  {
    if (OperatingSystem.IsWindows()) return;
    var realParent = Path.Combine(_root, "real_parent");
    var realBase = Path.Combine(realParent, MediaStorageDirectoryName);
    var nested = Path.Combine(realBase, CamerasDirectoryName);
    Directory.CreateDirectory(nested);
    var aliasParent = Path.Combine(_root, "alias_parent");
    Directory.CreateSymbolicLink(aliasParent, realParent);
    Environment.SetEnvironmentVariable(
      StorageBaseEnv, Path.Combine(aliasParent, MediaStorageDirectoryName));

    var rootListing = WritableDirectoryBrowser.List("", storageBaseOnly: true);
    var entry = Assert.Single(rootListing.Entries);
    Assert.Equal(Path.GetFullPath(realBase), entry.Path);
    Assert.True(entry.Writable);

    var childListing = WritableDirectoryBrowser.List(
      Path.Combine(aliasParent, MediaStorageDirectoryName, CamerasDirectoryName), storageBaseOnly: true);
    Assert.True(childListing.Writable);
    Assert.Equal(Path.GetFullPath(nested), childListing.Path);
  }

  [Fact]
  public void A_sibling_sharing_the_storage_base_name_prefix_is_refused()
  {
    var sibling = _base + "-other";
    Directory.CreateDirectory(sibling);

    var listing = WritableDirectoryBrowser.List(sibling, storageBaseOnly: true);

    Assert.False(listing.Writable);
    Assert.Empty(listing.Entries);
    Assert.Contains(OutsideMessagePart, listing.Message, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void A_missing_storage_base_is_refused_without_probing()
  {
    Environment.SetEnvironmentVariable(StorageBaseEnv, Path.Combine(_root, "absent"));

    var listing = WritableDirectoryBrowser.List("", storageBaseOnly: true);

    Assert.False(listing.Writable);
    Assert.Empty(listing.Entries);
    Assert.Contains("does not exist", listing.Message, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void A_symlink_pointing_outside_the_storage_base_is_refused()
  {
    if (OperatingSystem.IsWindows()) return;
    var link = Path.Combine(_base, EscapeLinkName);
    File.CreateSymbolicLink(link, _outside);

    var listing = WritableDirectoryBrowser.List(link, storageBaseOnly: true);

    Assert.False(listing.Writable);
    Assert.Contains(OutsideMessagePart, listing.Message, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void An_intermediate_symlink_inside_the_storage_base_is_refused()
  {
    if (OperatingSystem.IsWindows()) return;
    var deepOutside = Path.Combine(_outside, DeepDirectoryName);
    Directory.CreateDirectory(deepOutside);
    var link = Path.Combine(_base, AliasLinkName);
    Directory.CreateSymbolicLink(link, _outside);

    var listing = WritableDirectoryBrowser.List(Path.Combine(link, DeepDirectoryName), storageBaseOnly: true);

    Assert.False(listing.Writable);
    Assert.Empty(listing.Entries);
    Assert.Contains(OutsideMessagePart, listing.Message, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void An_intermediate_symlink_that_stays_inside_the_storage_base_is_refused()
  {
    if (OperatingSystem.IsWindows()) return;
    var realDeep = Path.Combine(_base, RealDirectoryName, DeepDirectoryName);
    Directory.CreateDirectory(realDeep);
    var link = Path.Combine(_base, AliasLinkName);
    Directory.CreateSymbolicLink(link, Path.Combine(_base, RealDirectoryName));

    var listing = WritableDirectoryBrowser.List(Path.Combine(link, DeepDirectoryName), storageBaseOnly: true);

    Assert.False(listing.Writable);
    Assert.Empty(listing.Entries);
    Assert.Contains("symbolic link", listing.Message, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void A_symlink_child_inside_the_storage_base_is_not_offered()
  {
    if (OperatingSystem.IsWindows()) return;
    var link = Path.Combine(_base, EscapeLinkName);
    Directory.CreateSymbolicLink(link, _outside);

    var listing = WritableDirectoryBrowser.List(_base, storageBaseOnly: true);

    Assert.DoesNotContain(listing.Entries, e => e.Name == EscapeLinkName);
    Assert.DoesNotContain(listing.Entries, e => e.Path == link);
  }

  [Fact]
  public void Two_ordinary_subdirectories_of_the_storage_base_are_listed_and_selectable()
  {
    var first = Path.Combine(_base, FirstStorageName);
    var second = Path.Combine(_base, SecondStorageName);
    Directory.CreateDirectory(first);
    Directory.CreateDirectory(second);

    var listing = WritableDirectoryBrowser.List(_base, storageBaseOnly: true);
    Assert.Contains(listing.Entries, e =>
      e.Name == FirstStorageName && e.Writable && e.Path == Path.GetFullPath(first));
    Assert.Contains(listing.Entries, e =>
      e.Name == SecondStorageName && e.Writable && e.Path == Path.GetFullPath(second));

    Assert.True(WritableDirectoryBrowser.List(first, storageBaseOnly: true).Writable);
    Assert.True(WritableDirectoryBrowser.List(second, storageBaseOnly: true).Writable);
  }

  [Fact]
  public void Without_a_configured_storage_base_the_listing_is_refused()
  {
    Environment.SetEnvironmentVariable(StorageBaseEnv, "");

    var listing = WritableDirectoryBrowser.List("", storageBaseOnly: true);

    Assert.False(listing.Writable);
    Assert.Empty(listing.Entries);
    Assert.Contains("not configured", listing.Message, StringComparison.OrdinalIgnoreCase);
  }

  public void Dispose()
  {
    Environment.SetEnvironmentVariable(StorageBaseEnv, _savedBase);
    try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
  }
}
