# Stage 1: Build & publish (runs natively on BUILDPLATFORM for fast multi-arch builds)
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY ["SoundChangerBlazorServer/SoundChangerBlazorServer.csproj", "SoundChangerBlazorServer/"]
COPY ["SoundChanger.Core/SoundChanger.Core.csproj", "SoundChanger.Core/"]
COPY ["SoundChanger.Infrastructure/SoundChanger.Infrastructure.csproj", "SoundChanger.Infrastructure/"]
RUN dotnet restore "SoundChangerBlazorServer/SoundChangerBlazorServer.csproj"

COPY . .
WORKDIR "/src/SoundChangerBlazorServer"
RUN dotnet publish "SoundChangerBlazorServer.csproj" -c Release --no-restore -o /app/publish /p:UseAppHost=false

# Stage 2: Download & verify pinned standalone yt-dlp binary for target architecture
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS ytdlp
ARG TARGETARCH
ARG YTDLP_VERSION=2026.12.12
ARG YTDLP_SHA256_AMD64=57fb976d662123be366065e364f0f4a8924007c2988c7b1ca3b309201333cc7a
ARG YTDLP_SHA256_ARM64=13bfe554bc33a4c476a57f95484ddc3003a67d57381002ce2193005b84cbb81a

RUN set -eux; \
    arch="${TARGETARCH:-$(dpkg --print-architecture)}"; \
    case "${arch}" in \
        amd64) asset="yt-dlp_linux"; expected_sha="${YTDLP_SHA256_AMD64}" ;; \
        arm64) asset="yt-dlp_linux_aarch64"; expected_sha="${YTDLP_SHA256_ARM64}" ;; \
        *) echo "Unsupported TARGETARCH: ${arch}" >&2; exit 1 ;; \
    esac; \
    base_url="https://github.com/yt-dlp/yt-dlp/releases/download/${YTDLP_VERSION}"; \
    curl -fsSL "${base_url}/${asset}" -o "/tmp/${asset}"; \
    curl -fsSL "${base_url}/SHA2-256SUMS" -o /tmp/SHA2-256SUMS; \
    grep -E "  ${asset}\$" /tmp/SHA2-256SUMS > /tmp/expected.sha256; \
    grep -q "^${expected_sha}  ${asset}\$" /tmp/expected.sha256; \
    (cd /tmp && sha256sum -c /tmp/expected.sha256); \
    install -m 0755 "/tmp/${asset}" /yt-dlp

# Stage 3: Minimal non-root runtime
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final

# Install ffmpeg (with ffprobe) and CA certificates for HTTPS/YouTube.
# python3 and curl are intentionally omitted; yt-dlp is copied as a verified standalone binary.
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg ca-certificates \
    && rm -rf /var/lib/apt/lists/*

COPY --from=ytdlp /yt-dlp /usr/local/bin/yt-dlp

WORKDIR /app
COPY --from=build /app/publish .

# Pre-create writable runtime directories owned by the built-in non-root app user ($APP_UID = 1654),
# and install a small bash /dev/tcp healthcheck probe (curl is intentionally omitted).
RUN mkdir -p /app/App_Data/Audio /app/DataProtectionKeys \
    && chown -R "$APP_UID:$APP_UID" /app/App_Data /app/DataProtectionKeys \
    && printf '%s\n' \
        '#!/usr/bin/env bash' \
        'set -euo pipefail' \
        'port="${ASPNETCORE_HTTP_PORTS:-8080}"' \
        'exec 3<>"/dev/tcp/127.0.0.1/${port%%;*}"' \
        'printf '\''GET /health HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n'\'' >&3' \
        'head -n 1 <&3 | grep -q '\'' 200 '\''' \
        > /usr/local/bin/healthcheck \
    && chmod 0755 /usr/local/bin/healthcheck

# Keep user caches/home in /tmp so read_only rootfs + tmpfs /tmp works cleanly.
ENV HOME=/tmp \
    XDG_CACHE_HOME=/tmp/.cache

USER $APP_UID
EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD ["/usr/local/bin/healthcheck"]

ENTRYPOINT ["dotnet", "SoundChangerBlazorServer.dll"]
