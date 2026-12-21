# Stage 1: Build & publish (runs natively on BUILDPLATFORM for fast multi-arch builds)
FROM --platform=${BUILDPLATFORM:-linux/amd64} mcr.microsoft.com/dotnet/sdk:11.0@sha256:2a660309f71c98a08ed4f643fa97af262918c1ceb692121c05b08ad9b5e36e01 AS build
ARG TARGETARCH
WORKDIR /src

COPY ["SoundChangerBlazorServer/SoundChangerBlazorServer.csproj", "SoundChangerBlazorServer/"]
COPY ["SoundChanger.Core/SoundChanger.Core.csproj", "SoundChanger.Core/"]
COPY ["SoundChanger.Infrastructure/SoundChanger.Infrastructure.csproj", "SoundChanger.Infrastructure/"]
# TARGETARCH is empty under the classic builder (Testcontainers): fall back to the build host arch.
RUN arch="${TARGETARCH:-$(dpkg --print-architecture)}" \
    && dotnet restore "SoundChangerBlazorServer/SoundChangerBlazorServer.csproj" -a "$arch"

COPY . .
WORKDIR "/src/SoundChangerBlazorServer"
ARG GIT_SHA=
RUN arch="${TARGETARCH:-$(dpkg --print-architecture)}" \
    && dotnet publish "SoundChangerBlazorServer.csproj" -c Release -a "$arch" --self-contained false --no-restore \
         -o /app/publish -p:UseAppHost=false \
         -p:EnableSourceControlManagerQueries=false -p:SourceRevisionId="${GIT_SHA}"

# Stage 2: Download & verify pinned standalone yt-dlp binary for target architecture
FROM --platform=${BUILDPLATFORM:-linux/amd64} mcr.microsoft.com/dotnet/sdk:11.0@sha256:2a660309f71c98a08ed4f643fa97af262918c1ceb692121c05b08ad9b5e36e01 AS ytdlp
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
    echo "${expected_sha}  /tmp/${asset}" | sha256sum -c -; \
    install -m 0755 "/tmp/${asset}" /yt-dlp

# Stage 3: Minimal non-root runtime
FROM mcr.microsoft.com/dotnet/aspnet:11.0@sha256:5cc5fe85eb117efd296c76547c44d24ff2aea1e90000a881f0a1c15748efda60 AS final

# Install ffmpeg (with ffprobe); ca-certificates is already included in the aspnet base image.
# python3 and curl are intentionally omitted; yt-dlp is copied as a verified standalone binary.
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg \
    && rm -rf /var/lib/apt/lists/*

COPY --from=ytdlp /yt-dlp /usr/local/bin/yt-dlp

WORKDIR /app
COPY --from=build /app/publish .

# Writable runtime dirs for the non-root app user ($APP_UID = 1654) and the curl-free healthcheck probe.
COPY SoundChangerBlazorServer/docker/healthcheck.sh /usr/local/bin/healthcheck
RUN chmod 0755 /usr/local/bin/healthcheck \
    && mkdir -p /app/App_Data/Audio /app/DataProtectionKeys \
    && chown -R "$APP_UID:$APP_UID" /app/App_Data /app/DataProtectionKeys

ARG GIT_SHA=
LABEL org.opencontainers.image.source="https://github.com/YorickDano/SoundChangerBlazorServer" \
      org.opencontainers.image.revision="${GIT_SHA}"

# Keep user caches/home in /tmp so read_only rootfs + tmpfs /tmp works cleanly.
ENV HOME=/tmp \
    XDG_CACHE_HOME=/tmp/.cache

USER $APP_UID
EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD ["/usr/local/bin/healthcheck"]

ENTRYPOINT ["dotnet", "SoundChangerBlazorServer.dll"]
