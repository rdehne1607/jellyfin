#!/bin/bash
# Run from any directory with the application checkouts next to MediaOAuth.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(realpath "$here/../..")
export RUN_DIR=$(mktemp -d)
export RUN_ID="alpine-media-$(openssl rand -hex 6)"
export MINIO_ROOT_USER=integration
export MINIO_ROOT_PASSWORD=$(openssl rand -hex 32)
cd "$RUN_DIR"
[[ $(podman info --format '{{.Host.Security.Rootless}}') = true ]]
apps=(Radarr Sonarr Lidarr Readarr jellyfin Ombi Bazarr sabnzbd qBittorrent)
active=()
cleanup() {
    for ((i=${#active[@]}-1;i>=0;i--)); do
        podman rm --force "$RUN_ID-${active[i]}" >/dev/null || true
    done
    # Only delete the private staging directory allocated above.
    if [[ "$PWD" == "$RUN_DIR" && -n "$RUN_DIR" ]]; then
        cd "$here"
        rm -rf -- "$RUN_DIR"
    fi
}
trap cleanup EXIT
mkdir feed source
# Use an offline feed from a populated NuGet cache. No host credentials enter the containers.
find "${NUGET_PACKAGES:-$HOME/.nuget/packages}" -name '*.nupkg' -exec cp --reflink=auto -t feed {} +
chmod -R a+rX feed
for pkg in lib.harmony:2.4.3;do
 id=${pkg%:*};version=${pkg#*:};file=$id.$version.nupkg
 [[ -f feed/$file ]] || curl -fsSL "https://api.nuget.org/v3-flatcontainer/$id/$version/$file" -o "feed/$file"
done
curl -fsSL https://codeload.github.com/jpbarrette/curlpp/tar.gz/refs/tags/v0.8.1 -o curlpp.tar.gz
curl -fsSL https://codeload.github.com/minio/minio-cpp/tar.gz/refs/tags/v0.4.0 -o minio.tar.gz
echo '97e3819bdcffc3e4047b6ac57ca14e04af85380bd93afe314bee9dd5c7f46a0a  curlpp.tar.gz
31cca03d32a3a27955d21764e3719097895f243f3b3add932f3c207758624eda  minio.tar.gz' | sha256sum -c -
tar -cf tests.tar --transform=s/storage-tests/tests/ -C "$root/MediaOAuth" --exclude=bin --exclude=obj storage-tests alpine
for stage in server managed python torrent; do
    podman build --target "$stage" -t "localhost/media-check-$stage" "$here"
done
start() {
    bash "$here/start.sh" "$1"
    active+=("$1")
}
start minio
start seed
port=16100
for app in "${apps[@]}"; do
    (cd "$root/$app"; git ls-files --cached --others --exclude-standard -z | tar --null --no-recursion -T - -cf -) >"source/$app.tar"
    start "$app"
    case "$app" in
        qBittorrent)
            for file in curlpp.tar.gz minio.tar.gz; do
                podman exec -i "$RUN_ID-$app" tar xzf - <"$file"
            done
            podman exec "$RUN_ID-$app" sh alpine/torrent.sh;;
        Bazarr|sabnzbd) podman exec "$RUN_ID-$app" sh alpine/python.sh;;
        *) podman exec "$RUN_ID-$app" sh alpine/managed.sh;;
    esac
    if [[ $app == jellyfin ]];then
        mkdir image
        podman exec -i "$RUN_ID-jellyfin" sh <"$here/publish.sh"
        podman exec "$RUN_ID-jellyfin" tar cf - server | tar xf - -C image
        tag=localhost/jellyfin-media:13.0.0-split
        bash "$here/image.sh" image "$tag"
        active+=(combined)
        bash "$here/combined.sh" "$tag"
        podman stop -t 10 "$RUN_ID-combined"
        continue
    fi
    bash "$here/verify.sh" "$app"
    if [[ $app != qBittorrent ]]; then
        ((port+=1))
        bash "$here/http.sh" "$app" "$port"
        podman stop -t 8 "$RUN_ID-$app"
    fi
done
bash "$here/live.sh"
