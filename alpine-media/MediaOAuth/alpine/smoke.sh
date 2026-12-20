#!/bin/sh
set -eu
export MEDIA_SETTINGS_DIR=$(mktemp -d)
export MEDIA_PRIMARY_REQUIRED=1 DOTNET_PROCESSOR_COUNT=2
dir=$MEDIA_SETTINGS_DIR/$APP
mkdir -m700 "$dir"
bucket=probe-$(echo "$APP"|tr A-Z a-z)
printf '{"Mode":"primary","Endpoint":"http://127.0.0.1:9000","Region":"us-east-1","Access":"%s","Secret":"%s","PathStyle":"yes","Prefix":"primary","Bucket":"%s"}' "$MINIO_ROOT_USER" "$MINIO_ROOT_PASSWORD" "$bucket" >"$dir/settings.json"
unset MINIO_ROOT_USER MINIO_ROOT_PASSWORD
base=$(mktemp -d)
echo "$base" >smoke-dir
case "$APP" in
 Radarr|Sonarr|Lidarr|Readarr)
  printf '<Config><BindAddress>127.0.0.1</BindAddress><Port>%s</Port><LaunchBrowser>False</LaunchBrowser></Config>' "$PORT" >"$base/config.xml"
  set -- dotnet "$APP"/_output/net*/"$APP".dll -nobrowser "-data=$base";;
 Ombi) cd Ombi/src/Ombi/bin/Release/net10.0;set -- dotnet Ombi.dll --host "http://127.0.0.1:$PORT" --storage "$base";;
 jellyfin) export JELLYFIN_AdminPort=8097;set -- dotnet jellyfin/Jellyfin.Server/bin/Debug/net10.0/jellyfin.dll --webdir /tmp/web --datadir "$base";;
 Bazarr) set -- venv/bin/python Bazarr/bazarr.py -c "$base" -p "$PORT" --no-update --no-tasks --no-signalr;;
 sabnzbd) set -- venv/bin/python sabnzbd/SABnzbd.py -s "127.0.0.1:$PORT" -b 0 -f "$base/sabnzbd.ini";;
esac
"$@" >/tmp/smoke.log 2>&1 &
pid=$!
trap 'kill "$pid" 2>/dev/null || true' EXIT
for i in $(seq 1 420);do
 if ! kill -0 "$pid" 2>/dev/null; then echo "$APP exited during startup";exit 1;fi
 url=http://127.0.0.1:$PORT/media-settings
 if wget -q -T 4 -O "$base/page" "$url" 2>/dev/null && grep -q 'Storage and OAuth' "$base/page";then
   key=$(cat "$dir/admin.key")
   wget -q -T 10 -O "$base/response" --post-data="payload={\"action\":\"load\",\"key\":\"$key\"}" "$url"
   grep -q "$bucket" "$base/response"
   grep -q '/objects' "$base/response"
   echo "$APP live settings load passed"
   if [ -n "${WEB_RUN:-}" ];then
     touch "/tmp/$WEB_RUN.ready"
     for try in $(seq 1 180);do test ! -f "/tmp/$WEB_RUN.done" || exit 0;sleep 1;done
     exit 1
   fi
   exit 0
 fi
 sleep 1
done
exit 1
