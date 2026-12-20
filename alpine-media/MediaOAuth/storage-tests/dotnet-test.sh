#!/bin/bash
case "$3" in
jellyfin) bin=jellyfin/Jellyfin.Server/bin/Debug/net10.0; dll=MediaBrowser.Model;;
Ombi) bin=Ombi/src/Ombi/bin/Release/net10.0;dll=Ombi.Helpers;;
Readarr) bin=Readarr/_output/net10.0;dll=Readarr.Common;;
*) bin=$3/_output/net10.0;dll=$3.Common;;
esac
exec dotnet "$(dirname "$0")/bin/Debug/net10.0/check.dll" "$@" "$bin" "$dll"
