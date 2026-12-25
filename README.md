# SoundChangerBlazorServer

A multi-user web audio processing application built with **.NET 11 Blazor Server**. Visitors can immediately upload audio, search YouTube, preview and apply tempo/pitch/volume/bass changes in real time, and cut tracks in an isolated workspace, or sign in with Google to connect YouTube Music.

## Multi-user architecture

- **Guest workspaces + optional Google Sign-In:** Visitors receive an isolated, server-signed HttpOnly cookie workspace (`sc_ws`) for Studio and Cutter with no sign-in required. Signing in with Google (`openid email profile`) moves completed tracks that fit into your account. An active operation in this tab can be cancelled by sign-in, so choose **Wait** to finish it first. Operations in other tabs can finish before transfer. Failed file moves are retried up to five times.
- **Tenant-isolated audio & media serving:** Audio files, version histories, and cuts live under per-workspace subdirectories (`App_Data/Audio/<workspaceKey>/`) and are served exclusively through `/media/{fileName}` with tenant verification, `Cache-Control: private, no-store`, and HTTP Range (`206`) support.
- **Ephemeral audio, persistent account state:** Audio is cleared on restart. Guest files expire after 2 h idle or 6 h total. Signed-in files expire after 12 h idle. Storage pressure can remove sessions without open tabs earlier, starting with guests. Guest tabs silent for 30 minutes can also be reclaimed under pressure. DataProtection-encrypted Google OAuth tokens, per-user YouTube Music liked-track caches, and server-side session revocation cutoffs persist in SQLite (`App_Data/youtube-cache.db`, schema v6). Signing out revokes the account’s sessions on all devices. Open tabs revalidate every two minutes. Once revocation is detected, the server blocks further actions even if the browser cannot reload.
- **Fair use of shared resources:** Per-workspace disk quotas (guest 500 MB / signed-in 2 GB), maximum track length (30 min) and rendered output length (60 min), a shared audio job queue (bounded concurrent effects/cuts/conversions and YouTube downloads, up to one download and one processing job per workspace, "server busy" when a lane queue is full), and per-caller rate limits for YouTube search, downloads, uploads, and processing (per account for signed-in users, per client IP for guests). Public YouTube search results are cached in a bounded memory cache to protect the Data API quota.
- **Hardened YouTube OAuth:** YouTube Music authorization uses PKCE (`S256`), a single-use cookie-bound state ticket tied to the signed-in user, per-user refresh locking, and one-click token revocation + local cache clearing (**Disconnect YouTube**).

## Features

### Audio processing
- Upload MP3/WAV files (other formats are converted to MP3 with FFmpeg; embedded JPEG, PNG, BMP, GIF and WebP covers appear in Studio and Cutter when readable; files with standard video or subtitle tracks are rejected)
- Real-time live preview for tempo, pitch, volume, and bass boost in the Studio player (Web Audio API + SoundTouch AudioWorklet)
- Independent tempo and pitch export with SoundTouch
- Volume, bass boost, quality (output sample rate), output format, and MP3 bitrate controls
- Trim or remove-and-stitch cuts with fade-in, fade-out, and crossfade in the built-in Cutter
- Download tracks as MP3. New MP3s embed the local JPEG thumbnail when available. Direct uploads keep the original and WAV exports omit images. Private thumbnails may remain cached in the browser for 24 hours.

### YouTube integration
- Search YouTube videos and playlists
- Download audio with `yt-dlp` into the caller's isolated workspace
- Browse public YouTube Music search and genres, or sign in and connect YouTube Music for per-user liked tracks and personalized recommendations

## Technology stack

- **Backend:** .NET 11, Blazor Server, ASP.NET Core (Cookie + Google Authentication)
- **Audio:** NAudio.Core, SoundTouch.Net, FFMpegCore
- **YouTube:** Google.Apis.YouTube.v3, `yt-dlp` (direct process runner)
- **Persistence:** SQLite via `Microsoft.Data.Sqlite` (WAL mode, schema v6)
- **UI:** Custom Sumi-e Ink Noir dark CSS design system (`main.css`), Web Audio real-time preview

## Prerequisites

- .NET 11 SDK
- FFmpeg (`ffmpeg` + `ffprobe`) and `yt-dlp` on `PATH` (install via your system package manager, or configure `ExternalTools:BinaryFolder` in `appsettings.json`)
- A YouTube Data API key for search/download metadata
- Google OAuth 2.0 Web Client credentials (optional — required for Google Sign-In and YouTube Music likes)

## Configuration

**Upgrade note** — Outside Development, guests sending `X-Forwarded-For` now receive HTTP 403 unless the proxy is configured. Enable `ReverseProxy:Enabled` and trust only your proxy via `KnownProxies` or `KnownNetworks`. Explicit `RejectUnconfiguredForwardedHeaders=false` keeps warning-only behavior. Without trusted forwarding, clients behind a proxy share one address and its limits.

