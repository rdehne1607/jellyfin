# Combined Jellyfin image

Pull `ghcr.io/rdehne1607/jellyfin:13.0.0-split-alpine` on Linux amd64. The application runs directly as UID 1000. Restrict administration to a private network.

```sh
podman run -d --name jellyfin-media --cap-drop=all --security-opt=no-new-privileges \
  -p 127.0.0.1:8096:8096 -p 127.0.0.1:8097:8097 \
  -v jellyfin-media-config:/config:U -v jellyfin-media-cache:/cache:U \
  ghcr.io/rdehne1607/jellyfin:13.0.0-split-alpine
```

Complete setup and access /media-settings on port 8097. See [listener rules](../PRIVATE-API.md), [storage](../STORAGE.md) and [SCIM](../SCIM.md).

To rebuild, clone this branch into a directory named jellyfin. From its parent directory run the following in a clean workspace. The included MediaOAuth suite uses sibling repositories by name.

```sh
cp -a jellyfin/alpine-media/MediaOAuth .
git clone https://github.com/rdehne1607/jellyfin-web.git
git -C jellyfin-web checkout e19b4f725e4ac79657f0bc69ed8087c384b1d374
bash MediaOAuth/alpine/build-jellyfin.sh
```

To run the [integration suite](MediaOAuth/alpine/README.md), clone the media-alpine branches of Radarr, Sonarr, Lidarr, Readarr, Ombi, Bazarr, sabnzbd and qBittorrent into the same parent directory before running the test instructions.
