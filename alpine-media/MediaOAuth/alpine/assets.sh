#!/bin/bash
# Copy only built UI files, never the host's backend output or node_modules.
set -euo pipefail
root=$(realpath "$(dirname "$0")/../..")
case "$1" in
    Readarr|Sonarr|Radarr|Lidarr) source=$1/_output/UI;dest=$1/_output/net10.0/UI;;
    Ombi) source=Ombi/src/Ombi/ClientApp/dist/browser;dest=Ombi/src/Ombi/bin/Release/net10.0/ClientApp/dist/browser;;
    Bazarr) source=Bazarr/frontend/build;dest=$source;;
    jellyfin) source=jellyfin-web/dist;dest=web;;
    sabnzbd|qBittorrent) exit 0;;
esac
test -s "$root/$source/index.html"
tar -C "$root/$source" -cf - . | podman exec -i "$RUN_ID-$1" sh -ec 'mkdir -p "$1"; tar xf - -C "$1"' sh "$dest"
