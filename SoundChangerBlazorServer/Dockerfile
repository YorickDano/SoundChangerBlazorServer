# Stage 1: Build & publish
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["SoundChangerBlazorServer/SoundChangerBlazorServer.csproj", "SoundChangerBlazorServer/"]
COPY ["SoundChanger.Core/SoundChanger.Core.csproj", "SoundChanger.Core/"]
COPY ["SoundChanger.Infrastructure/SoundChanger.Infrastructure.csproj", "SoundChanger.Infrastructure/"]
RUN dotnet restore "SoundChangerBlazorServer/SoundChangerBlazorServer.csproj"

COPY . .
WORKDIR "/src/SoundChangerBlazorServer"
RUN dotnet publish "SoundChangerBlazorServer.csproj" -c Release -o /app/publish /p:UseAppHost=false

# Stage 2: Run
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final

# The Windows binaries bundled in wwwroot do not run on Linux, so ffmpeg and
# a current yt-dlp release are installed globally instead.
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg python3 curl ca-certificates \
    && curl -fsSL https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp \
       -o /usr/local/bin/yt-dlp \
    && chmod a+rx /usr/local/bin/yt-dlp \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD curl -fsS http://localhost:8080/health || exit 1
ENTRYPOINT ["dotnet", "SoundChangerBlazorServer.dll"]
