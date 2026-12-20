# The split server source at 998749d is merged into the published Alpine server.
# Preserve the fork's web configuration, without importing Debian executables.
FROM ghcr.io/rdehne1607/jellyfin@sha256:62f8c2c1aa0c19d913ed9c0f40e83abd93cf62571cc2dda37fa81e4da357e64e AS split
FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS runtime
RUN apk add --no-cache icu-libs icu-data-full sqlite-libs fontconfig font-dejavu ffmpeg tzdata ca-certificates curl \
 && mkdir -p /config /cache && chown 1000:1000 /config /cache
ENV HOME=/config DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false JELLYFIN_AdminPort=8097 \
    JELLYFIN_DATA_DIR=/config JELLYFIN_CONFIG_DIR=/config/config JELLYFIN_LOG_DIR=/config/log \
    JELLYFIN_CACHE_DIR=/cache XDG_CACHE_HOME=/cache MEDIA_SETTINGS_DIR=/config/media-native \
    JELLYFIN_WEB_DIR=/jellyfin/jellyfin-web JELLYFIN_FFMPEG=/usr/bin/ffmpeg
WORKDIR /jellyfin
FROM runtime AS combined
LABEL org.opencontainers.image.title="Jellyfin split API with native S3" \
      org.opencontainers.image.source="https://github.com/rdehne1607/jellyfin" \
      io.media.split-source="998749d816e9233949d42c8d2a75dde1ce92dce1" \
      io.media.split-image="ghcr.io/rdehne1607/jellyfin:13.0.0-custom.20261220"
COPY server/ ./
COPY web/ ./jellyfin-web/
COPY --from=split /jellyfin/jellyfin-web/config.json ./jellyfin-web/config.json
USER 1000:1000
EXPOSE 8096
HEALTHCHECK --start-period=120s --interval=30s CMD curl -fsS http://127.0.0.1:8096/health || exit 1
ENTRYPOINT ["dotnet","/jellyfin/jellyfin.dll"]
