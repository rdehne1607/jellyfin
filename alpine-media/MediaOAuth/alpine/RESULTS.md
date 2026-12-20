# Alpine and MinIO integration results

All nine applications ran in separate rootless Podman containers as UID 1000 with zero effective capabilities and privilege escalation disabled. Each passed read-only and writable storage checks against an isolated MinIO RELEASE.2025-10-15T17-29-55Z instance. Each provider wrote and reread 1,073,741,947 bytes. An independent boto3 reader verified SHA-256 `d7dabee0584b5ca08fe9d446f0199947d26f0450bd8ea36adb28e77413ee59bf` on all nine objects. No incomplete multipart uploads remained at verification.

| Application | Runtime or build | Live UI and settings | Large transfer |
| --- | --- | --- | --- |
| Radarr | .NET 10, webpack | 3 assets | Pass |
| Sonarr | .NET 10, Vite | 2 assets | Pass |
| Lidarr | .NET 10, webpack | 3 assets | Pass |
| Readarr | Native .NET 10, webpack | 3 assets | Pass |
| Ombi | Native .NET 10 Release, Angular | 5 assets | Pass |
| Jellyfin | .NET 10 Release, rebuilt fork | 32 assets per listener | Pass |
| Bazarr | Python, Vite | 6 assets | Pass |
| SABnzbd | Python, bundled templates | 4 assets | Pass |
| qBittorrent | v5.4.0alpha1, Qt WebUI | 29 assets | Pass |

The managed applications ran on Alpine 3.24.4 with musl 1.2.6. The Python and C++ applications ran on Alpine 3.23.8 with musl 1.2.5. Both Readarr and Ombi runtime configurations reported net10.0. No framework roll-forward override was used.

## Jellyfin

The [combined image](JELLYFIN.md) passed private settings save, bucket listing, restart, credential masking and active storage checks. Both ports served the rebuilt web client. Port 8096 allowed a viewer login and rejected the administrator token. Setup, SCIM and native settings routes returned 404 on that port. Port 8097 allowed setup, administrator login and an authenticated MinIO directory listing. A second instance scanned a synthetic WAV file from MinIO. Full playback and the requested 9,000-byte range matched the source. The independent large transfer probe loaded the Release assemblies directly from the image.

## qBittorrent

The C++ test moved the large file from S3 to local storage and back, then verified local source removal and the independent remote checksum. It also covered multi-file pieces, collision handling and retention after a forced copy failure. Two separate private torrents completed from a loopback peer through the real WebUI. Completion automatically moved 12,000 bytes from local to S3 and 14,400 bytes from S3 to local. The reverse move had a matching previous MinIO version, delete marker and final local checksum.

## Coverage

See [selected test output](results.txt) and [rerun instructions](README.md). These checks ran in stages, including retries after fixes. The consolidated runner has been syntax checked. Production JavaScript bundles were built on the host and served from Alpine. HTML, local scripts, styles and settings were requested over HTTP. The large transfers exercise the actual storage providers. Browser interactions, every application's complete import workflow, external OAuth and SCIM providers, hardware transcoding, public torrent peers and full upstream test suites were outside this run. Managed integration builds disabled analyzers and most allowed warnings.
