using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Server.Storage;

internal sealed class S3Options
{
    public bool Enabled { get; set; }

    public string Bucket { get; set; } = string.Empty;

    public string Prefix { get; set; } = "jellyfin";

    public string Region { get; set; } = "us-east-1";

    public string Endpoint { get; set; } = string.Empty;

    public bool ForcePathStyle { get; set; } = true;

    public int CacheSizeGiB { get; set; } = 10;

    internal string Remote => ":s3:" + Bucket + (Prefix.Length == 0 ? string.Empty : "/" + Prefix);

    internal string StoreId => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Endpoint + "|" + Remote)));

    internal void Validate()
    {
        Prefix = Prefix.Trim('/');
        Endpoint = Endpoint.TrimEnd('/');
        if (Bucket.Length is < 3 or > 63 || !char.IsAsciiLetterOrDigit(Bucket[0]) || !char.IsAsciiLetterOrDigit(Bucket[^1])
            || Bucket.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.'))
            || Bucket.Contains("..", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(Region) || Region.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')
            || Prefix.Length > 512 || Prefix.Any(char.IsControl) || Prefix.Contains('\\', StringComparison.Ordinal)
            || (Prefix.Length > 0 && Prefix.Split('/').Any(s => s is "." or ".." || string.IsNullOrWhiteSpace(s)))
            || CacheSizeGiB is < 1 or > 1048576)
        {
            throw new InvalidOperationException("Invalid S3 bucket, prefix, region or disk cache size.");
        }

        if (Endpoint.Length > 0 && (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri)
            || !uri.IsWellFormedOriginalString() || uri.UserInfo.Length > 0 || uri.Fragment.Length > 0 || uri.Query.Length > 0
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp))))
        {
            throw new InvalidOperationException("An S3 endpoint must use HTTPS without credentials, query or fragment. HTTP is allowed only on loopback.");
        }
    }

    internal ProcessStartInfo Command(string command, params string[] arguments)
    {
        var start = new ProcessStartInfo("rclone") { UseShellExecute = false };
        // Never inherit an unrelated rclone remote, HTTP control listener or log settings.
        foreach (var key in start.Environment.Keys.ToArray())
        {
            if (key.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("JELLYFIN_", StringComparison.OrdinalIgnoreCase))
            {
                start.Environment.Remove(key);
            }
        }

        start.ArgumentList.Add(command);
        foreach (var arg in arguments)
        {
            start.ArgumentList.Add(arg);
        }

        start.ArgumentList.Add("--config=/dev/null");
        start.ArgumentList.Add("--s3-env-auth");
        start.ArgumentList.Add("--s3-no-check-bucket");
        start.ArgumentList.Add("--s3-directory-markers");
        start.ArgumentList.Add("--s3-region=" + Region);
        start.ArgumentList.Add("--s3-force-path-style=" + (ForcePathStyle ? "true" : "false"));
        start.ArgumentList.Add("--s3-provider=" + (Endpoint.Length == 0 ? "AWS" : "Other"));
        if (Endpoint.Length != 0)
        {
            start.ArgumentList.Add("--s3-endpoint=" + Endpoint);
        }

        start.ArgumentList.Add("--contimeout=10s");
        start.ArgumentList.Add("--timeout=1m");
        start.ArgumentList.Add("--retries=2");
        start.ArgumentList.Add("--low-level-retries=3");
        return start;
    }

    internal ProcessStartInfo Mount(string mount, string cache, string socket)
        => Command(
            "mount",
            Remote,
            mount,
            "--cache-dir=" + cache,
            "--vfs-cache-mode=full",
            "--vfs-cache-max-size=" + CacheSizeGiB.ToString(CultureInfo.InvariantCulture) + "Gi",
            "--vfs-cache-min-free-space=1Gi",
            "--vfs-cache-poll-interval=30s",
            "--vfs-write-back=0s",
            "--dir-cache-time=15s",
            "--poll-interval=0",
            "--umask=077",
            "--rc",
            "--rc-addr=unix://" + socket);
}
