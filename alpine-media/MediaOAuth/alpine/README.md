# Alpine and MinIO integration tests

Build the production frontends with `bash MediaOAuth/alpine/ui.sh` using Node 24, npm and Yarn Classic. Then run `bash MediaOAuth/alpine/run.sh` from the directory containing the checkouts. Use a clean workspace with only the intended code changes. The runner includes tracked files and non-ignored additions in each checkout. It uses rootless Podman, Bash, Git, GNU tar, OpenSSL, curl and Python 3 on Linux x86-64. It needs internet access to download the base images, build dependencies and Python packages.

The .NET restore uses an offline feed assembled from the local NuGet cache. Restore the applications including each Arr console and platform project and MediaOAuth/storage-tests/check.csproj first. Set NUGET_PACKAGES if your cache is outside ~/.nuget/packages. The runner fetches the additional Harmony package used for this test. If the SDK image changes, the required targeting pack versions may change.

## Isolation and coverage

Each app has its own Alpine container and writable layer. Only the test network namespace is shared. The containers run as UID 1000 with no Linux capabilities and no privilege escalation. Package installation in the base images is a separate build step. The tests neither publish ports nor access a production bucket. Each run creates a local MinIO server on loopback, temporary credentials and a bucket per app. The runner removes its containers and temporary directory on exit. Podman keeps build images and layers.

The suite builds Release servers for Ombi and the [combined Jellyfin image](JELLYFIN.md), builds debug Arr binaries, compiles Python application modules and builds headless qBittorrent with WebUI. It runs the compiled storage providers against MinIO in read-only and writable modes, checks for incomplete multipart uploads and abandoned temporary objects, starts application servers, and loads saved storage settings over HTTP. The probes use disposable credentials. The qBittorrent test uses local-only WebUI access in its temporary profile. It suppresses the file-sharing notice for synthetic torrents restricted to loopback.

The live test creates two private one-piece torrents. It supplies bytes from a local test peer, sets distinct download and save paths and waits for automatic completion. It verifies the uploaded object, local source removal, the reverse move's previous object version and delete marker, and the final local SHA-256. The separate C++ probe covers multipart writes, multi-file pieces, rename, collisions, failed transfers and retained sources.

Readarr and Ombi target .NET 10 directly. Readarr uses the bundled Mono.Posix musl helper beside the assembly in the debug layout. C# integration builds disable analyzers. The UI checks retrieve HTML and local linked scripts and styles over HTTP. They do not execute browser JavaScript.

The storage probes stream 1 GiB plus 123 bytes through each application's native provider, compare every byte on read and independently verify SHA-256 with boto3. Allow disk space for temporary MinIO data and the qBittorrent local relocation destination. The combined image test uses a disposable Jellyfin instance, configures the bucket over its private settings API, restarts and exercises the listener boundary and authenticated file listing. Never run the setup script against a production instance.
