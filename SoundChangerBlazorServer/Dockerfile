# Stage 1: Build & publish (runs natively on BUILDPLATFORM for fast multi-arch builds)
FROM --platform=${BUILDPLATFORM:-linux/amd64} mcr.microsoft.com/dotnet/sdk:11.0@sha256:2a660309f71c98a08ed4f643fa97af262918c1ceb692121c05b08ad9b5e36e01 AS build
ARG TARGETARCH
WORKDIR /src

COPY ["global.json", "Directory.Build.props", "Directory.Packages.props", "nuget.config", "./"]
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

# Stage 2: Download & verify pinned onedir yt-dlp bundle for target architecture
FROM --platform=${BUILDPLATFORM:-linux/amd64} mcr.microsoft.com/dotnet/sdk:11.0@sha256:2a660309f71c98a08ed4f643fa97af262918c1ceb692121c05b08ad9b5e36e01 AS ytdlp
ARG TARGETARCH
ARG YTDLP_VERSION=2026.12.12
ARG YTDLP_ZIP_SHA256_AMD64=37490532c844b62736f0625b355ef7af7f9006ffc7a7fcb51a4a0edd07294367
ARG YTDLP_ZIP_SHA256_ARM64=e8d0d7891d24b558aa8d99bcd159b0bc9673c07c85c3fb3ba492df8ebae08d16

RUN set -eux; \
    apt-get update && apt-get install -y --no-install-recommends unzip && rm -rf /var/lib/apt/lists/*; \
    arch="${TARGETARCH:-$(dpkg --print-architecture)}"; \
    case "${arch}" in \
        amd64) asset="yt-dlp_linux.zip"; exe="yt-dlp_linux"; expected_sha="${YTDLP_ZIP_SHA256_AMD64}" ;; \
        arm64) asset="yt-dlp_linux_aarch64.zip"; exe="yt-dlp_linux_aarch64"; expected_sha="${YTDLP_ZIP_SHA256_ARM64}" ;; \
        *) echo "Unsupported TARGETARCH: ${arch}" >&2; exit 1 ;; \
    esac; \
    curl -fsSL "https://github.com/yt-dlp/yt-dlp/releases/download/${YTDLP_VERSION}/${asset}" -o "/tmp/${asset}"; \
    echo "${expected_sha}  /tmp/${asset}" | sha256sum -c -; \
    mkdir -p /opt/yt-dlp; \
    unzip -q "/tmp/${asset}" -d /opt/yt-dlp; \
    chmod 0755 "/opt/yt-dlp/${exe}"; \
    ln -s "${exe}" /opt/yt-dlp/yt-dlp

# Stage 3: Pinned multi-arch Deno JS runtime (required by yt-dlp for YouTube JS challenges)
FROM denoland/deno:bin-2.9.10@sha256:dcadea25f8b10026c9242f00d966e51563ef3adaee5d25cc9d2ae416835980c6 AS deno

# Stage 4: Minimal non-root runtime
FROM mcr.microsoft.com/dotnet/aspnet:11.0@sha256:5cc5fe85eb117efd296c76547c44d24ff2aea1e90000a881f0a1c15748efda60 AS final

# ffmpeg/ffprobe for audio, tini as PID 1 zombie reaper; deno is copied from the pinned official bin image.
# python3 and curl are intentionally omitted.
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg tini \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=ytdlp /opt/yt-dlp /opt/yt-dlp
COPY --from=deno /deno /usr/local/bin/deno
COPY --from=build /app/publish .
COPY SoundChangerBlazorServer/docker/healthcheck.sh /usr/local/bin/healthcheck

RUN chmod 0755 /usr/local/bin/healthcheck \
    && ln -s /opt/yt-dlp/yt-dlp /usr/local/bin/yt-dlp \
    && mkdir -p /app/App_Data/Audio /app/DataProtectionKeys \
    && chown -R "$APP_UID:$APP_UID" /app/App_Data /app/DataProtectionKeys

ARG GIT_SHA=
LABEL org.opencontainers.image.source="https://github.com/YorickDano/SoundChangerBlazorServer" \
      org.opencontainers.image.revision="${GIT_SHA}"

ENV HOME=/tmp \
    XDG_CACHE_HOME=/tmp/.cache

USER $APP_UID
EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD ["/usr/local/bin/healthcheck"]

ENTRYPOINT ["/usr/bin/tini", "--", "dotnet", "SoundChangerBlazorServer.dll"]
