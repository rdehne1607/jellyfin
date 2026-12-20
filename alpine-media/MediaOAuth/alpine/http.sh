#!/bin/bash
set -euo pipefail
here=$(dirname "$0")
name=$RUN_ID-$1
export PORT=$2 WEB_RUN="web-$RANDOM-$$"
if [[ $1 == jellyfin ]];then PORT=8097;fi
bash "$here/assets.sh" "$1"
podman exec -i -e PORT -e WEB_RUN -e MINIO_ROOT_USER -e MINIO_ROOT_PASSWORD "$name" sh <"$here/smoke.sh" &
pid=$!
trap 'podman exec "$name" touch "/tmp/$WEB_RUN.done" || true;wait "$pid" || true' EXIT
while ! podman exec "$name" test -e "/tmp/$WEB_RUN.ready";do
    if ! kill -0 "$pid" 2>/dev/null;then exit 1;fi
    sleep 3
done
podman exec -i "$RUN_ID-seed" python3 - "$1" "$PORT" <"$here/web.py"
