#!/bin/bash
# Build only the combined image from the sibling checkouts, without a test network.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(realpath "$here/../..")
tag=${1:-localhost/jellyfin-media:13.0.0-split}
test "$(podman info --format '{{.Host.Security.Rootless}}')" = true
if [[ ${SKIP_WEB_BUILD:-0} != 1 ]];then bash "$here/ui.sh" jellyfin-web;fi
test -s "$root/jellyfin-web/dist/index.html"
work=$(mktemp -d)
name=jellyfin-compile-$(openssl rand -hex 8)
cleanup() {
    podman rm -ft 1 "$name" >/dev/null 2>&1 || true
    rm -rf -- "$work"
}
trap cleanup EXIT
podman build --target managed -t localhost/media-check-managed "$here"
podman run -d --name "$name" --cap-drop=all --security-opt=no-new-privileges \
    --user=1000:1000 -w /tmp -e HOME=/tmp localhost/media-check-managed sleep infinity
(cd "$root/jellyfin";git ls-files --cached --others --exclude-standard -z | tar --null --no-recursion -T - -cf -) |
    podman exec -i "$name" sh -ec 'mkdir jellyfin; tar -xf - -C jellyfin'
podman exec -i -e FEED=https://api.nuget.org/v3/index.json "$name" sh <"$here/publish.sh"
podman exec "$name" tar cf - server | tar xf - -C "$work"
bash "$here/image.sh" "$work" "$tag"
