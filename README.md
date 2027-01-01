# SoundChangerBlazorServer

A multi-user web audio processing application built with **.NET 11 Blazor Web App (Interactive Server)**. Visitors can immediately upload audio, search YouTube, preview and apply tempo/pitch/volume/bass changes in real time, and cut tracks in an isolated workspace, or sign in with Google to connect YouTube Music.

## Multi-user architecture

- **Guest workspaces + optional Google Sign-In:** Visitors receive an isolated, server-signed HttpOnly cookie workspace (`sc_ws`) for Studio and Cutter with no sign-in required. Signing in with Google (`openid email profile`) moves completed tracks that fit into your account. An active operation in this tab can be cancelled by sign-in, so choose **Wait** to finish it first. Operations in other tabs can finish before transfer. Failed file moves are retried up to five times.
- **Tenant-isolated audio & media serving:** Audio files, version histories, and cuts live under per-workspace subdirectories (`App_Data/Audio/<workspaceKey>/`) and are served exclusively through `/media/{fileName}` with tenant verification and HTTP Range (`206`) support. Successful audio and peaks responses use `Cache-Control: private, no-cache` with ETags for revalidation (`304`). Errors use `private, no-store`. Logout sends `Clear-Site-Data: "cache"`.
- **Ephemeral audio, persistent account state:** Audio is cleared on restart. Guest files expire after 2 h idle or 6 h total. Signed-in files expire after 12 h idle. Storage pressure can remove sessions without open tabs earlier, starting with guests. Guest tabs silent for 30 minutes can also be reclaimed under pressure. DataProtection-encrypted Google OAuth tokens, server-side session revocation cutoffs, and signed-in custom Studio audio presets persist in SQLite (`App_Data/youtube-cache.db`, schema v8); guest presets stay in browser `localStorage`, and YouTube Music liked tracks live in ViewModel memory only. Signing out revokes the account’s sessions on all devices. If the server cannot save the revocation, it clears the local cookies and warns that other sessions may still be active. Open tabs revalidate every two minutes. Once revocation is detected, the server blocks further actions even if the browser cannot reload.
- **Fair use of shared resources:** Per-workspace disk quotas (guest 500 MB / signed-in 2 GB), maximum track length (30 min) and rendered output length (60 min), a shared audio job queue (bounded concurrent effects/cuts/conversions and YouTube downloads, up to one download and one processing job per workspace, automatic retries for queued jobs when the scheduler is full), and per-caller rate limits for YouTube search, downloads, uploads, and processing (per account for signed-in users, per client IP for guests). Public YouTube search results are cached in a bounded memory cache to protect the Data API quota.
- **Hardened YouTube OAuth:** YouTube Music authorization uses ASP.NET Core Google OAuth (`YoutubeConsent`) with PKCE (`S256`), a cookie-bound correlation/state ticket tied to the signed-in user (cookie deleted on callback; authorization code is single-use at Google), per-user single-flight refresh, and one-click token revocation (**Disconnect YouTube**).

## Features

