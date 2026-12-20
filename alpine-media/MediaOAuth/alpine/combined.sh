#!/bin/bash
# Requires the disposable seed, MinIO and Jellyfin build containers from run.sh.
set -euo pipefail
here=$(dirname "$0")
name=${RUN_ID:?}-combined
seed=$RUN_ID-seed
flags=(-e MINIO_ROOT_USER -e MINIO_ROOT_PASSWORD -e MEDIA_LARGE_TEST=1)
podman exec "${flags[@]}" "$seed" python3 alpine/bucket.py jellyfin seed
podman run -d --name "$name" --network="container:$RUN_ID-minio" --cap-drop=all --security-opt=no-new-privileges "$1"
for step in save load;do
    if [[ $step == load ]];then podman restart -t 20 "$name";fi
    podman exec "$name" sh -ec 'for i in $(seq 1 180);do
        if curl -fs --max-time 3 http://127.0.0.1:8096/health | grep -qi healthy &&
           curl -fs --max-time 3 http://127.0.0.1:8097/media-settings | grep -q "Storage and OAuth";then exit 0;fi
        sleep 2
    done;exit 1'
    SETTINGS_KEY=$(podman exec "$name" cat /config/media-native/jellyfin/admin.key)
    export SETTINGS_KEY
    podman exec -i "${flags[@]}" -e SETTINGS_KEY "$seed" python3 - "$step" <"$here/combined.py"
done
podman exec -i "$seed" python3 - jellyfin 8097 <"$here/web.py"
podman exec -i "${flags[@]}" -e SETTINGS_KEY "$seed" python3 - <"$here/jellyfin-api.py"
podman exec "$RUN_ID-jellyfin" tar -C /tmp/tests/bin/Debug/net10.0 -cf - . |
    podman exec -i "$name" sh -ec 'mkdir /tmp/check;tar xf - -C /tmp/check'
podman exec -i "${flags[@]}" -e APP=jellyfin -e RELEASE_PROBE=1 "$name" sh <"$here/probe.sh"
podman exec "${flags[@]}" "$seed" python3 alpine/bucket.py jellyfin verify
