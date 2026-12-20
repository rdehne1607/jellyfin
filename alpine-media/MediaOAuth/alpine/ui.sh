#!/bin/bash
# Node 24 and Yarn Classic. The Python and Qt clients are built with their servers.
set -euo pipefail
root=$(realpath "$(dirname "$0")/../..")
export NG_CLI_ANALYTICS=false NG_BUILD_MAX_WORKERS=3 NODE_OPTIONS=--max-old-space-size=6144
if [[ $# == 0 ]]; then set -- Radarr Sonarr Lidarr Readarr Ombi Bazarr jellyfin-web;fi
for app do
    cd "$root/$app"
    case "$app" in
        Ombi) cd src/Ombi/ClientApp; yarn install --frozen-lockfile --non-interactive; npm run build;;
        Bazarr) cd frontend; npm ci --no-audit --no-fund; npm run build;;
        jellyfin-web) npm ci --no-audit --no-fund; npm run build:production;;
        Radarr|Sonarr|Lidarr|Readarr)
            yarn install --frozen-lockfile --ignore-scripts --ignore-engines --non-interactive
            if [[ $app == Sonarr ]];then npm run build
            else ./node_modules/.bin/webpack --config ./frontend/build/webpack.config.js --env production; fi;;
        *) echo "Unknown frontend $app" >&2;exit 1;;
    esac
done