### Audio processing
- Upload MP3, standard WAV, FLAC, M4A/AAC, Ogg or WebM audio. Supported files keep their original bytes. For other accepted formats, a private source file and an MP3 playback copy both count toward storage. Studio and Cutter display readable embedded covers. Video and subtitle tracks are rejected.
- **Apply Effects** and **Cut** start background jobs immediately. Each job reads the original, replays the saved edits in order, and writes the selected MP3, WAV, FLAC, Opus, or M4A once. Cuts use the timeline at that point in the edit sequence. Jobs blocked by server or network capacity retry after 2 seconds, then 5 seconds, then every 10 seconds until cancelled or admitted. When sign-in forces a guest transfer after the wait limit (20 minutes by default), the app cancels unfinished guest jobs and shows the count. Play and download are available as soon as the job finishes.
- **Show versions** lets you open an earlier file and branch from it. Deleting intermediate versions keeps later edits intact. Delete all edited versions before deleting their original. Each branch supports up to 64 edits to bound the depth of the audio processing pipeline.
- Real-time live preview in the Studio player (tempo via `playbackRate`, pitch via SoundTouch AudioWorklet, bass/volume via Web Audio API; approximates export DSP)
- Independent tempo and pitch export with SoundTouch, musical semitone pitch mode (`±12 st`), and one-click built-in / custom presets
- Volume, bass boost, quality (output sample rate), output format (MP3, WAV, FLAC, Opus, M4A), and lossy bitrate controls. M4A targets up to 256 kbps. Its filename and completed job show the average file bitrate, including tags and cover art. Before M4A encoding, the workspace reserves room for maximum-size AAC frames and metadata. After encoding, only actual file bytes count.
- Trim or remove-and-stitch cuts with fade-in, fade-out, and export splice crossfade in the built-in Cutter
- Download finished edits in their exported format. The player offers MP3 downloads for original tracks. New MP3, M4A, FLAC, and Opus exports write `title`/`artist` tags and embed cover art (from uploaded files or safely fetched YouTube thumbnails) when available. Direct uploads keep the original and WAV exports omit tags and images. Private thumbnails may remain cached in the browser for 24 hours.

### YouTube integration
- Search YouTube videos and playlists
- Keep native WebM or M4A audio from `yt-dlp` in the caller's isolated workspace
- Browse public YouTube Music search and genres, or sign in and connect YouTube Music for per-user liked tracks and personalized recommendations

## Technology stack

- **Backend:** .NET 11, Blazor Web App (Interactive Server), ASP.NET Core (Cookie + Google Authentication)
- **Audio:** NAudio.Core, SoundTouch.Net, FFMpegCore
- **YouTube:** Google.Apis.YouTube.v3, `yt-dlp` (direct process runner)
- **Persistence:** SQLite via `Microsoft.Data.Sqlite` (WAL mode, schema v8)
- **UI:** Custom Sumi-e Ink Noir dark CSS design system (`main.css`), Web Audio real-time preview

## Prerequisites

- .NET 11 SDK
- FFmpeg (`ffmpeg` + `ffprobe`) and `yt-dlp` on `PATH` (install via your system package manager, or configure `ExternalTools:BinaryFolder` in `appsettings.json`)
- A YouTube Data API key for search/download metadata
- Google OAuth 2.0 Web Client credentials (optional — required for Google Sign-In and YouTube Music likes)

## Configuration

**Browser security upgrades**

- Outside Development the antiforgery cookie is now `__Host-sc_af` with `Secure`. Reload tabs opened before the upgrade if an upload or logout returns HTTP 400. Use HTTPS for non-loopback deployments. WebKit can also reject uploads on loopback HTTP in Production. For local testing, use HTTPS or the Development profile.
- Invalid `WebSockets:AllowedOrigins` entries now prevent startup. Use HTTP or HTTPS origins such as `https://audio.example.com` without credentials, paths, queries or fragments. Behind a TLS proxy, forward the original scheme and host from a trusted proxy. A scheme or port mismatch can force SignalR to use long polling.
- CSP limits scripts, styles, media and connections to the same origin. The application uses external stylesheets and a custom reconnection panel. COOP and CORP are `same-origin`. HSTS has a one-year lifetime on eligible HTTPS responses.

**Upgrade note** — Outside Development, guests sending `X-Forwarded-For` now receive HTTP 403 unless the proxy is configured. Enable `ReverseProxy:Enabled` and trust only your proxy via `KnownProxies` or `KnownNetworks`. Explicit `RejectUnconfiguredForwardedHeaders=false` keeps warning-only behavior. Without trusted forwarding, clients behind a proxy share one address and its limits.

For a private instance set `Access:AllowedEmails`. With Google configured, leaving it empty lets any verified Google account sign in and use the per-account quota. The server logs a warning outside Development.

Configuration lives in `SoundChangerBlazorServer/appsettings.json` (committed with safe defaults and empty secrets):

