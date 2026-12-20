#!/bin/sh
set -eu
test "$(id -u)" = 1000
grep -Eq '^CapEff:[[:space:]]+0+$' /proc/self/status
grep -Eq '^NoNewPrivs:[[:space:]]+1$' /proc/self/status
ldd 2>&1 | grep musl
export MEDIA_PRIMARY_REQUIRED=1
endpoint=http://127.0.0.1:9000
bucket=probe-$(echo "$APP" | tr A-Z a-z)
for mode in primary-ro primary;do
 export MEDIA_SETTINGS_DIR=$(mktemp -d)
 dir=$MEDIA_SETTINGS_DIR/$APP
 mkdir -m700 "$dir"
 hash=$(printf '%s\n%s\n%s' "$endpoint" "$bucket" "$mode"|sha256sum|cut -c1-24)
 root=$dir/store-$hash/objects
 printf '{"Mode":"%s","Endpoint":"%s","Bucket":"%s","Prefix":"%s","Region":"us-east-1","PathStyle":"yes","Access":"%s","Secret":"%s"}' "$mode" "$endpoint" "$bucket" "$mode" "$MINIO_ROOT_USER" "$MINIO_ROOT_PASSWORD" >"$dir/settings.json"
 case $APP in
 qBittorrent) build/src/base/qbt_s3_test "$root" "$mode" "$APP";;
 Bazarr|sabnzbd) /tmp/venv/bin/python tests/python_provider.py "$root" "$mode" "$APP";;
 *) if [ "${RELEASE_PROBE:-}" = 1 ]; then
       dotnet /tmp/check/check.dll "$root" "$mode" "$APP" /jellyfin MediaBrowser.Model
    else
       bash tests/dotnet-test.sh "$root" "$mode" "$APP"
    fi;;
 esac
 test ! -e "$root"
 echo "$APP $mode passed"
done
