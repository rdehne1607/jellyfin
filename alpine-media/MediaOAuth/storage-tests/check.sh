#!/bin/sh
# Run from the directory containing all application checkouts.
set -eu
tests=$(realpath MediaOAuth/storage-tests)
export MEDIA_PRIMARY_REQUIRED=1
if test "$#" = 0; then
  set -- Radarr Sonarr Lidarr Readarr jellyfin Ombi sabnzbd Bazarr qBittorrent
fi
for app do
  case "$app" in
    Bazarr) probe="$tests/python_provider.py";;
    sabnzbd) probe="$tests/python_provider.py";;
    qBittorrent)
      build=${QBT_BUILD:-qBittorrent/build}
      cmake --build "$build" --target qbt_s3_test
      probe=$(find "$build" -type f -name qbt_s3_test -print -quit)
      test -x "$probe";;
    *) probe="$tests/dotnet-test.sh"
       if [ -z "${built:-}" ]; then
         dotnet build "$tests/check.csproj" -p:NuGetAudit=false
         built=yes
       fi;;
  esac
  python3 "$tests/scenario.py" "$app" "$probe"
done