For a private instance set `Access:AllowedEmails`. With Google configured, leaving it empty lets any verified Google account sign in and use the per-account quota. The server logs a warning outside Development.

Configuration lives in `SoundChangerBlazorServer/appsettings.json` (committed with safe defaults and empty secrets):

- `AllowedHosts` – defaults to `localhost;127.0.0.1;[::1]` (set to your domain(s) in production)
- `Access:RequireSignIn` – require Google Sign-In before accessing the app (default `false`)
- `Access:AllowedEmails` – optional email allowlist (empty = any Google account; non-empty = invite-only). Changing `Access:AllowedEmails` or `Access:RequireSignIn` requires a server restart, which closes all active circuits.
- `Access:AllowedNetworks` – optional CIDR allowlist (e.g. `127.0.0.0/8`, `192.168.1.0/24`). Loopback requests to `/health` are always allowed so Docker `HEALTHCHECK` remains healthy.
- `Workspace` – idle timeouts and session lifetimes (`GuestIdleTimeoutMinutes`, `UserIdleTimeoutMinutes`, `CookieLifetimeDays`, `MaxSessionLifetimeDays` — default `30`, requiring re-authentication after 30 days regardless of activity)
- `AudioLimits` – resource limits: `GuestQuotaMegabytes` (500), `UserQuotaMegabytes` (2048), `MaxUploadMegabytes` (256), `MaxTrackDurationMinutes` (30), `MaxOutputDurationMinutes` (60), `MaxConcurrentProcessingJobs` (0 = half the CPU cores), `MaxConcurrentDownloads` (3), `MaxQueuedJobs` (50 per lane), `MaxConcurrentPeakJobs` (0 = quarter of cores, minimum 1), `MaxQueuedPeakJobs` (16), `MaxPlaylistItems` (200), `MaxGlobalStorageMegabytes` (10240), `MaxGuestStoragePercent` (50), `MaxLiveGuestWorkspaces` (200), `MaxUserStoragePercent` (80), `MaxGuestWorkspacesPerIp` (10), `MaxGuestWorkspacesPerNetwork` (20 per IPv6 /48), `MaxGuestCircuitsPerIp` (15), `MaxCircuitsPerWorkspace` (8), `MaxLaneJobsPerGuestIp` (3 queued or running per lane), `GuestTabIdleMinutes` (30), `GuestMaxLifetimeMinutes` (360)
- `RateLimits` – per-caller token-bucket limits (`Enabled`, and `PermitLimit`/`WindowSeconds` for `Search`, `GuestSearch`, `Download`, `Upload`, `Process`, plus process-wide `Global*` caps). The guest pool uses `GuestGlobalSharePercent` (50%) of each global budget, rounded up to a whole permit with a minimum of one. Guests are keyed by client IP (IPv6 by /56), so behind a reverse proxy enable `ReverseProxy` to get real client addresses.
- `ReverseProxy` – opt-in forwarded headers (`Enabled`, `RejectUnconfiguredForwardedHeaders`, `ForwardLimit`, `KnownProxies`, `KnownNetworks`). When `Enabled` is `true`, at least one proxy IP or CIDR must be configured; `X-Forwarded-Host` is only accepted against explicit `AllowedHosts`.
- `YoutubeApiSettings:ApiKey` – YouTube Data API key; `DailySearchQuotaUnits` – instance-wide daily `search.list` unit budget (default `8000`, resets midnight Pacific)
- `Google` – OAuth `ClientId` and `ClientSecret` (plus optional test-only endpoint overrides `AuthUrl`, `TokenUrl`, `UserInfoUrl`, `RevokeUrl`). Add **both** `https://<host>/signin-google` and `https://<host>/oauthcallback` to Authorized Redirect URIs in Google Cloud Console. OAuth redirect URIs are derived from `Request.Scheme`/`Host`, so always set `AllowedHosts` explicitly (never `*` or empty) in production.
- `Storage:DatabasePath` – SQLite database path (default `App_Data/youtube-cache.db`)
- `Storage:AudioPath` – ephemeral audio workspace root (default `App_Data/Audio`). **Single instance only:** run at most one SoundChanger instance per `Storage:AudioPath` (horizontal scaling and blue/green deployments sharing the same volume are not supported; startup acquires `.instance.lock` and fails fast if another instance holds it). Startup also fails if an old workspace cannot be deleted. Check file locks and write permissions before restarting.
- `ExternalTools` – optional overrides (`BinaryFolder`, `YtDlpPath`, `FFmpegPath`). Leave empty to resolve `ffmpeg`, `ffprobe`, and `yt-dlp` from `PATH`.
- `DataProtection:KeysPath` – key directory (default `DataProtectionKeys`). See [Data Protection and upgrades](#data-protection-and-upgrades) for the certificate requirement and the one-time key reset.
- `HttpsRedirection:Enabled` – set to `false` when TLS is terminated upstream or serving plain HTTP locally (default `true`)

For local development, store secrets outside `appsettings.json` using user secrets (or gitignored `appsettings.Development.json`):

```bash
dotnet user-secrets set "YoutubeApiSettings:ApiKey" "..." --project SoundChangerBlazorServer
dotnet user-secrets set "Google:ClientId" "..." --project SoundChangerBlazorServer
dotnet user-secrets set "Google:ClientSecret" "..." --project SoundChangerBlazorServer
```

## Data Protection and upgrades

**Breaking change for Google sign-in (DEV-61).** Outside Development, setting both `Google:ClientId` and `Google:ClientSecret` now requires a PKCS#12 certificate with its private key. Configure it **before upgrading** or startup fails. Development and guest-only deployments can still start without a certificate. Outside Development, `DataProtection:RequireCertificate=true` also requires one for guest-only deployments. Explicit `false` allows startup without one and leaves new keys unencrypted on disk.

### Configure the certificate

The certificate protects the Data Protection key files for cookies and OAuth. Keep the certificate and password separate from backups of the key ring and database. Restore the matching certificate, password and key ring together. A self-signed RSA certificate is sufficient. For a new installation on Linux, run these commands once in the Compose directory. Use a fresh filename if the destination already exists.

```bash
umask 077
mkdir -p secrets
openssl req -x509 -newkey rsa:3072 -days 3650 -subj "/CN=SoundChanger-DataProtection" \
  -keyout secrets/dp.key -out secrets/dp.crt
openssl pkcs12 -export -out secrets/dp-cert.pfx -inkey secrets/dp.key -in secrets/dp.crt
sudo chown 1654:1654 secrets/dp-cert.pfx
sudo chmod 0400 secrets/dp-cert.pfx
```

OpenSSL prompts for a private key passphrase and a PFX export password. Move the encrypted source key and certificate to secure offline storage. For Docker Compose, uncomment the read-only mount `./secrets/dp-cert.pfx:/run/secrets/dp-cert.pfx:ro` in `docker-compose.yml`. Set `DataProtection__CertificatePath=/run/secrets/dp-cert.pfx` and `DataProtection__CertificatePassword` (the export password) in the private `.env` file. Restrict its permissions to the operator. For a native host use the path readable by the service account. Keep both secrets out of source control.

### One-time key reset for existing plaintext keys

A certificate encrypts newly generated keys. The application warns if any existing `key-*.xml` files remain unencrypted. **A reset signs everyone out and requires reconnecting YouTube Music.** Schedule downtime and let users download temporary audio before the restart.

1. Stop all instances. With Compose use `docker compose stop`. Back up the database and key directory securely, including any SQLite WAL files.
2. If the key ring contains plaintext keys, move the entire set of `key-*.xml` files from the configured key directory (Compose volume `dataprotection-keys` mounted at `/app/DataProtectionKeys`) to protected offline storage. Keep the directory writable by UID 1654 and preserve the application data volume. Skip this reset for an already encrypted ring with its matching certificate.
3. Configure the certificate and start the application. Check the startup logs and verify that each newly generated key contains `<encryptedSecret`. In Compose the following check prints only filenames of unencrypted keys.

```bash
docker compose exec soundchangerblazorserver sh -c 'grep -L "<encryptedSecret" /app/DataProtectionKeys/key-*.xml'
```

Startup migrates readable legacy OAuth tokens to per-user protection before serving requests. A key reset makes old tokens unreadable. The server logs the affected count and keeps those rows for recovery. Users can reconnect to replace them. If the loss was unexpected, check the key ring and certificate before reconnecting. A daily cleanup removes token rows last updated more than 180 days ago. Disconnect clears local tokens and liked tracks before requesting revocation from Google.

The certificate protects stored keys if a volume backup leaks. FFmpeg and ffprobe still run as the application user and share its access to secrets.

## Run locally

```bash
dotnet restore SoundChangerBlazorServer/SoundChangerBlazorServer.csproj
dotnet run --project SoundChangerBlazorServer
```

Open `https://localhost:7242`.

## Run with Docker

`docker-compose.yml` is the single production Compose definition. It runs in `Production` mode, binds strictly to loopback (`127.0.0.1:8080`) for local use or behind a TLS-terminating reverse proxy (Caddy, Nginx, Traefik, Cloudflare Tunnel), enables `restart: unless-stopped` and JSON log rotation, disables in-app HTTPS redirection, and optionally loads secrets from an untracked `.env` file:

```bash
cp -n .env.example .env
# For Google sign-in, configure the certificate and mount before starting.
# Edit .env and uncomment/fill only the keys you need (never leave keys with empty values)
docker compose up -d --build
```

For local container development with `ASPNETCORE_ENVIRONMENT=Development` and detailed errors:

```bash
docker compose -f docker-compose.yml -f docker-compose.dev.yml up --build
```

When hosting behind a reverse proxy, uncomment and configure variables in `.env` such as:

- `AllowedHosts=audio.example.com`
  The Docker healthcheck probes `/health` over loopback with an empty `Host` header, so it works with any `AllowedHosts`. Never set `AllowedHosts` to `*` or leave it empty.
- `ReverseProxy__Enabled=true`
- `ReverseProxy__KnownProxies__0=172.18.0.2` (or `ReverseProxy__KnownNetworks__0=172.16.0.0/12`)
- `Google__ClientId`, `Google__ClientSecret` (OAuth redirect URIs are derived automatically from the forwarded host/scheme, so always configure `AllowedHosts` explicitly)
- `YoutubeApiSettings__ApiKey`
- `DataProtection__CertificatePath` and `DataProtection__CertificatePassword` for the [read-only PFX mount](#configure-the-certificate). `DataProtection__RequireCertificate=false` explicitly disables the startup requirement.

Named Docker volumes persist `/app/DataProtectionKeys` and `/app/App_Data` across container restarts.

### Container hardening & upgrading existing volumes

The container runs as the built-in non-root .NET app user (`$APP_UID`, UID/GID `1654`) under `/usr/bin/tini` (PID 1 zombie reaper), with onedir `yt-dlp`, a digest-pinned `deno` JS runtime (`denoland/deno:bin-*`) for YouTube extraction, and without `curl` or `python3`. `docker-compose.yml` enables `read_only: true`, `no-new-privileges:true`, `cap_drop: ["ALL"]`, `restart: unless-stopped`, JSON log rotation (`10m` x `3`), and a non-executable `/tmp` `tmpfs` (`size=64m,noexec,nosuid,nodev` — onedir `yt-dlp` runs from `/opt/yt-dlp` without extracting to `/tmp`, and uploads stream directly to the workspace).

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

`SoundChangerBlazorServer/Dockerfile` pins `YTDLP_VERSION` along with the exact SHA-256 digests for the onedir archives `yt-dlp_linux.zip` (`amd64`) and `yt-dlp_linux_aarch64.zip` (`arm64`) in a throwaway build stage. The build verifies the downloaded archive directly against its pinned `ARG` digest (`SHA2-256SUMS` is used only by humans when updating the pinned hashes):

1. Check the latest `yt-dlp` release tag on <https://github.com/yt-dlp/yt-dlp/releases> and fetch its `SHA2-256SUMS`:
   ```bash
   curl -fsSL "https://github.com/yt-dlp/yt-dlp/releases/download/<VERSION>/SHA2-256SUMS" \
     | grep -E '  yt-dlp_linux(_aarch64)?\.zip$'
   ```
2. Update `ARG YTDLP_VERSION`, `ARG YTDLP_ZIP_SHA256_AMD64`, and `ARG YTDLP_ZIP_SHA256_ARM64` in `SoundChangerBlazorServer/Dockerfile`.
3. Rebuild and verify: `docker compose up --build` (or `docker buildx build --platform linux/amd64,linux/arm64 -f SoundChangerBlazorServer/Dockerfile .`).

## Project structure

- `SoundChanger.Core` – framework-free audio domain models, audio DSP, tenancy/workspace isolation (`WorkspaceKey`, `UserWorkspaceManager`), job scheduler, and per-workspace `AudioService`.
- `SoundChanger.Infrastructure` – YouTube Data API / `yt-dlp` integration, Google OAuth token refresh/revoke (`GoogleAuthorizationCodeFlow`, `GoogleAccessTokenProvider`), and SQLite v6 persistence (`SqliteDatabase`, `SqliteOAuthTokenStore`, `SqliteYoutubeTracksStore`, `SqliteSessionCutoffStore`).
- `SoundChangerBlazorServer` – ASP.NET Core host, security middleware (`ClientNetworkFilterMiddleware`, `WorkspaceIdentityMiddleware`), Google OAuth middleware (`/signin-google`, `/oauthcallback`), Minimal API endpoints (`/media`, `/auth/*`), scoped `CircuitUserContext`/`WorkspaceTabTracker`, thin Razor pages, ViewModels, and browser JS interop.
- `SoundChanger.Tests` – xUnit v3 unit and `WebApplicationFactory` HTTP integration tests.

## Tests

```bash
dotnet build SoundChangerBlazorServer.sln -c Release
dotnet test --project SoundChanger.Tests/SoundChanger.Tests.csproj
```
