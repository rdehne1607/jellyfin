using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Emby.Server.Implementations;
using Jellyfin.Extensions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Server.Storage;

/// <summary>Owns a private S3 filesystem for the lifetime of the server, including in-process restarts.</summary>
internal sealed class S3Storage(S3Options options, ILogger logger, Action onMountLost) : IAsyncDisposable
{
    private Process? _mount;
    private DirectoryInfo? _controlDirectory;
    private string? _mountPath;
    private bool _ready;
    private volatile bool _stopping;

    private string SocketPath => Path.Combine(_controlDirectory!.FullName, "control.sock");

    internal async Task<ServerApplicationPaths> StartAsync(ServerApplicationPaths local, StartupOptions startup)
    {
        var binding = Path.Combine(local.ProgramDataPath, ".s3-store");
        var importing = startup.MigrateS3 || startup.ImportS3Media is not null;
        if (!options.Enabled)
        {
            if (importing || File.Exists(binding))
            {
                throw new InvalidOperationException("S3 storage is required for this data directory or import. Check s3.json before starting.");
            }

            return local;
        }

        options.Validate();
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("Managed S3 storage requires Linux, rclone and FUSE 3.");
        }

        if (File.Exists(binding) && await File.ReadAllTextAsync(binding).ConfigureAwait(false) != options.StoreId)
        {
            throw new InvalidOperationException("The configured S3 location differs from the store bound to this server. Check the endpoint, bucket and prefix.");
        }

        _mountPath = Path.Combine(local.ProgramDataPath, "s3");
        var cache = Path.Combine(local.ProgramDataPath, "s3-cache", options.StoreId);
        EnsureEmptyMountPoint(_mountPath);
        if (importing)
        {
            await ImportAsync(local, startup).ConfigureAwait(false);
            return local;
        }

        Directory.CreateDirectory(cache, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _controlDirectory = Directory.CreateTempSubdirectory("jellyfin-s3-");
        _mount = Process.Start(options.Mount(_mountPath, cache, SocketPath)) ?? throw new IOException("Failed to launch rclone.");
        _mount.Exited += MountExited;
        _mount.EnableRaisingEvents = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!IsMounted(_mountPath))
        {
            if (_mount.HasExited)
            {
                throw new IOException("S3 mount failed. Check the rclone and FUSE installation and S3 settings.");
            }

            await Task.Delay(100, timeout.Token).ConfigureAwait(false);
        }

        var paths = new ServerApplicationPaths(
            local.ProgramDataPath,
            local.LogDirectoryPath,
            local.ConfigurationDirectoryPath,
            local.CachePath,
            local.WebPath,
            _mountPath);
        var localId = Path.Combine(local.DataPath, "device.txt");
        var remoteId = Path.Combine(paths.DataPath, "device.txt");
        if (File.Exists(localId) && (!File.Exists(remoteId) || await File.ReadAllTextAsync(localId).ConfigureAwait(false) != await File.ReadAllTextAsync(remoteId).ConfigureAwait(false)))
        {
            throw new InvalidOperationException("The S3 store is missing this installation's identity. Check the bucket or use --migrate-s3 with the server stopped.");
        }

        if (File.Exists(binding) && !File.Exists(Path.Combine(paths.RootFolderPath, ".jellyfin-root")))
        {
            throw new IOException("The bound S3 store has no library root marker. Check access before starting Jellyfin.");
        }

        await ProbeAsync().ConfigureAwait(false);
        paths.MakeSanityCheckOrThrow();
        Directory.CreateDirectory(paths.S3MediaPath!);
        await FlushAsync().ConfigureAwait(false);
        if (!File.Exists(binding))
        {
            await File.WriteAllTextAsync(binding, options.StoreId).ConfigureAwait(false);
        }

