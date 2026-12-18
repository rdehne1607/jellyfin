using System;
using System.IO;
using System.Threading.Tasks;
using Emby.Server.Implementations;
using Jellyfin.Server.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Server.Tests.Storage;

public sealed class S3StorageTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("jf-storage-test-");

    [Theory]
    [InlineData("../secret")]
    [InlineData("media/../../config")]
    [InlineData("media//private")]
    [InlineData("a\\b")]
    public void InvalidPrefixFailsBeforeMount(string prefix)
    {
        var options = new S3Options { Bucket = "test-media", Prefix = prefix };
        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Theory]
    [InlineData("http://objects.example.org")]
    [InlineData("https://user:pass@objects.example.org")]
    [InlineData("https://objects.example.org?accessKey=key")]
    [InlineData("file:///tmp/store")]
    public void UnsafeEndpointRejected(string endpoint)
    {
        var options = new S3Options { Bucket = "test-media", Endpoint = endpoint };
        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Fact]
    public void MountUsesPrivateSocketAndEnvironmentCredentials()
    {
        var options = new S3Options { Bucket = "home-media", Prefix = "/name with spaces/", Endpoint = "https://store.example.org/" };
        options.Validate();
        var start = options.Mount("/mounted path", "/local cache", "/private/rc.sock");
        Assert.False(start.UseShellExecute);
        Assert.Contains(":s3:home-media/name with spaces", start.ArgumentList);
        Assert.Contains("--s3-endpoint=https://store.example.org", start.ArgumentList);
        Assert.Contains("--s3-env-auth", start.ArgumentList);
        Assert.Contains("--rc-addr=unix:///private/rc.sock", start.ArgumentList);
        Assert.Contains("--vfs-cache-mode=full", start.ArgumentList);
        Assert.DoesNotContain("--allow-other", start.ArgumentList);
        Assert.DoesNotContain(start.Environment.Keys, k => k.StartsWith("JELLYFIN_", StringComparison.Ordinal));
        Assert.DoesNotContain(start.ArgumentList, a => a.Contains("secret", StringComparison.OrdinalIgnoreCase));
        var original = options.StoreId;
        options.Bucket = "other-media";
        Assert.NotEqual(original, options.StoreId);
    }

    [Fact]
    public void DurablePathsUseObjectStorageButLiveDatabaseAndRuntimeStayLocal()
    {
        var mount = Path.Combine(_directory.FullName, "s3");
        var paths = Paths(mount);
        paths.MakeSanityCheckOrThrow();
        Assert.Equal(Path.Combine(mount, "media"), paths.S3MediaPath);
        Assert.Equal(Path.Combine(mount, "server", "data"), paths.DataPath);
        foreach (var path in new[] { paths.RootFolderPath, paths.UserConfigurationDirectoryPath, paths.InternalMetadataPath, paths.BackupPath, paths.TrickplayPath })
        {
            Assert.StartsWith(Path.Combine(mount, "server"), path, StringComparison.Ordinal);
        }

        Assert.Equal(Paths().DataPath, paths.DatabaseDirectory);
        foreach (var path in new[] { paths.DatabaseDirectory, paths.CachePath, paths.ConfigurationDirectoryPath, paths.LogDirectoryPath, paths.PluginsPath })
        {
            Assert.False(path.StartsWith(mount, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task DefaultLocalStorageAndMissingConfigurationAreDistinct()
    {
        var paths = Paths();
        var options = new S3Options();
        await using var storage = new S3Storage(options, NullLogger.Instance, () => { });
        Assert.Same(paths, await storage.StartAsync(paths, new StartupOptions()));
        Assert.Null(paths.S3MediaPath);
        Assert.Equal(paths.DataPath, paths.DatabaseDirectory);
        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.StartAsync(paths, new StartupOptions { MigrateS3 = true }));
        await File.WriteAllTextAsync(Path.Combine(paths.ProgramDataPath, ".s3-store"), "other-store", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.StartAsync(paths, new StartupOptions()));
        options.Enabled = true;
        options.Bucket = "new-store";
        if (OperatingSystem.IsLinux())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.StartAsync(paths, new StartupOptions()));
        }
    }

    [Fact]
    public void RefusesToHideLocalFiles()
    {
        var path = Path.Combine(_directory.FullName, "mount");
        S3Storage.EnsureEmptyMountPoint(path);
        var existing = Path.Combine(path, "data");
        File.WriteAllText(existing, "keep");
        Assert.Throws<IOException>(() => S3Storage.EnsureEmptyMountPoint(path));
        Assert.Equal("keep", File.ReadAllText(existing));
    }

    public void Dispose() => _directory.Delete(true);

    private ServerApplicationPaths Paths(string? mount = null)
        => new(
            _directory.FullName,
            Path.Combine(_directory.FullName, "log"),
            Path.Combine(_directory.FullName, "config"),
            Path.Combine(_directory.FullName, "cache"),
            Path.Combine(_directory.FullName, "web"),
            mount);
}
