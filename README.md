# SoundChangerBlazorServer

A multi-user web audio processing application built with **.NET 11 Blazor Server**. Visitors can immediately upload audio, search YouTube, preview and apply tempo/pitch/volume/bass changes in real time, and cut tracks in an isolated workspace, or sign in with Google to connect YouTube Music.

## Multi-user architecture

- **Guest workspaces + optional Google Sign-In:** Visitors receive an isolated, server-signed HttpOnly cookie workspace (`sc_ws`) for Studio and Cutter with no sign-in required. Signing in with Google (`openid email profile`) seamlessly adopts any existing guest tracks into the user's account workspace.
- **Tenant-isolated audio & media serving:** Audio files, version histories, and cuts live under per-workspace subdirectories (`App_Data/Audio/<workspaceKey>/`) and are served exclusively through `/media/{fileName}` with tenant verification, `Cache-Control: private, no-store`, and HTTP Range (`206`) support.
- **Ephemeral audio, persistent account state:** Audio workspaces are cleared on server startup and evicted automatically when idle (without touching active tabs). User profiles, DataProtection-encrypted Google OAuth tokens, and per-user YouTube Music liked-track caches persist in SQLite (`App_Data/youtube-cache.db`, schema v4).
- **Fair use of shared resources:** Per-workspace disk quotas (guest 500 MB / signed-in 2 GB), maximum track length (30 min) and rendered output length (60 min), a shared audio job queue (bounded concurrent effects/cuts/conversions and YouTube downloads, up to one download and one processing job per workspace, "server busy" when a lane queue is full), and per-caller rate limits for YouTube search, downloads, uploads, and processing (per account for signed-in users, per client IP for guests). Public YouTube search results are cached in a bounded memory cache to protect the Data API quota.
- **Hardened YouTube OAuth:** YouTube Music authorization uses PKCE (`S256`), a single-use cookie-bound state ticket tied to the signed-in user, per-user refresh locking, and one-click token revocation + local cache clearing (**Disconnect YouTube**).

## Features

### Audio processing
- Upload MP3/WAV files (other formats are converted to MP3 with FFmpeg)
- Real-time live preview for tempo, pitch, volume, and bass boost in the Studio player (Web Audio API + SoundTouch AudioWorklet)
- Independent tempo and pitch export with SoundTouch
- Volume, bass boost, quality (output sample rate), output format, and MP3 bitrate controls
- Trim or remove-and-stitch cuts with fade-in, fade-out, and crossfade in the built-in Cutter
- Download tracks as MP3

### YouTube integration
- Search YouTube videos and playlists
- Download audio with `yt-dlp` into the caller's isolated workspace
- Browse public YouTube Music search and genres, or sign in and connect YouTube Music for per-user liked tracks and personalized recommendations

## Technology stack

- **Backend:** .NET 11, Blazor Server, ASP.NET Core (Cookie + Google Authentication)
- **Audio:** NAudio.Core, SoundTouch.Net, FFMpegCore
- **YouTube:** Google.Apis.YouTube.v3, YoutubeDLSharp (`yt-dlp`)
- **Persistence:** SQLite via `Microsoft.Data.Sqlite` (WAL mode, schema v4)
- **UI:** Custom Sumi-e Ink Noir dark CSS design system (`main.css`), Web Audio real-time preview

## Prerequisites

- .NET 11 SDK
- FFmpeg (`ffmpeg` + `ffprobe`) and `yt-dlp` on `PATH` (identical on Windows and Linux):
  - Windows: `winget install Gyan.FFmpeg yt-dlp.yt-dlp` (or configure `ExternalTools:BinaryFolder` in `appsettings.json` to point at an existing folder)
  - Linux/macOS: install via your package manager (`apt`/`brew`) and ensure they are on `PATH`
- A YouTube Data API key for search/download metadata
- Google OAuth 2.0 Web Client credentials (optional — required for Google Sign-In and YouTube Music likes)

## Configuration

Configuration lives in `SoundChangerBlazorServer/appsettings.json` (committed with safe defaults and empty secrets):