        _ready = true;
        EnsureMounted();
        logger.LogInformation("S3 primary storage is ready. Media location: {MediaPath}", paths.S3MediaPath);
        return paths;
    }

    internal static void EnsureEmptyMountPoint(string path)
    {
        var directory = Directory.CreateDirectory(path);
        if (directory.LinkTarget is not null || IsMounted(path) || directory.EnumerateFileSystemInfos().Any())
        {
            throw new IOException("The S3 mount directory must be empty, unmounted and not a symlink.");
        }
    }

    internal void EnsureMounted()
    {
        if (_mount is not null && (_mount.HasExited || !IsMounted(_mountPath!)))
        {
            throw new IOException("S3 primary storage is no longer mounted.");
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _stopping = true;
        if (_mount is not null)
        {
            using var process = _mount;
            if (!process.HasExited && IsMounted(_mountPath!))
            {
                try
                {
                    if (_ready)
                    {
                        await FlushAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogCritical(ex, "S3 uploads are still pending. Keep the local s3-cache directory and restart with the same store to retry");
                    Environment.ExitCode = 1;
                }

                try
                {
                    var unmount = new ProcessStartInfo("fusermount3") { ArgumentList = { "-u", _mountPath! } };
                    await RunAsync(unmount, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "S3 unmount failed. Check the mount point before restarting");
                    Environment.ExitCode = 1;
                }
            }

            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
        }

        _controlDirectory?.Delete(recursive: true);
    }

    private static bool IsMounted(string path)
        => DriveInfo.GetDrives().Any(d => Path.TrimEndingDirectorySeparator(d.Name).Equals(path, StringComparison.Ordinal));

    private static async Task<string> RunAsync(ProcessStartInfo start, TimeSpan timeout)
    {
        start.RedirectStandardOutput = true;
        using var process = Process.Start(start) ?? throw new IOException("Storage command failed to start.");
        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            var output = await process.StandardOutput.ReadToEndAsync(cancellation.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellation.Token).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new IOException($"Storage command {start.FileName} {start.ArgumentList[0]} failed with exit code {process.ExitCode}.");
            }

            return output;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
    }

    private async Task ProbeAsync()
    {
        // Confirm that the object is visible through S3 itself, independent of the local write cache.
        var key = "server/.probe-" + Guid.NewGuid().ToString("N");
        var path = Path.Combine(_mountPath!, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, key).ConfigureAwait(false);
        try
        {
            await FlushAsync().ConfigureAwait(false);
            var read = await RunAsync(options.Command("cat", options.Remote + "/" + key, "--count=128"), TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            if (read != key)
            {
                throw new IOException("The S3 read-back probe did not match.");
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private async Task FlushAsync()
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromMinutes(2))
        {
            EnsureMounted();
            var result = await RunAsync(options.Command("rc", "--unix-socket", SocketPath, "vfs/stats"), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            using var stats = JsonDocument.Parse(result);
            var cache = stats.RootElement.GetProperty("diskCache");
            if (cache.GetProperty("uploadsInProgress").GetInt32() == 0 && cache.GetProperty("uploadsQueued").GetInt32() == 0
                && cache.GetProperty("erroredFiles").GetInt32() == 0 && !cache.GetProperty("outOfSpace").GetBoolean())
            {
                return;
            }

            await Task.Delay(500).ConfigureAwait(false);
        }

        throw new IOException("S3 writes did not drain. Check the bucket permissions, network and local cache space.");
    }

    private void MountExited(object? sender, EventArgs args)
    {
        if (!_stopping && _ready)
        {
            logger.LogCritical("The S3 primary filesystem exited unexpectedly. Stopping Jellyfin to prevent writes to the unmounted directory");
            Environment.ExitCode = 1;
            onMountLost();
        }
    }

    private async Task ImportAsync(ServerApplicationPaths local, StartupOptions startup)
    {
        if (startup.MigrateS3)
        {
            await CopyAsync(local.DataPath, "server/data", "--exclude=/*.db*", "--exclude=/SQLiteBackups/**").ConfigureAwait(false);
            await CopyAsync(local.RootFolderPath, "server/root").ConfigureAwait(false);
            await CopyAsync(local.DefaultInternalMetadataPath, "server/metadata").ConfigureAwait(false);
            await CopyAsync(local.UserConfigurationDirectoryPath, "server/users").ConfigureAwait(false);
        }

        if (startup.ImportS3Media is { } source)
        {
            if (!Path.IsPathFullyQualified(source) || !Directory.Exists(source)
                || PathHelper.IsContainedIn(source, local.ProgramDataPath) || PathHelper.IsContainedIn(local.ProgramDataPath, source)
                || PathHelper.IsContainedIn(source, local.ConfigurationDirectoryPath) || PathHelper.IsContainedIn(local.ConfigurationDirectoryPath, source))
            {
                throw new ArgumentException("Specify an absolute media directory separate from server data and configuration.", nameof(startup));
            }

            await CopyAsync(source, "media").ConfigureAwait(false);
        }

        logger.LogInformation("S3 copy completed. Source files and existing library paths are unchanged");
    }

    private async Task CopyAsync(string source, string target, params string[] filters)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        logger.LogInformation("Copying {Source} to S3 folder {Target} without overwriting changed files", source, target);
        var destination = options.Remote + "/" + target;
        await RunAsync(
            options.Command("copy", [source, destination, "--immutable", "--checksum", "--create-empty-src-dirs", .. filters]),
            Timeout.InfiniteTimeSpan).ConfigureAwait(false);
        await RunAsync(
            options.Command("check", [source, destination, "--one-way", .. filters]),
            Timeout.InfiniteTimeSpan).ConfigureAwait(false);
    }
}
