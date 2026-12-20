#!/bin/bash
set -euo pipefail
q="$RUN_ID-qBittorrent"
seed="$RUN_ID-seed"
export OBJECT_ROOT=/tmp/live-settings/qBittorrent/store-$(printf 'http://127.0.0.1:9000\nprobe-qbittorrent\nprimary'|sha256sum|cut -c1-24)/objects
podman exec -i -e MINIO_ROOT_USER -e MINIO_ROOT_PASSWORD "$q" sh -e <<'SETUP'
home=$(mktemp -d)
echo "$home" >profile.path
mkdir -p "$home"/.config/qBittorrent live-settings/qBittorrent incomplete completed
printf '{"Mode":"primary","Endpoint":"http://127.0.0.1:9000","Bucket":"probe-qbittorrent","Prefix":"primary","Region":"us-east-1","PathStyle":"yes","Access":"%s","Secret":"%s"}' "$MINIO_ROOT_USER" "$MINIO_ROOT_PASSWORD" >live-settings/qBittorrent/settings.json
cat >"$home"/.config/qBittorrent/qBittorrent.conf <<'CONF'
[Preferences]
WebUI\Address=127.0.0.1
WebUI\LocalHostAuth=false
Connection\UPnP=false
[BitTorrent]
Session\Interface=lo
Session\Encryption=2
Session\InterfaceName=lo
Session\DHTEnabled=false
Session\PeXEnabled=false
Session\LSDEnabled=false
CONF
SETUP
podman exec -d -e HOME="$(podman exec "$q" cat profile.path)" -e MEDIA_PRIMARY_REQUIRED=1 -e MEDIA_SETTINGS_DIR=/tmp/live-settings "$q" sh -c 'echo $$ >live.pid;exec build/qbittorrent-nox --confirm-legal-notice --webui-port=18289 >live.log 2>&1'
trap 'podman exec "$q" sh -c '\''kill -TERM "$(cat live.pid)" 2>/dev/null || true'\''' EXIT
for i in {1..60};do
    if podman exec "$q" test -s live-settings/qBittorrent/admin.key;then break;fi
    sleep 1
done
podman exec -i "$seed" python3 - qBittorrent 18289 <"$(dirname "$0")/web.py"
QBT_TEST_KEY=$(podman exec "$q" cat live-settings/qBittorrent/admin.key)
export QBT_TEST_KEY
podman exec -i -e QBT_TEST_KEY -e OBJECT_ROOT -e MINIO_ROOT_USER -e MINIO_ROOT_PASSWORD "$seed" python3 -u - <"$(dirname "$0")/live.py"
podman exec -e OBJECT_ROOT "$q" sh -ec 'test ! -e "$OBJECT_ROOT";test ! -e incomplete/upload.bin;test -f completed/download.bin;test "$(sha256sum completed/download.bin |cut -d" " -f1)" = "'"$(python3 -c 'import hashlib;print(hashlib.sha256(b"download.bin"*1200).hexdigest())')"'";echo "Local source removed and destination SHA-256 matched"'
