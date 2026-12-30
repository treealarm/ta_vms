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
  private readonly string? _savedBase;
  private readonly string _root;
  private readonly string _base;
  private readonly string _nested;
  private readonly string _outside;

  public WritableDirectoryBrowserTests()
  {
    _savedBase = Environment.GetEnvironmentVariable(StorageBaseEnv);
    _root = Path.Combine(Path.GetTempPath(), "ta-vms-browser-" + Guid.NewGuid().ToString("N"));
    _base = Path.Combine(_root, "media_storage");
    _nested = Path.Combine(_base, "cameras");
    _outside = Path.Combine(_root, "outside");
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
    var listing = WritableDirectoryBrowser.List(Path.Combine(_base, "cameras"), storageBaseOnly: true);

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
    Assert.Contains("outside", listing.Message, StringComparison.OrdinalIgnoreCase);

    var escaped = WritableDirectoryBrowser.List(
      Path.Combine(_base, "..", "outside"), storageBaseOnly: true);
    Assert.False(escaped.Writable);
    Assert.Contains("outside", escaped.Message, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void A_symlink_pointing_outside_the_storage_base_is_refused()
  {
    if (OperatingSystem.IsWindows()) return;
    var link = Path.Combine(_base, "escape");
    File.CreateSymbolicLink(link, _outside);

    var listing = WritableDirectoryBrowser.List(link, storageBaseOnly: true);

    Assert.False(listing.Writable);
    Assert.Contains("outside", listing.Message, StringComparison.OrdinalIgnoreCase);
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