| Key | Default | Purpose |
| :--- | :--- | :--- |
| `AllowedHosts` | `localhost;127.0.0.1;[::1]` | Allowed request hosts; set to your public domain(s) in production (never `*` or empty — OAuth `redirect_uri` uses request `Host`) |
| `Access:RequireSignIn` | `false` | Require Google Sign-In before accessing the app (restart required to apply) |
| `Access:AllowedEmails` | `[]` | Optional Google email allowlist (empty = any verified Google account; restart required to apply) |
| `Access:AllowedNetworks` | `[]` | Optional CIDR allowlist (e.g. `127.0.0.0/8`); loopback `/health` is always allowed for Docker `HEALTHCHECK` |
| `Workspace:GuestIdleTimeoutMinutes` | `120` | Idle expiry for guest workspaces without open tabs (minutes) |
| `Workspace:UserIdleTimeoutMinutes` | `720` | Idle expiry for signed-in workspaces without open tabs (minutes) |
| `Workspace:CookieLifetimeDays` | `7` | Sliding lifetime for auth and guest workspace cookies (days) |
| `Workspace:MaxSessionLifetimeDays` | `30` | Absolute session lifetime requiring re-authentication regardless of activity (days) |
| `AudioLimits:GuestQuotaMegabytes` | `500` | Disk quota per anonymous guest workspace (MB) |
| `AudioLimits:UserQuotaMegabytes` | `2048` | Disk quota per signed-in user workspace (MB) |
| `AudioLimits:MaxUploadMegabytes` | `256` | Maximum single upload size (MB) |
| `AudioLimits:MaxDownloadMegabytes` | `200` | Maximum single YouTube download size passed to `yt-dlp --max-filesize` (MB) |
| `AudioLimits:MaxTrackDurationMinutes` | `30` | Maximum source track duration for uploads and YouTube (minutes) |
| `AudioLimits:MaxOutputDurationMinutes` | `60` | Maximum rendered output duration after tempo changes (minutes) |
| `AudioLimits:MaxConcurrentProcessingJobs` | `0` (half cores, min 1) | Process-wide concurrent effects, cut, and conversion jobs |
| `AudioLimits:MaxConcurrentDownloads` | `3` | Process-wide concurrent YouTube downloads |
| `AudioLimits:MaxQueuedJobs` | `50` | Scheduler queue length per lane (`Processing` or `Download`). When full, direct calls fail and background jobs retry. |
| `AudioLimits:MaxPendingJobsPerWorkspaceLane` | `5` | Maximum queued and running background jobs per workspace in each lane |
| `AudioLimits:MaxJobHistoryPerWorkspace` | `20` | Maximum finished jobs retained per workspace across both lanes |
| `AudioLimits:MaxConcurrentPeakJobs` | `0` (quarter cores, min 1) | Process-wide concurrent waveform peak extractions |
| `AudioLimits:MaxQueuedPeakJobs` | `16` | Maximum queued jobs in the `Peaks` lane before returning server busy |
| `AudioLimits:MaxPlaylistItems` | `200` | Maximum YouTube playlist entries returned to the UI |
| `AudioLimits:DownloadTimeoutSeconds` | `300` | Timeout per YouTube download or playlist fetch (seconds) |
| `AudioLimits:ProcessingTimeoutSeconds` | `600` | Timeout per audio processing, cut, or conversion job (seconds) |
| `AudioLimits:MaxGlobalStorageMegabytes` | `10240` | Combined limit for registered tracks (including retained originals) and active write reservations across all workspaces (MB). Guest files count once during sign-in. |
| `AudioLimits:MinFreeDiskMegabytes` | `512` | Free space to preserve on the audio volume for SQLite, keys and logs (MiB). Only pending writes reduce the available space reported by the OS. Set to 0 to disable the margin. |
| `AudioLimits:MaxGuestStoragePercent` | `50` | Maximum share (%) of global storage allowed for all guests combined |
| `AudioLimits:MaxUserStoragePercent` | `80` | Maximum share (%) of global storage allowed for all signed-in accounts combined |
| `AudioLimits:UnreferencedFileTtlMinutes` | `360` | Retention of unreferenced files inside active workspaces before cleanup (minutes) |
| `AudioLimits:StorageCleanupIntervalMinutes` | `15` | Cleanup interval (minutes). Unregistered workspace folders expire after the guest idle timeout, measured from the folder modification time. |
| `AudioLimits:MaxLiveGuestWorkspaces` | `200` | Maximum concurrent live guest workspaces across the instance |
| `AudioLimits:MaxGuestWorkspacesPerIp` | `10` | Maximum live guest workspaces per client IP (IPv6 `/56`); separate from `MaxGuestCircuitsPerIp` |
| `AudioLimits:MaxGuestWorkspacesPerNetwork` | `20` | Maximum live guest workspaces across all `/56` prefixes of one IPv6 `/48` |
| `AudioLimits:MaxLaneJobsPerGuestIp` | `3` | Maximum queued or running jobs per scoped lane for guests from one client IP |
| `AudioLimits:MaxCircuitsPerWorkspace` | `8` | Maximum concurrent Blazor tabs/circuits per guest workspace or signed-in account |
| `AudioLimits:MaxGuestCircuitsPerIp` | `15` | Maximum concurrent guest Blazor tabs/circuits per client IP (IPv6 `/56`); separate from `MaxGuestWorkspacesPerIp` |
| `AudioLimits:GuestTabIdleMinutes` | `30` | Inactivity before open guest tabs become eligible for eviction under pressure (minutes) |
| `AudioLimits:GuestMaxLifetimeMinutes` | `360` | Absolute maximum lifetime of a guest workspace regardless of open tabs (minutes) |
| `RateLimits:Enabled` | `true` | Enable per-caller token-bucket rate limits (signed-in per account, guests per IP / IPv6 `/56`) |
| `RateLimits:GuestGlobalSharePercent` | `50` | Share (%) of each global rate-limit budget usable by guests (rounded up, minimum 1) |
| `RateLimits:Search` / `GuestSearch` / `Download` / `Upload` / `Process` | `30` / `10` / `15` / `10` / `40` per `600s` | Per-caller `PermitLimit` and `WindowSeconds` rules |
| `RateLimits:GlobalSearch` / `GlobalDownload` / `GlobalUpload` | `200` / `60` / `60` per `600s` | Process-wide `PermitLimit` and `WindowSeconds` caps across all callers |
| `ReverseProxy:Enabled` | `false` | Opt-in `X-Forwarded-*` headers (requires at least one `KnownProxies` or `KnownNetworks` entry) |
| `ReverseProxy:RejectUnconfiguredForwardedHeaders` | `true` (outside Dev) | Reject guest `X-Forwarded-For` with HTTP 403 when `Enabled=false` (`false` logs warning only) |
| `ReverseProxy:ForwardLimit` | `1` | Maximum trusted reverse-proxy hops |
| `ReverseProxy:KnownProxies` / `KnownNetworks` | `[]` | Trusted proxy IPs / CIDRs (`X-Forwarded-Host` requires explicit `AllowedHosts`) |
| `YoutubeApiSettings:ApiKey` | `""` | YouTube Data API v3 key for search and video metadata |
| `YoutubeApiSettings:DailySearchQuotaUnits` | `8000` | Daily instance-wide `search.list` unit budget (`0` disables guard; resets midnight Pacific) |
| `Google:ClientId` / `ClientSecret` | `""` | Google OAuth 2.0 Web Client credentials; register both `/signin-google` and `/oauthcallback` as redirect URIs |
| `Google:AuthUrl` / `TokenUrl` / `UserInfoUrl` / `RevokeUrl` | `null` | Optional test-only OAuth endpoint overrides (applied to both `Google` sign-in and `YoutubeConsent`) |
| `Storage:DatabasePath` | `App_Data/youtube-cache.db` | SQLite database path (OAuth tokens, session cutoffs, and signed-in user presets) |
| `Storage:AudioPath` | `App_Data/Audio` | Ephemeral workspace root (**single instance only** — acquires `.instance.lock`; fails startup if locked or stale workspace cannot be deleted) |
| `ExternalTools:BinaryFolder` | `""` | Optional directory containing `ffmpeg`, `ffprobe`, and `yt-dlp` (leave empty to resolve from `PATH`) |
| `DataProtection:KeysPath` | `DataProtectionKeys` | Directory storing Data Protection key files |
| `DataProtection:CertificatePath` / `CertificatePassword` | `""` | PKCS#12 `.pfx` path and password to encrypt new Data Protection keys at rest |
| `DataProtection:RequireCertificate` | `Google` configured (outside Dev) | Require certificate outside Development (`false` explicitly opts out; see [Data Protection and upgrades](#data-protection-and-upgrades)) |
| `HttpsRedirection:Enabled` | `true` | Redirect HTTP to HTTPS (`false` in `docker-compose.yml` or behind TLS-terminating proxy) |
| `WebSockets:AllowedOrigins` | `[]` | Optional explicit WebSocket `Origin` allowlist (empty enforces same-origin) |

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

Startup migrates readable legacy OAuth tokens to per-user protection before serving requests. A key reset makes old tokens unreadable. The server logs the affected count and keeps those rows for recovery. Users can reconnect to replace them. If the loss was unexpected, check the key ring and certificate before reconnecting. Cleanup at startup and every 24 hours removes token rows last updated more than 180 days ago. A delayed Google response can only update or clear the credentials used by that request. Disconnect clears local tokens before requesting revocation from Google.

The certificate protects stored keys if a volume backup leaks. FFmpeg and ffprobe still run as the application user and share its access to secrets.

## Run locally

```bash
dotnet restore SoundChangerBlazorServer/SoundChangerBlazorServer.csproj
dotnet run --project SoundChangerBlazorServer --launch-profile https
```

Open `https://localhost:7242` (omitting `--launch-profile https` starts the default `http` profile on `http://localhost:5282`).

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

### SQLite startup initialization, recovery & schema rollback

`SqliteDatabaseInitializer` opens and migrates `App_Data/youtube-cache.db` (schema v8: encrypted OAuth tokens, session cutoffs, and signed-in audio presets) during host startup so corrupt files or permission issues fail fast. If the database file becomes corrupted, delete `App_Data/youtube-cache.db` (plus `-wal`/`-shm` sidecars) and restart; users simply reconnect YouTube Music.

To roll back from schema v8 to a previous v7 release without losing OAuth tokens or session cutoffs, reset `user_version` to `7` (or `5` for v6) from the host or a helper container (the runtime image omits `sqlite3`) before starting the older image:

```bash
sqlite3 <volume>/App_Data/youtube-cache.db "PRAGMA user_version = 7;"
```

The v7 image preserves `UserOAuthTokens` and `UserSessionCutoffs` (leaving the unused `UserAudioPresets` table intact for future upgrades). Without `sqlite3`, delete the database file and have users reconnect YouTube.

### Bumping the pinned `yt-dlp` version

`SoundChangerBlazorServer/Dockerfile` pins `YTDLP_VERSION` along with the exact SHA-256 digests for the onedir archives `yt-dlp_linux.zip` (`amd64`) and `yt-dlp_linux_aarch64.zip` (`arm64`) in a throwaway build stage. The weekly `.github/workflows/ytdlp-release-check.yml` workflow checks for newer releases and opens or updates a GitHub issue with the exact `ARG` values ready to copy into `SoundChangerBlazorServer/Dockerfile`. To check manually:

1. Check the latest `yt-dlp` release tag on <https://github.com/yt-dlp/yt-dlp/releases> and fetch its `SHA2-256SUMS`:
   ```bash
   curl -fsSL "https://github.com/yt-dlp/yt-dlp/releases/download/<VERSION>/SHA2-256SUMS" \
     | grep -E '  yt-dlp_linux(_aarch64)?\.zip$'
   ```
2. Update `ARG YTDLP_VERSION`, `ARG YTDLP_ZIP_SHA256_AMD64`, and `ARG YTDLP_ZIP_SHA256_ARM64` in `SoundChangerBlazorServer/Dockerfile`.
3. Rebuild and verify: `docker compose up --build` (or `docker buildx build --platform linux/amd64,linux/arm64 -f SoundChangerBlazorServer/Dockerfile .`).

## Project structure

- `SoundChanger.Core` – framework-free audio domain models, audio DSP, tenancy/workspace isolation (`WorkspaceKey`, `WorkspaceManager`), job scheduler, and per-workspace `AudioService`.
- `SoundChanger.Infrastructure` – YouTube Data API / `yt-dlp` integration, Google OAuth token refresh/revoke (`GoogleAuthorizationCodeFlow`, `GoogleAccessTokenProvider`), and SQLite v8 persistence (`SqliteDatabase`, `SqliteOAuthTokenStore`, `SqliteSessionCutoffStore`, `SqliteAudioPresetStore`).
- `SoundChangerBlazorServer` – ASP.NET Core host, security middleware (`ClientNetworkFilterMiddleware`, `WorkspaceIdentityMiddleware`), Google OAuth middleware (`/signin-google`, `/oauthcallback`), Minimal API endpoints (`/media`, `/auth/*`), scoped `CircuitUserContext`/`WorkspaceTabTracker`, thin Razor pages, ViewModels, and browser JS interop.
- `SoundChanger.Tests` – xUnit v3 unit, component, and `WebApplicationFactory` HTTP integration tests.
- `SoundChanger.IntegrationTests` – Docker black-box integration tests (Testcontainers against a hardened SUT by default; requires Docker), plus `SoundChanger.IntegrationTests/Probe/HardenedPipelineProbe.csproj` (referenced by integration tests, not in `SoundChangerBlazorServer.slnx`).

## Build and tests

Open `SoundChangerBlazorServer.slnx` in your IDE. `global.json` selects the latest installed .NET 11.0 SDK feature band starting at 11.0.100. All six projects share build settings in `Directory.Build.props`. Change NuGet versions in `Directory.Packages.props` and keep package references in the individual projects. The repository uses nuget.org as its package source.

Restore audits direct and transitive dependencies. Warnings fail the CI build. To check the same rules locally, append `/p:CI=true` to the build command below.

```bash
# Build Release solution
dotnet build SoundChangerBlazorServer.slnx -c Release

# Run unit, component, and in-process integration tests (excludes explicit Perf benchmarks; ffmpeg-dependent tests skip without ffmpeg)
dotnet test --project SoundChanger.Tests/SoundChanger.Tests.csproj

# Run audio pipeline performance benchmarks
dotnet test --project SoundChanger.Tests/SoundChanger.Tests.csproj -- --explicit only

# Run Docker integration tests via Testcontainers (requires Docker)
dotnet test --project SoundChanger.IntegrationTests/SoundChanger.IntegrationTests.csproj

# Run explicit yt-dlp network smoke tests inside the container (requires Docker + internet)
dotnet test --project SoundChanger.IntegrationTests/SoundChanger.IntegrationTests.csproj -- --explicit only
```

CI (`.github/workflows/ci-tests.yml`) runs NuGet Audit, Release build, unit/HTTP tests, JS worklet smoke test, AI PR review script tests, a single GHA-cached `linux/amd64` Docker build, Trivy `HIGH,CRITICAL` SARIF upload + blocking `CRITICAL` gate (`.trivyignore`), Testcontainers integration tests, and TRX artifact uploads on failure. On a weekly schedule (and `workflow_dispatch`), it also runs a fresh `--pull --no-cache` build + explicit perf benchmarks and `yt-dlp` smoke tests (`weekly-amd64`) and a native `ubuntu-24.04-arm` build (`weekly-arm64`).
