#!/bin/bash
set -euo pipefail
cd "${RUN_DIR:?}"
name="$RUN_ID-$1"
flags=(--cap-drop=all --security-opt=no-new-privileges --user=1000:1000 -e HOME=/tmp -e APP="$1")
if [[ "$1" == minio ]]; then
  podman run -d --name "$name" "${flags[@]}" -e MINIO_ROOT_USER -e MINIO_ROOT_PASSWORD localhost/media-check-server
  exit
fi
case $1 in
qBittorrent) image=torrent;;
sabnzbd|Bazarr|seed) image=python;;
*) image=managed;flags+=(-v "$PWD/feed:/feed:ro,z");;
esac
podman run -d --name "$name" --network="container:$RUN_ID-minio" "${flags[@]}" -w /tmp localhost/media-check-"$image" sleep infinity
podman exec "$name" sh -ec 'id;cat /etc/alpine-release;ldd 2>&1|head -2;grep -E "CapEff|NoNewPrivs" /proc/self/status'
if [[ $1 != seed ]];then
 podman exec -i "$name" sh -ec 'mkdir "$APP";tar -xf - -C "$APP"' <"source/$1.tar"
fi
podman exec -i "$name" tar -xf - <tests.tar
