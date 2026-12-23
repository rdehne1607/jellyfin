#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using System.Linq;
using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace MediaStorage
{
    /// <summary>Application storage backed by the configured S3 prefix.</summary>
    public static class MediaStore
    {
        private static AmazonS3Client Client;
        private static string Root;
        private static string Bucket;
        private static string Prefix;
        private static bool ReadOnly;
        private static readonly HashSet<ObjectStream> Writers = new();

        private static AmazonS3Client Connect(Dictionary<string, string> config)
        {
            var region = config["Region"];
            var options = new AmazonS3Config { ForcePathStyle = config.GetValueOrDefault("PathStyle") == "yes" };
            if (string.IsNullOrEmpty(config.GetValueOrDefault("Endpoint")))
            {
                options.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
            }
            else
            {
                options.ServiceURL = config["Endpoint"];
                options.AuthenticationRegion = region;
            }

            var token = config.GetValueOrDefault("Session");
            AWSCredentials credentials = string.IsNullOrEmpty(token)
                ? new BasicAWSCredentials(config["Access"], config["Secret"])
                : new SessionAWSCredentials(config["Access"], config["Secret"], token);
            return new AmazonS3Client(credentials, options);
        }

        public static void Test(Dictionary<string, string> config)
        {
            using var client = Connect(config);
            client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = config["Bucket"], Prefix = config["Prefix"] + "/", MaxKeys = 1
            }).GetAwaiter().GetResult();
        }

        public static void Configure(Dictionary<string, string> config, string root)
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEDIA_LIBRARIES")))
                root = "/libraries";
            if (Directory.Exists(root) || File.Exists(root))
            {
                throw new IOException("Object root already exists on disk.");
            }

            Client = Connect(config);
            Bucket = config["Bucket"];
            Prefix = config["Prefix"] + "/";
            ReadOnly = config["Mode"] == "primary-ro";
            Root = root;
            var file = Environment.GetEnvironmentVariable("MEDIA_LIBRARIES");
            if (string.IsNullOrEmpty(file)) return;
            var map = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(file));
            if (Prefix != "refs/" || map == null || map.Count == 0) throw new IOException("Invalid library configuration.");
            foreach (var entry in map)
            {
                var settings = entry.Value;
                if (!Safe(entry.Key) || settings["Prefix"] != "refs" || settings["Mode"] != config["Mode"])
                    throw new IOException("Inconsistent library settings.");
                Test(settings);
                Libraries.Add(entry.Key, (Connect(settings), settings["Bucket"]));
            }
        }

        public static void Flush()
        {
            ObjectStream[] streams;
            lock (Writers)
            {
                streams = Writers.ToArray();
            }

            foreach (var stream in streams)
            {
                stream.Flush();
            }
        }

        public static bool Owns(string path) => Root != null && path != null &&
            (path == Root || path.StartsWith(Root + "/", StringComparison.Ordinal));

        private static bool Safe(string part) => part.Length > 0 && part != "." && part != ".." &&
            part != ".media-pending" && part.IndexOfAny(new[] { '\0', '\\', '\r', '\n' }) == -1;

        private static string Key(string path)
        {
            if (!Owns(path))
            {
                throw new IOException("Invalid storage path.");
            }

            var name = path.Substring(Root.Length).Trim('/');
            if (name.Length > 0 && !name.Split('/').All(Safe))
            {
                throw new IOException("Invalid object key.");
            }

            return Prefix + name;
        }

        private static void RequireWrite()
        {
            if (ReadOnly)
            {
                throw new UnauthorizedAccessException("Read-only S3 prefix.");
            }
        }

        public static string Redact(string arguments) =>
            arguments.Contains("X-Amz-Signature=", StringComparison.OrdinalIgnoreCase) ? "[signed object input]" : arguments;

        // A reference is exactly 64 lower-case hex bytes. It can never name another
        // bucket, a pending part or a path supplied by a downloader.
        private static readonly Dictionary<string, (AmazonS3Client Api, string Name)> Libraries = new();
        private static bool Linked => Libraries.Count != 0;

        /// <summary>Configured S3 library folders. Never expose bucket credentials or the download tree.</summary>
        public static IEnumerable<string> LibraryFolders => Libraries.Keys
            .OrderBy(id => id, StringComparer.Ordinal)
            .Select(id => Path.Combine(Root, id, "library"));

        private static bool IsLibraryContainer(string key) =>
            Linked && Libraries.ContainsKey(Library(key)) && key == Prefix + Library(key);

        private static string Library(string key) => key.Split('/')[1];
        private static (AmazonS3Client Api, string Name) Store(string key) =>
            Linked ? Libraries[Library(key)] : (Client, Bucket);

        private static string Resolve(string key, out string revision)
        {
            revision = null;
            if (!Linked) return key;
            var store = Store(key);
            try
            {
                using var result = store.Api.GetObjectAsync(new GetObjectRequest
                {
                    BucketName = store.Name, Key = key, ByteRange = new ByteRange(0, 64)
                }).GetAwaiter().GetResult();
                using var data = new MemoryStream();
                result.ResponseStream.CopyTo(data);
                var id = Encoding.ASCII.GetString(data.ToArray());
                if (id.Length != 64 || id.Any(c => !"0123456789abcdef".Contains(c)))
                    throw new IOException("Malformed library reference.");
                revision = result.ETag;
                return "objects/" + Library(key) + "/" + id;
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }

        private static string Link(string key, string payload, string revision)
        {
            RequireWrite();
            if (Library(key) != Library(payload)) throw new IOException("Cross-library transfer.");
            var store = Store(key);
            return store.Api.PutObjectAsync(new PutObjectRequest
            {
                BucketName = store.Name, Key = key, ContentBody = payload.Split('/')[2],
                IfMatch = revision, IfNoneMatch = revision == null ? "*" : null
            }).GetAwaiter().GetResult().ETag;
        }

        public static string Input(string path)
        {
            if (!Owns(path)) return path;
            var key = Resolve(Key(path), out _) ?? throw new FileNotFoundException(path);
            var store = Store(key);
            return store.Api.GetPreSignedURL(new GetPreSignedUrlRequest
                { BucketName = store.Name, Key = key, Expires = DateTime.UtcNow.AddHours(6) });
        }

        private static GetObjectMetadataResponse Head(string key)
        {
            try
            {
                return Store(key).Api.GetObjectMetadataAsync(Store(key).Name, key).GetAwaiter().GetResult();
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }

        private static IEnumerable<ListObjectsV2Response> Pages(string prefix, bool recursive, int limit = 1000)
        {
            var request = new ListObjectsV2Request
            {
                BucketName = Store(prefix).Name, Prefix = prefix, MaxKeys = limit, Delimiter = recursive ? null : "/"
            };
            do
            {
                var page = Store(prefix).Api.ListObjectsV2Async(request).GetAwaiter().GetResult();
                yield return page;
                request.ContinuationToken = page.NextContinuationToken;
            }
            while (!string.IsNullOrEmpty(request.ContinuationToken));
        }

        public static (bool Folder, long Size, DateTime Modified, bool Writable) Info(string path)
        {
            var key = Key(path);
            if (key == Prefix)
            {
                return (true, 0, DateTime.UnixEpoch, !ReadOnly);
            }

            if (Linked)
            {
                var id = Library(key);
                if (!Libraries.ContainsKey(id))
                {
                    throw new FileNotFoundException("Library is not configured.", path);
                }

                if (IsLibraryContainer(key))
                {
                    return (true, 0, DateTime.UnixEpoch, !ReadOnly);
                }

                // S3 has no directories. A configured, listable library is valid even
                // before the first import. Never create markers in read-only buckets.
                if (key == Prefix + id + "/library")
                {
                    var first = Pages(key + "/", true, 1).First().S3Objects.FirstOrDefault();
                    return (true, 0, first?.LastModified.ToUniversalTime() ?? DateTime.UnixEpoch, !ReadOnly);
                }
            }

            var resolved = Resolve(key, out _);
            var obj = resolved == null ? null : Head(resolved);
            if (Linked && resolved != null && obj == null) throw new IOException("Dangling library reference.");
            if (obj != null)
            {
                return (false, obj.ContentLength, obj.LastModified.ToUniversalTime(), !ReadOnly);
            }

            var child = Pages(key + "/", true, 1).First().S3Objects.FirstOrDefault();
            if (child == null)
            {
                throw new FileNotFoundException("Object missing.", path);
            }

            return (true, 0, child.LastModified.ToUniversalTime(), !ReadOnly);
        }

        public static bool Exists(string path, bool folder = false)
        {
            if (!Owns(path))
            {
                return folder ? Directory.Exists(path) : File.Exists(path);
            }

            try
            {
                return Info(path).Folder == folder;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
        }

        public static IEnumerable<string> Entries(string path, bool? folders = null, bool recursive = false)
        {
            var prefix = Key(path).TrimEnd('/') + "/";
            if (Linked && prefix == Prefix)
            {
                foreach (var id in Libraries.Keys)
                {
                    var library = Path.Combine(path, id);
                    if (folders != false) yield return library;
                    if (recursive)
                        foreach (var item in Entries(library, folders, true)) yield return item;
                }
                yield break;
            }
            var container = IsLibraryContainer(prefix.TrimEnd('/'));
            var seenLibrary = false;
            foreach (var page in Pages(prefix, false))
            {
                if (folders != true)
                {
                    foreach (var obj in page.S3Objects)
                    {
                        var name = obj.Key.Substring(prefix.Length);
                        if (Safe(name))
                        {
                            yield return Path.Combine(path, name);
                        }
                    }
                }

                foreach (var sub in page.CommonPrefixes)
                {
                    var name = sub.Substring(prefix.Length).TrimEnd('/');
                    if (!Safe(name))
                    {
                        continue;
                    }

                    seenLibrary |= name == "library";
                    var child = Path.Combine(path, name);
                    if (folders != false)
                    {
                        yield return child;
                    }

                    if (recursive)
                    {
                        foreach (var item in Entries(child, folders, true))
                        {
                            yield return item;
                        }
                    }
                }
            }

            if (container && !seenLibrary && folders != false)
            {
                yield return Path.Combine(path, "library");
            }
        }

        public static void CreateFolder(string path)
        {
            if (!Owns(path))
            {
                Directory.CreateDirectory(path);
                return;
            }

            if (!Exists(path, true))
            {
                RequireWrite();
                if (Exists(path))
                {
                    throw new IOException("Object exists at folder path.");
                }

                Store(Key(path)).Api.PutObjectAsync(new PutObjectRequest { BucketName = Store(Key(path)).Name, Key = Key(path) + "/", ContentBody = string.Empty }).GetAwaiter().GetResult();
            }
        }

        public static void Delete(string path, bool folder = false, bool recursive = false)
        {
            if (!Owns(path))
            {
                if (folder) Directory.Delete(path, recursive);
                else File.Delete(path);
                return;
            }

            RequireWrite();
            var key = Key(path);
            if (key == Prefix)
            {
                throw new IOException("Cannot delete the root.");
            }

            if (folder)
            {
                foreach (var item in Entries(path).ToArray())
                {
                    if (!recursive) throw new IOException("Folder is not empty.");
                    Delete(item, Info(item).Folder, true);
                }

                key += "/";
            }

            Store(key).Api.DeleteObjectAsync(Store(key).Name, key).GetAwaiter().GetResult();
        }

        public static void Transfer(string source, string destination, bool move, bool overwrite)
        {
            if (source == destination) throw new IOException("Identical paths.");
            if (Owns(source) && move) RequireWrite();
            if (Linked && Owns(source) && Owns(destination))
            {
                var from = Key(source);
                var to = Key(destination);
                if (Library(from) != Library(to)) throw new IOException("Cross-library transfer.");
                var payload = Resolve(from, out var expected);
                if (payload != null)
                {
                    if (Head(payload) == null) throw new IOException("Dangling library reference.");
                    var existing = Resolve(to, out var target);
                    if (existing != null && !overwrite) throw new IOException("Target exists.");
                    Link(to, payload, target);
                    // Importing a live torrent must leave its original reference intact.
                    if (move && !from.StartsWith("refs/" + Library(from) + "/downloads/qbittorrent/", StringComparison.Ordinal))
                    {
                        Resolve(from, out var current);
                        if (current != expected) throw new IOException("Source changed during rename.");
                        Delete(source);
                    }
                    return;
                }
            }
            if (Exists(source, true))
            {
                if (Path.GetFullPath(destination).StartsWith(Path.GetFullPath(source).TrimEnd('/') + "/", StringComparison.Ordinal))
                    throw new IOException("Cannot move a folder into itself.");
                if (!overwrite && Exists(destination, true)) throw new IOException("Target exists.");
                CreateFolder(destination);
                foreach (var child in (Owns(source) ? Entries(source) : Directory.EnumerateFileSystemEntries(source)).ToArray())
                {
                    Transfer(child, Path.Combine(destination, Path.GetFileName(child)), false, overwrite);
                }

                if (move) Delete(source, true, true);
                return;
            }

            using (var input = Open(source))
            using (var output = Open(destination, overwrite ? FileMode.Create : FileMode.CreateNew))
            {
                try
                {
                    input.CopyTo(output, 1024 * 1024);
                    if (input.Length != output.Length) throw new IOException("Incomplete transfer.");
                    output.Flush();
                }
                catch
                {
                    if (output is ObjectStream remote) remote.Cancel();
                    throw;
                }
            }

            if (move) Delete(source);
        }

        public static Stream Open(string path, FileMode mode = FileMode.Open)
        {
            if (Owns(path)) return new ObjectStream(path, mode);
            return new FileStream(path, mode, mode == FileMode.Open ? FileAccess.Read : FileAccess.Write, FileShare.ReadWrite);
        }

        public static string ReadText(string path)
        {
            using var reader = new StreamReader(Open(path));
            return reader.ReadToEnd();
        }

        public static void WriteText(string path, string text)
        {
            using var writer = new StreamWriter(Open(path, FileMode.Create));
            writer.Write(text);
        }

        private sealed class ObjectStream : Stream
        {
            private const int Block = 16 * 1024 * 1024;
            private string _key;
            private readonly string _reference;
            private string _revision;
            private readonly AmazonS3Client _api;
            private readonly string _bucket;
            private readonly bool _write;
            private readonly Dictionary<long, (string Key, int Size)> _pending = new();
            private long _position;
            private long _length;
            private long _original;
            private string _etag;
            private byte[] _cache;
            private long _start = -1;
            private bool _dirty;
            private bool _changed;
            private bool _closed;

            public ObjectStream(string path, FileMode mode)
            {
                _reference = Key(path);
                if (_reference == Prefix) throw new IOException("Expected a file.");
                (_api, _bucket) = Store(_reference);
                _key = Resolve(_reference, out _revision);
                _write = mode != FileMode.Open;
                if (_write) RequireWrite();
                if (_key == Prefix) throw new IOException("Expected a file.");
                var meta = _key == null ? null : Head(_key);
                if (!_write && meta == null) throw new FileNotFoundException(path);
                if (mode == FileMode.CreateNew && meta != null) throw new IOException("Target exists.");
                _etag = meta?.ETag;
                _changed = meta == null || mode == FileMode.Create;
                _length = _original = _changed ? 0 : meta.ContentLength;
                if (mode == FileMode.Append) _position = _length;
                if (_write)
                {
                    lock (Writers) Writers.Add(this);
                }
            }

            public override bool CanRead => !_closed;
            public override bool CanWrite => _write && !_closed;
            public override bool CanSeek => !_closed;
            public override long Length => _length;
            public override long Position
            {
                get => _position;
                set => Seek(value, SeekOrigin.Begin);
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                var next = checked(offset + (origin switch
                {
                    SeekOrigin.Begin => 0L,
                    SeekOrigin.Current => _position,
                    SeekOrigin.End => _length,
                    _ => throw new ArgumentException(nameof(origin))
                }));
                return _position = next >= 0 ? next : throw new IOException("Negative position.");
            }

            private void Spill()
            {
                if (!_dirty) return;
                var size = (int)Math.Min(Block, _length - _start);
                var key = (Linked ? "pending/" + Library(_reference) + "/" : Prefix + ".media-pending/") + Guid.NewGuid().ToString("N");
                using var body = new MemoryStream(_cache, 0, size, false);
                _api.PutObjectAsync(new PutObjectRequest { BucketName = _bucket, Key = key, InputStream = body }).GetAwaiter().GetResult();
                if (_pending.Remove(_start, out var old)) Discard(old.Key);
                _pending[_start] = (key, size);
                _dirty = false;
            }

            private int Load()
            {
                var width = _write ? Block : 1024 * 1024;
                var start = _position / width * width;
                if (_start != start)
                {
                    Spill();
                    _start = -1;
                    _cache ??= new byte[width];
                    Array.Clear(_cache, 0, width);
                    var staged = _pending.TryGetValue(start, out var part);
                    var size = staged ? part.Size : Math.Min(width, _original - start);
                    if (size > 0)
                    {
                        var offset = staged ? 0 : start;
                        using var response = _api.GetObjectAsync(new GetObjectRequest
                        {
                            BucketName = _bucket, Key = staged ? part.Key : _key,
                            ByteRange = new ByteRange(offset, offset + size - 1), EtagToMatch = staged ? null : _etag
                        }).GetAwaiter().GetResult();
                        var done = 0;
                        while (done < size)
                        {
                            var n = response.ResponseStream.Read(_cache, done, (int)size - done);
                            if (n == 0) throw new EndOfStreamException();
                            done += n;
                        }
                    }

                    _start = start;
                }

                return (int)(_position - start);
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                ValidateBufferArguments(buffer, offset, count);
                if (_closed) throw new ObjectDisposedException(nameof(ObjectStream));
                if (_position >= _length || count == 0) return 0;
                var index = Load();
                var size = (int)Math.Min(_length - _position, Math.Min(count, _cache.Length - index));
                Buffer.BlockCopy(_cache, index, buffer, offset, size);
                _position += size;
                return size;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                ValidateBufferArguments(buffer, offset, count);
                lock (this)
                {
                    if (!CanWrite) throw new NotSupportedException();
                    while (count > 0)
                    {
                        var index = Load();
                        var size = Math.Min(count, Block - index);
                        Buffer.BlockCopy(buffer, offset, _cache, index, size);
                        _position = checked(_position + size);
                        _length = Math.Max(_length, _position);
                        offset += size;
                        count -= size;
                        _dirty = _changed = true;
                    }
                }
            }

            public override void SetLength(long value)
            {
                if (!CanWrite || value < 0) throw new IOException("Invalid resize.");
                if (value < _length)
                {
                    _original = Math.Min(_original, value);
                    foreach (var start in _pending.Keys.ToArray())
                    {
                        var part = _pending[start];
                        if (start >= value)
                        {
                            _pending.Remove(start);
                            Discard(part.Key);
                        }
                        else if (start + part.Size > value)
                        {
                            _pending[start] = (part.Key, (int)(value - start));
                        }
                    }

                    if (_start >= value)
                    {
                        _start = -1;
                        _dirty = false;
                    }
                    else if (_start >= 0 && _start + Block > value)
                    {
                        Array.Clear(_cache, (int)(value - _start), Block - (int)(value - _start));
                    }
                }

                _length = value;
                _changed = true;
            }

            private static void Discard(string key)
            {
                try { Store(key).Api.DeleteObjectAsync(Store(key).Name, key).GetAwaiter().GetResult(); }
                catch (AmazonS3Exception) { Console.Error.WriteLine("S3 staging cleanup failed."); }
            }

            internal void Cancel()
            {
                foreach (var part in _pending.Values) Discard(part.Key);
                _pending.Clear();
                _dirty = _changed = false;
            }

            private string Multipart(string output)
            {
                var stride = ((_length - 1) / (10000L * Block) + 1) * Block;
                if (stride > 5L << 30) throw new IOException("Object exceeds multipart capacity.");
                Spill();
                var id = _api.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest { BucketName = _bucket, Key = output }).GetAwaiter().GetResult().UploadId;
                var parts = new List<PartETag>();
                try
                {
                    for (long pos = 0; pos < _length; pos += stride)
                    {
                        var size = Math.Min(stride, _length - pos);
                        var number = parts.Count + 1;
                        var staged = _pending.TryGetValue(pos, out var part);
                        if (stride == Block && (staged ? part.Size == size : pos + size <= _original))
                        {
                            var first = staged ? 0 : pos;
                            var copy = _api.CopyPartAsync(new CopyPartRequest
                            {
                                SourceBucket = _bucket, SourceKey = staged ? part.Key : _key, DestinationBucket = _bucket,
                                DestinationKey = output, FirstByte = first, LastByte = first + size - 1, PartNumber = number,
                                UploadId = id, ETagToMatch = staged ? null : new List<string> { _etag }
                            }).GetAwaiter().GetResult();
                            parts.Add(new PartETag(number, copy.ETag));
                            continue;
                        }

                        // Assemble only one mixed part at a time, even past 10,000 cache blocks.
                        using var body = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
                            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
                        _position = pos;
                        while (_position < pos + size)
                        {
                            var start = Load();
                            var n = (int)Math.Min(Block - start, pos + size - _position);
                            body.Write(_cache, start, n);
                            _position += n;
                        }

                        body.Position = 0;
                        var upload = _api.UploadPartAsync(new UploadPartRequest
                        {
                            BucketName = _bucket, Key = output, UploadId = id, PartNumber = number,
                            InputStream = body, PartSize = size
                        }).GetAwaiter().GetResult();
                        parts.Add(new PartETag(number, upload.ETag));
                    }

                    return _api.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
                    {
                        BucketName = _bucket, Key = output, UploadId = id, PartETags = parts,
                        IfMatch = Linked ? null : _etag, IfNoneMatch = Linked || _etag == null ? "*" : null
                    }).GetAwaiter().GetResult().ETag;
                }
                catch
                {
                    _api.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = _bucket, Key = output, UploadId = id }).GetAwaiter().GetResult();
                    throw;
                }
            }

            public override void Flush()
            {
                lock (this)
                {
                    if (!_changed || _closed) return;
                    var saved = _position;
                    try
                    {
                        var output = Linked ? "objects/" + Library(_reference) + "/" +
                            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant() : _key;
                        string etag;
                        if (_length > Block)
                        {
                            etag = Multipart(output);
                        }
                        else
                        {
                            _position = 0;
                            Load();
                            using var data = new MemoryStream(_cache, 0, (int)_length, false);
                            etag = _api.PutObjectAsync(new PutObjectRequest
                            {
                                BucketName = _bucket, Key = output, InputStream = data,
                                IfMatch = Linked ? null : _etag, IfNoneMatch = Linked || _etag == null ? "*" : null
                            }).GetAwaiter().GetResult().ETag;
                        }

                        if (Linked) _revision = Link(_reference, output, _revision);
                        _key = output;
                        _etag = etag;
                        _original = _length;
                        Cancel();
                    }
                    finally
                    {
                        _position = saved;
                    }
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (!_closed && disposing)
                {
                    try { Flush(); }
                    finally
                    {
                        _closed = true;
                        lock (Writers) Writers.Remove(this);
                    }
                }

                base.Dispose(disposing);
            }
        }
    }
}
