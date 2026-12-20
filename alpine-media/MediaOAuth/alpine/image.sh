#!/bin/bash
# Assemble from the server published by publish.sh and the fork's production web build.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
context=$(realpath "${1:?Pass a staging directory containing server/}")
tag=${2:-localhost/jellyfin-media:13.0.0-split}
test -s "$context/server/jellyfin.dll"
test -s "$context/server/AWSSDK.S3.dll"
test -s "$context/server/Jellyfin.Database.Providers.PostgreSQL.dll"
test -s "$here/../../jellyfin-web/dist/index.html"
mkdir "$context/web"
cp -a --reflink=auto "$here/../../jellyfin-web/dist/." "$context/web/"
podman build -f "$here/Jellyfin.Containerfile" -t "$tag" "$context"
