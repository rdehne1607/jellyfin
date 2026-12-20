#!/bin/sh
set -eu
export DOTNET_PROCESSOR_COUNT=3
dotnet publish jellyfin/Jellyfin.Server/Jellyfin.Server.csproj -c Release -r linux-musl-x64 --self-contained false -o /tmp/server --source "${FEED:-/feed}" -p:UseAppHost=false -p:NuGetAudit=false -p:RunAnalyzers=false -p:TreatWarningsAsErrors=false -m:1 -v:q
test -s /tmp/server/AWSSDK.S3.dll
test -s /tmp/server/Jellyfin.Database.Providers.PostgreSQL.dll