- `AllowedHosts` – defaults to `localhost;127.0.0.1;[::1]` (set to your domain(s) in production)
- `Access:RequireSignIn` – require Google Sign-In before accessing the app (default `false`)
- `Access:AllowedEmails` – optional email allowlist (empty = any Google account; non-empty = invite-only)
- `Access:AllowedNetworks` – optional CIDR allowlist (e.g. `127.0.0.0/8`, `192.168.1.0/24`)
- `Workspace` – idle timeouts (`GuestIdleTimeoutMinutes`, `UserIdleTimeoutMinutes`, `CleanupIntervalMinutes`, `CookieLifetimeDays`)
- `AudioLimits` – resource limits: `GuestQuotaMegabytes` (500), `UserQuotaMegabytes` (2048), `MaxUploadMegabytes` (256), `MaxTrackDurationMinutes` (30), `MaxOutputDurationMinutes` (60), `MaxConcurrentProcessingJobs` (0 = half the CPU cores), `MaxConcurrentDownloads` (3), `MaxQueuedJobs` (50 per lane), `MaxPlaylistItems` (200)
- `RateLimits` – per-caller token-bucket limits (`Enabled`, and `PermitLimit`/`WindowSeconds` for `Search`, `Download`, `Upload`, `Process`). Guests are keyed by client IP (IPv6 by /64), so behind a reverse proxy enable `ReverseProxy` to get real client addresses.
- `ReverseProxy` – opt-in forwarded headers (`Enabled`, `ForwardLimit`, `KnownProxies`, `KnownNetworks`). When `Enabled` is `true`, at least one proxy IP or CIDR must be configured.
- `YoutubeApiSettings:ApiKey` – YouTube Data API key
- `YoutubeDownloaderSettings` – YouTube video/playlist base URLs
- `Google` – OAuth `ClientId`, `ClientSecret`, `Scope`, `RedirectUri`, `AuthUrl`, `TokenUrl`. Add **both** `https://<host>/signin-google` and `https://<host>/oauthcallback` to Authorized Redirect URIs in Google Cloud Console.
- `YoutubeCache:DatabasePath` (or `Storage:DatabasePath`) – SQLite database path (default `App_Data/youtube-cache.db`)
- `ExternalTools` – optional overrides (`BinaryFolder`, `YtDlpPath`, `FFmpegPath`). Leave empty to resolve `ffmpeg`, `ffprobe`, and `yt-dlp` from `PATH` identically on Windows and Linux.
- `DataProtection:KeysPath` – key directory (default `DataProtectionKeys`), plus optional `CertificatePath` / `CertificatePassword` (PKCS#12 `.pfx`) for encrypting keys at rest identically on Windows and Linux. To generate a self-signed `.pfx` for production:
  - Linux / macOS / Git Bash:
    ```bash
    MSYS_NO_PATHCONV=1 openssl req -x509 -newkey rsa:2048 -keyout dp.key -out dp.crt -days 3650 -nodes -subj "/CN=SoundChanger-DataProtection"
    openssl pkcs12 -export -out dp-cert.pfx -inkey dp.key -in dp.crt -passout pass:YOUR_STRONG_PASSWORD
    ```
  - Windows PowerShell (with OpenSSL installed):
    ```powershell
    openssl req -x509 -newkey rsa:2048 -keyout dp.key -out dp.crt -days 3650 -nodes -subj "/CN=SoundChanger-DataProtection"
    openssl pkcs12 -export -out dp-cert.pfx -inkey dp.key -in dp.crt -passout pass:YOUR_STRONG_PASSWORD
    ```
  Then store `dp-cert.pfx` outside the repository (e.g. mounted volume or local folder) and set `DataProtection:CertificatePath` and `DataProtection:CertificatePassword` via environment variables or `dotnet user-secrets`.
  *(Upgrading an older Windows install that previously encrypted keys with DPAPI: delete `SoundChangerBlazorServer/DataProtectionKeys/` once before restarting so new keys are generated; signed-in users will simply sign in once more.)*
- `HttpsRedirection:Enabled` – set to `false` when TLS is terminated upstream or serving plain HTTP locally (default `true`)

For local development, store secrets outside `appsettings.json` using user secrets (or gitignored `appsettings.Development.json`):

```bash
dotnet user-secrets set "YoutubeApiSettings:ApiKey" "..." --project SoundChangerBlazorServer
dotnet user-secrets set "Google:ClientId" "..." --project SoundChangerBlazorServer
dotnet user-secrets set "Google:ClientSecret" "..." --project SoundChangerBlazorServer
```

## Run locally

```bash
dotnet restore SoundChangerBlazorServer/SoundChangerBlazorServer.csproj
dotnet run --project SoundChangerBlazorServer
```

Open `https://localhost:7242`.

## Run with Docker

Default `docker compose` runs in `Production` mode and binds strictly to loopback (`127.0.0.1:8080`) for local use or behind a TLS-terminating reverse proxy (Caddy, Nginx, Traefik, Cloudflare Tunnel):

```bash
docker compose up --build
```

For local container development with `ASPNETCORE_ENVIRONMENT=Development` and detailed errors:

```bash
docker compose -f docker-compose.yml -f docker-compose.dev.yml up --build
```

When hosting behind a reverse proxy, pass environment variables such as:

- `AllowedHosts=audio.example.com`
- `ReverseProxy__Enabled=true`
- `ReverseProxy__KnownProxies__0=172.18.0.2` (or `ReverseProxy__KnownNetworks__0=172.16.0.0/12`)
- `Google__ClientId`, `Google__ClientSecret`, `Google__RedirectUri=https://audio.example.com/oauthcallback`
- `YoutubeApiSettings__ApiKey`
- `DataProtection__CertificatePath` and `DataProtection__CertificatePassword`

Named Docker volumes persist `/app/DataProtectionKeys` and `/app/App_Data` across container restarts.

### Container hardening & upgrading existing volumes

The container runs as the built-in non-root .NET app user (`$APP_UID`, UID/GID `1654`) without `curl` or `python3`. `docker-compose.yml` enables `read_only: true`, `no-new-privileges:true`, `cap_drop: ["ALL"]`, and an executable `/tmp` `tmpfs` (`size=1g,exec,nosuid,nodev` — required because standalone `yt-dlp` extracts itself to `/tmp` at runtime).

If you are upgrading from an older root-owned deployment with existing Docker volumes, fix ownership once before starting the new image:

```bash
docker compose down
docker run --rm --user 0 \
  -v soundchangerblazorserver_dataprotection-keys:/dp \
  -v soundchangerblazorserver_app-data:/data \
  alpine chown -R 1654:1654 /dp /data
docker compose up -d --build
```

*(Replace the volume names above with your actual `docker volume ls` names if your Compose project name differs.)*

### Bumping the pinned `yt-dlp` version

`SoundChangerBlazorServer/Dockerfile` pins `YTDLP_VERSION` along with the exact `SHA2-256SUMS` digests for both `yt-dlp_linux` (`amd64`) and `yt-dlp_linux_aarch64` (`arm64`) in a throwaway build stage:

1. Check the latest release tag on <https://github.com/yt-dlp/yt-dlp/releases> and fetch its `SHA2-256SUMS`:
   ```bash
   curl -fsSL "https://github.com/yt-dlp/yt-dlp/releases/download/<VERSION>/SHA2-256SUMS" \
     | grep -E '  yt-dlp_linux(_aarch64)?$'
   ```
2. Update `ARG YTDLP_VERSION`, `ARG YTDLP_SHA256_AMD64`, and `ARG YTDLP_SHA256_ARM64` in `SoundChangerBlazorServer/Dockerfile`.
3. Rebuild and verify: `docker compose up --build` (or `docker buildx build --platform linux/amd64,linux/arm64 -f SoundChangerBlazorServer/Dockerfile .`).

## Project structure

- `SoundChanger.Core` – framework-free domain models, audio DSP, tenancy/workspace isolation (`WorkspaceKey`, `UserWorkspaceManager`), OAuth URL/PKCE builder, and per-workspace `AudioService`.
- `SoundChanger.Infrastructure` – YouTube Data API / `yt-dlp` integration, Google OAuth token exchange/refresh/revoke, `OAuthFlowProtector`, and SQLite v4 persistence (`SqliteDatabase`, `SqliteUserStore`, `SqliteOAuthTokenStore`, `SqliteYoutubeTracksStore`).
- `SoundChangerBlazorServer` – ASP.NET Core host, security middleware (`ClientNetworkFilterMiddleware`, `WorkspaceIdentityMiddleware`), Minimal API endpoints (`/media`, `/auth/*`, `/oauthcallback`), scoped `CircuitUserContext`/`WorkspaceTabTracker`, thin Razor pages, ViewModels, and browser JS interop.
- `SoundChanger.Tests` – xUnit v3 unit and `WebApplicationFactory` HTTP integration tests.

## Tests

```bash
dotnet build SoundChangerBlazorServer.sln -c Release
dotnet test --project SoundChanger.Tests/SoundChanger.Tests.csproj
```
