using Dastarkhwan.Web.Media;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Phase 2 Lane C media durability: atomic writes (no truncated file at a
/// referenced URL, no temp litter), restrictive Unix permissions (payment
/// proofs share the root with public images), traversal refusal, and the
/// startup writability probe. Keys/URLs are unchanged.
/// </summary>
public sealed class MediaStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"dastarkhwan-media-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private LocalFileStorage CreateStorage(string? path = null)
        => new(
            Options.Create(new MediaOptions { StoragePath = path ?? _root }),
            new TestHostEnvironment());

    [Fact]
    public async Task Save_read_delete_roundtrip_with_purpose_sidecar()
    {
        var storage = CreateStorage();
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46 };
        var key = $"{Guid.NewGuid():N}/{Guid.NewGuid():N}.jpg";

        await storage.SaveAsync(key, jpeg, "menu-item");

        var read = await storage.ReadAsync(key);
        Assert.NotNull(read);
        Assert.Equal(jpeg, read!.Value.Content);
        Assert.Equal("image/jpeg", read.Value.ContentType);
        Assert.Equal("menu-item", await storage.ReadPurposeAsync(key));

        await storage.DeleteAsync(key);
        Assert.Null(await storage.ReadAsync(key));
        Assert.Null(await storage.ReadPurposeAsync(key));
        await storage.DeleteAsync(key); // idempotent
    }

    [Fact]
    public async Task Overwrite_is_atomic_and_leaves_no_temp_files()
    {
        var storage = CreateStorage();
        var scope = Guid.NewGuid().ToString("N");
        var key = $"{scope}/{Guid.NewGuid():N}.png";
        var first = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1 };
        var second = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 2, 3, 4 };

        await storage.SaveAsync(key, first, "store-logo");
        await storage.SaveAsync(key, second, "store-logo");

        var read = await storage.ReadAsync(key);
        Assert.Equal(second, read!.Value.Content);
        var files = Directory.GetFiles(Path.Combine(_root, scope));
        Assert.DoesNotContain(files, f => Path.GetFileName(f).StartsWith(".tmp-", StringComparison.Ordinal));
        Assert.Equal(2, files.Length); // content + purpose sidecar only
    }

    [Fact]
    public async Task Stored_files_and_directories_are_not_world_readable_on_unix()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;
        var storage = CreateStorage();
        var scope = Guid.NewGuid().ToString("N");
        var key = $"{scope}/{Guid.NewGuid():N}.pdf";

        await storage.SaveAsync(key, "%PDF-1.7"u8.ToArray(), "payment-proof");

        var fileMode = File.GetUnixFileMode(Path.Combine(_root, scope, Path.GetFileName(key)));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, fileMode);
        var dirMode = File.GetUnixFileMode(Path.Combine(_root, scope));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute, dirMode);
    }

    [Fact]
    public async Task Keys_escaping_the_root_are_refused()
    {
        var storage = CreateStorage();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => storage.SaveAsync("../escape.jpg", new byte[] { 1 }));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => storage.ReadAsync("../../etc/passwd"));
    }

    [Fact]
    public void Empty_storage_path_is_refused_at_construction()
    {
        Assert.Throws<InvalidOperationException>(() => CreateStorage("  "));
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "MediaStorageTests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
