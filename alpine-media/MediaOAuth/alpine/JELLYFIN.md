# Jellyfin combined image

One x86-64 Alpine image runs one .NET 10 server and serves the rebuilt web client on two listeners. It combines the split API from `ghcr.io/rdehne1607/jellyfin:13.0.0-custom.20261220` (server revision `998749d816e9233949d42c8d2a75dde1ce92dce1`) with the local native AWS SDK storage, OAuth, service credentials, SCIM and settings UI. The [build file](Jellyfin.Containerfile) pins the published manifest and copies its client configuration. The compiled server comes from the merged checkout. The image uses Alpine FFmpeg. It does not inherit Debian binaries, drivers or hardware acceleration settings.

## Run

From the outputs directory, load the archive if the tagged image is absent. The example uses two new Podman volumes. Use a fresh instance for testing and back up existing application data before migrating.

```sh
podman load -i jellyfin-media-13.0.0-split.oci.tar
podman run -d --name jellyfin-media --cap-drop=all --security-opt=no-new-privileges \
  -p 127.0.0.1:8096:8096 -p 127.0.0.1:8097:8097 \
  -v jellyfin-media-config:/config:U -v jellyfin-media-cache:/cache:U \
  localhost/jellyfin-media:13.0.0-split
```

1. Complete setup at [the private UI](http://127.0.0.1:8097/web/). The [client UI](http://127.0.0.1:8096/web/) is for regular accounts. Both listeners share the database. Keep port 8097 private, including on container networks. Both listeners use HTTP. Use separate HTTPS reverse proxy origins for remote access.
2. Read the settings key locally with `podman exec jellyfin-media cat /config/media-native/jellyfin/admin.key`. Keep it private. Open [Storage and OAuth](http://127.0.0.1:8097/media-settings) and configure S3 and identity settings. Use an HTTPS S3 endpoint reachable inside the container. For MinIO select path-style addressing. Use a dedicated prefix and least-privilege credentials.
3. Test the bucket, save and restart with `podman restart jellyfin-media`. Add the displayed object root as a library location. Keep configuration, database and cache local. To require a successful S3 check on subsequent starts, recreate the container with the same volumes and `-e MEDIA_PRIMARY_REQUIRED=1` after configuring the bucket.
4. Use the private origin for SCIM provisioning and privileged integrations. See [listener rules](../../jellyfin/PRIVATE-API.md), [SCIM](../../jellyfin/SCIM.md) and [storage limitations](../../jellyfin/STORAGE.md). External tools that require filesystem paths need separate validation.

## Rebuild just Jellyfin

From outputs run `bash MediaOAuth/alpine/build-jellyfin.sh` with rootless Podman, Node 24, npm, Git, GNU tar and OpenSSL. This builds the fork's web client, publishes the merged server in an unprivileged Alpine SDK container and assembles the image. Set `SKIP_WEB_BUILD=1` to reuse an existing production web build. To export, run `podman save --format oci-archive -o jellyfin-media-13.0.0-split.oci.tar localhost/jellyfin-media:13.0.0-split`.
