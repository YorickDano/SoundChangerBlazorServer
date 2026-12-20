# AGENTS.md — SoundChangerBlazorServer

> **Living document rule for agents:** Keep this file accurate and up to date whenever you add, remove, or change features, routes, services, JS interop, architecture, dependencies, or conventions. Future sessions rely on this file as the source of truth to avoid re-scanning the repository.

---

## 1. Project Overview

**SoundChangerBlazorServer** is a multi-user web application built with **.NET 11 Blazor Server** for processing and modifying audio tracks.

### What it does
- **Guest workspaces + optional Google Sign-In:** Visitors can immediately use **Studio** (`/`) and **Cutter** (`/cutter`) in an isolated, server-signed HttpOnly cookie workspace (`sc_ws`). Visitors can optionally **Sign in with Google** (`openid email profile`) for a stable cross-device identity and **YouTube Music** access (`youtube.readonly` via incremental OAuth). Signing in seamlessly adopts the guest's current audio workspace so uploaded/edited tracks are preserved.
- **Upload or fetch audio:** Upload local audio files (MP3/WAV directly, other audio formats converted via FFmpeg) or search/load tracks and playlists from YouTube (`yt-dlp` + YouTube Data API v3).
- **Real-time live modification in Studio:** Adjust **Tempo** (`0.1x–2.0x`), **Pitch** (`0.1x–2.0x`), **Volume** (`0–10`), and **Bass boost** (`-10 dB` to `+10 dB`) and hear changes live during playback via Web Audio API + SoundTouch AudioWorklet (with soft-knee limiting; live preview clamps Tempo/Pitch at `0.25x` with an inline hint when set below `0.25x`), with a prominent **Live preview On/Off** switch for instant A/B comparison.
- **Offline export & version history:** Apply the exact same DSP settings (including `LimiterSampleProvider` matching the live preview compressor, MPEG-valid sample-rate snapping for **Quality**, channel-preserving **MP3/WAV** export, and MP3 bitrate `128–320 kbps`) locally using SoundTouch.Net + NAudio + FFmpeg, keeping a per-workspace version history with one-click switching, revert, and deletion.
- **Audio Cutter:** Trim a segment (`KeepSelection`) or remove a middle section and stitch the edges (`RemoveSelection`) on a unified interactive HiDPI waveform timeline bar, with zoom/minimap, live fade-in/fade-out and splice-skip auditioning, raised-cosine fades, equal-power splice crossfade, MP3/WAV export, chained re-cutting, download, and delete.
- **YouTube Music browser:** Public music search and genre browsing work via API key for all visitors. Signed-in users can connect YouTube Music (PKCE + cookie-bound state OAuth 2.0) to browse liked music videos (category `"10"`) and personalized artist recommendation shelves, backed by a per-user SQLite cache and one-click disconnect/revoke.

### Architectural & scope boundaries
- **Ephemeral audio workspaces, persistent account state:** Each guest (`g_<rand>`) or signed-in user (`u_<hash>`) owns an isolated `UserWorkspace` (`IAudioService` + `WorkspaceStorage` under `App_Data/Audio/<workspaceKey>/`). Ephemeral workspace audio directories are cleared on server startup (`StorageCleanupWorker.StartAsync`), and inactive workspaces, orphaned directories, and stale unused files are periodically cleaned by `StorageCleanupWorker` (skipping workspaces with active tabs). DataProtection-encrypted OAuth tokens and per-user liked-track caches persist in SQLite (`App_Data/youtube-cache.db`, schema v5).
- **Resource limits & fairness:** `AudioLimitsOptions` (Core, `AudioLimits` section) sets per-workspace disk quotas, max source/output duration, max upload size, and the shared `AudioJobScheduler` lanes. `ActionRateLimiter` (web, `RateLimits` section) throttles interactive Search/Download/Upload/Process actions per account (signed-in) or per client IP (guests).
- **Access model:** Open multi-user by default; optional `Access:RequireSignIn`, `Access:AllowedEmails`, and `Access:AllowedNetworks` (CIDR allowlist) restrict access when configured.
- **Intentionally removed features:** The old canvas **Visualizer** (`/visualizer/{id}`) and **Waveform / AudioExtractor** (`/AudioExtractor`, `/waveform`) pages and all their services/JS/CSS/tests were deliberately removed. Do not re-add them unless requested.

---

## 2. Solution Architecture & Layering Rules

```text
SoundChangerBlazorServer.sln
├── SoundChanger.Core/            Pure audio domain, tenancy & DSP (NO ASP.NET Core / Microsoft.Extensions deps)
├── SoundChanger.Infrastructure/  YouTube API, yt-dlp, Google OAuth HTTP/PKCE/DataProtection, SQLite v5
├── SoundChangerBlazorServer/     Blazor Server host, security middleware, Minimal API endpoints, thin Razor pages, ViewModels, JS interop, CSS
├── SoundChanger.Tests/           xUnit v3 unit, component & in-process integration tests (`Testing/` infra, NSubstitute, TimeProvider.Testing)
└── SoundChanger.IntegrationTests/ Real Docker black-box integration tests (Testcontainers + WireMock + `docker-compose.test.yml`)
```

### Layering rules
1. **`SoundChanger.Core` stays framework-free:** Keep audio domain models (`AudioFile`, `AudioFileKind`, `AudioEffectsSettings`, `AudioCutSettings`, `AudioMediaInfo`, `YoutubeVideo`, `YoutubePlaylist`, etc.), DSP providers & `AudioRanges`, tenancy primitives (`WorkspaceKey`, `CurrentUser`, `FileCleanupResult`, `WriteReservation`, `IUserContext`, `IUserWorkspace`, `IUserWorkspaceManager`, `UserWorkspace`, `UserWorkspaceManager`), `AudioLibrary`, `AudioService`, `AudioJobScheduler`, `UserFacingException`, utilities (`AudioFileName`, `YoutubeIds`, `SafeEvents`, `CoreDiagnostics`), and Core service interfaces (`IAudioService`, `IYoutubeDownloader`) free of ASP.NET Core and `Microsoft.Extensions.*` packages. External integration contracts, models, and options (`IYoutubeMusicService`, `IYoutubeTracksStore`, `IGoogleOAuthClient`, `IOAuthTokenStore`, `GoogleAuthorizationUrlBuilder`, `ExternalToolsOptions`, `GoogleOAuthOptions`, `YoutubeApiOptions`, etc.) live in `SoundChanger.Infrastructure`; web-only DTOs (`OAuthCallbackFeedback`) live in `SoundChangerBlazorServer`.
2. **Program to interfaces at I/O boundaries:** ViewModels and web services depend on Core (`IAudioService`, `IUserContext`, `IUserWorkspace`, `IYoutubeDownloader`) and Infrastructure (`IYoutubeMusicService`, `IGoogleOAuthClient`, `IOAuthTokenStore`, `IYoutubeTracksStore`) interfaces for external I/O and persistence, while single-implementation Infrastructure helpers (`OAuthFlowProtector`, `GoogleAccessTokenProvider`) are injected directly.
3. **Zero `IHttpContextAccessor` in Blazor components/ViewModels:** Identity flows through `ClaimsPrincipal` (`UseAuthentication` + `WorkspaceIdentityMiddleware`) -> `ServerAuthenticationStateProvider` -> scoped `CircuitUserContext` (reads initial authentication state once because sign-in/sign-out always performs full HTTP redirects; also exposes `CookiesUnavailable`). HTTP endpoints read `HttpContext.User` via `CurrentUserClaims`.
4. **Thin `.razor` components:** Pages and shared components own only markup, bindings, and minimal Blazor lifecycle hooks for JS interop. All state, validation, and orchestration live in `ViewModels/` and `Services/`.
5. **Centralized DI & pipeline:** All service, HttpClient, Authentication/Authorization, DataProtection, and options registrations live in `SoundChangerBlazorServer/DependencyInjection/ServiceCollectionExtensions.cs`, and startup initialization, middleware pipeline, and endpoint mapping live in `SoundChangerBlazorServer/DependencyInjection/WebApplicationExtensions.cs` (keeping `Program.cs` declarative and minimal).

---

## 3. Technology Stack & Rationale

| Technology | Role | Why it is used |
| :--- | :--- | :--- |
| **.NET 11 / Blazor Server** | Web UI & server runtime | Keeps file I/O, FFmpeg, yt-dlp, and NAudio server-side without shipping heavy WASM binaries. |
| **ASP.NET Core Cookie + Google Auth** | Multi-user identity & access policy | `sc_auth` HttpOnly cookie + Google OpenID/OAuth sign-in (`UsePkce = true`), paired with anonymous guest `sc_ws` workspaces via `WorkspaceIdentityMiddleware`. |
| **NAudio.Core 3.3.0** | Cross-platform float PCM sample pipeline | Pure managed C# (no Windows-only WASAPI/WinMM/Media Foundation) for WAV/AIFF reading, `SampleChannel`, volume, resampling (`WdlResamplingSampleProvider`), low-shelf EQ (`BiQuadFilter`), clamping, and 16-bit WAV writing. |
| **SoundTouch.Net 2.3.2** | Offline independent tempo & pitch | Industry-standard WSOLA time-stretching/pitch-shifting via custom `SoundTouchSampleProvider` adapter. |
| **Web Audio API + `soundtouch-worklet.js`** | Real-time browser preview | Zero-wait live preview of Tempo, Pitch, Bass (100 Hz lowshelf), and Volume (+ soft limiter) directly on the Studio `<audio>` element via native ES6 `AudioWorkletProcessor` exposing only `pitch`. |
| **FFMpegCore 6.0.0 (FFmpeg + FFProbe)** | MP3 encoding, cutting, cross-platform decode/probe | Cross-platform audio decode/encode and fast `FFProbe.Analyse` metadata probing. |
| **YoutubeDLSharp + `yt-dlp`** | Downloading YouTube audio & playlist entries | Per-call `YoutubeDL` instances write directly into the caller's isolated workspace directory without cross-user collisions. |
| **Google.Apis.YouTube.v3** | YouTube search, video metadata, liked tracks | Public endpoints use API key only (safe for global `IMemoryCache`); liked tracks attach only the authenticated caller's OAuth token. |
| **Microsoft.Data.Sqlite 11.0.1** | Multi-user SQLite store (`App_Data/youtube-cache.db`) | Embedded, transactional, WAL-mode persistence with `PRAGMA user_version` migrations (schema v5: `UserOAuthTokens`, `YoutubeTracks`, `YoutubeCacheState`). |
| **ASP.NET Core Data Protection** | Encrypting cookies, OAuth tickets & SQLite tokens | Persisted to `DataProtectionKeys/` and encrypted uniformly across Windows & Linux via X.509 `.pfx` (`DataProtection:CertificatePath` + `CertificatePassword`). |
| **Custom CSS (`wwwroot/css/main.css`)** | Design system & responsive layout | Self-contained Misty Sumi-e Ink Noir dark theme without Bootstrap. |
| **xUnit v3 (`xunit.v3 4.0.4`) + `Microsoft.AspNetCore.Mvc.Testing`** | Unit & HTTP integration tests | Standalone executable test suite covering DSP, tenancy/workspace isolation, OAuth PKCE/CSRF, SQLite v5 migrations, ViewModels, and Minimal API endpoints. |

---

## 4. How Core Workflows Work (Key Files & Invariants)

### A. Multi-user Identity, Tenancy & Media Serving
- **Files:** `SoundChanger.Core/Tenancy/*`, `SoundChangerBlazorServer/Security/*`, `SoundChangerBlazorServer/Endpoints/MediaEndpoints.cs`, `SoundChangerBlazorServer/Endpoints/AuthEndpoints.cs`, `SoundChangerBlazorServer/Endpoints/HealthEndpoints.cs`, `SoundChangerBlazorServer/Services/StorageCleanupWorker.cs`, `SoundChangerBlazorServer/DependencyInjection/WebApplicationExtensions.cs`, `SoundChangerBlazorServer/Program.cs`.
- **Invariants:**
  - `WebApplicationExtensions.UseSoundChangerPipeline` middleware order: `UseForwardedHeaders` (only when `ReverseProxy:Enabled` + explicit `KnownProxies`/`KnownNetworks`; populates `ForwardedHeadersOptions.AllowedHosts` from configured `AllowedHosts` and disables `XForwardedHost` when `AllowedHosts` is empty or `*`) -> `ClientNetworkFilterMiddleware` (when `Access:AllowedNetworks` non-empty) -> exception/HSTS/HTTPS -> `SecurityHeadersMiddleware` (CSP, `X-Frame-Options: DENY`, `nosniff`, `Referrer-Policy`, `Permissions-Policy`) -> `UseStaticFiles` (`wwwroot/` only) -> `UseRouting` -> `UseAuthentication` -> `WorkspaceIdentityMiddleware` -> `UseAuthorization` -> `UseAntiforgery`.
  - `App_Data/Audio` is **never** mounted with `UseStaticFiles`. All audio playback/downloads use `/media/{fileName}` (`AudioFile.AudioUrl`), which resolves the workspace strictly from `HttpContext.User` claims via `CurrentUserClaims` and delegates filename validation, path containment inside `App_Data/Audio/<workspaceKey>/`, existence checking, and `MarkActive()` to `IUserWorkspaceManager.ResolveFilePath`, validates `.mp3`/`.wav`, sets `Cache-Control: private, no-store` and `X-Content-Type-Options: nosniff`, and serves with `enableRangeProcessing: true` (`206 Partial Content`).
  - `WorkspaceIdentityMiddleware` attaches guest `sc:workspace_key` via an unauthenticated `ClaimsIdentity` (no `authenticationType`) so `IsAuthenticated` remains `false` for guests and `[Authorize]`/`RequireAuthorization("AppAccess")` works naturally; authenticated workspace keys are derived solely in `CurrentUserClaims.TryRead`; warns once if `X-Forwarded-For` arrives while `ReverseProxy:Enabled` is `false` (and rejects guest requests with 403 when opt-in `ReverseProxy:RejectUnconfiguredForwardedHeaders` is `true`).
  - `WorkspaceTabTracker` enforces per-IP concurrent guest circuit limits via singleton `GuestCircuitLimiter` (`MaxGuestCircuitsPerIp`, default 5) and increments/decrements `IUserWorkspace.ActiveTabs` on circuit open/close so `StorageCleanupWorker` preserves active tabs until a guest workspace hits its absolute `GuestMaxLifetimeMinutes` TTL (default 360 min). Directories are created lazily on first write/download.
  - `IUserWorkspace` / `UserWorkspace` does not implement `IDisposable` (so MS.DI scoped factories never dispose shared workspaces on circuit teardown); lifecycle cleanup runs exclusively via `internal UserWorkspace.Close()` from `UserWorkspaceManager`.
  - `IDisposable` page ViewModels (`StudioViewModel`, `CutterViewModel`, `YoutubeMusicViewModel`) are instantiated via `ActivatorUtilities.CreateInstance<T>(Services)` in their owning Razor components rather than registered as `AddTransient` in DI, preventing circuit DI scopes from retaining disposed ViewModels across navigations.
  - `ClientNetworkFilterMiddleware` always permits loopback requests to `/health` so Docker `HEALTHCHECK` stays healthy when `Access:AllowedNetworks` is configured.
  - `AuthEndpoints.NormalizeLocalReturnUrl` delegates to `RedirectHttpResult.IsLocalUrl` (requiring a leading `/`) to block control-character and open-redirect bypasses.
  - `StoragePathValidator.ValidateAudioPath` fails fast on startup if `Storage:AudioPath` equals or encloses `ContentRootPath`, the SQLite DB path, or `DataProtection:KeysPath`; both `StorageCleanupWorker.CleanOnStartupAsync` and `UserWorkspaceManager.DeleteOrphanedDirectoriesAsync` delete only subdirectories whose names pass `WorkspaceKey.IsValid` or `UserWorkspaceManager.IsTombstoneDirectoryName` (`.deleting-<guid>`).
  - Signing in via `/auth/google/login` captures the current guest `sc_ws` key in `AuthenticationProperties.Items["guest_ws"]`; `GoogleSignInHandler.HandleCreatingTicketAsync` checks `Access:AllowedEmails` (logging denials and remote failures at `Warning` using `LogRedaction.Summarize` instead of raw emails), moves the newest guest files that fit within the user's quota (`MoveGuestWorkspaceToUserAsync` skips busy workspaces with active jobs/reservations, skips `.upload`/`.part`/`.ytdl` temp files, purges internal `Converted` MP3 cache entries, holds destination `WriteReservation` handles until `ImportTracks` finishes, raises `IUserWorkspace.Moved` so other guest tabs reload under `sc_auth` via `MainLayout`, returns `GuestAdoptionResult`, deletes overflow files, and resolves filename collisions like `song.mp3` -> `song_2.mp3`), and deletes `sc_ws`.
  - `POST /auth/logout` and `POST /auth/youtube/disconnect` validate antiforgery tokens (populated in `_Host.cshtml` -> `App.razor` -> scoped `CircuitAntiforgeryToken`).

### B. Studio & Real-Time Live Preview (`/`, `/{id:length(11)}`)
- **Files:** `Pages/Index.razor`, `ViewModels/StudioViewModel.cs`, `Shared/StudioPlayerDock.razor`, `Shared/AudioPlayerBar.razor`, `Shared/InlineErrorBanner.razor`, `Utils/Format.cs`, `Utils/JsRuntimeExtensions.cs`, `wwwroot/js/audio-player.interop.js`, `wwwroot/js/realtime-audio.interop.js` (lazy ES module), `wwwroot/js/soundtouch-worklet.js`, `wwwroot/js/app.js`.
- **Invariants:**
  - Each workspace owns one unified thread-safe `AudioLibrary` (`SoundChanger.Core/Services/AudioLibrary.cs`) storing immutable `AudioFile` records (`sealed record` with `AudioFileKind = Original | Effect | Cut | Converted`, `ParentId`, `CreatedAt`), monotonic IDs, and `SafeEvents.Raise`-isolated change notifications. Track selection lives strictly per tab in `StudioViewModel` / `CutterViewModel` (never shared on `AudioService`), with cross-page handoffs via `?trackId=<id>`.
  - `ApplyEffectsAsync(int sourceId, ...)`, `CutAsync(int sourceId, ...)`, and `ConvertToMp3Async(int sourceId, ...)` target explicit track IDs, run through the unified `IUserWorkspace.RenderNewFileAsync` pipeline, and return the newly registered `AudioFile`. `DeleteTrack(int id)` refuses deletion with `UserFacingException.TrackInUse()` when a track (or its converted child) has an active reservation.
  - `LoadYoutubeVideoAsync` and `StudioViewModel.InitializeAsync` match `Kind == AudioFileKind.Original && VideoId == videoId` so deleting the original does not open a modified version as the original; stale missing-on-disk tracks and their `Converted` children are cleaned with `LibraryChanged`.
  - `StudioViewModel` owns per-tab Studio state plus MP3 download conversion (`DownloadTrackAsync` used by `StudioPlayerDock`), subscribes to `IAudioService.LibraryChanged` (unsubscribing in `Dispose`), tracks `ActiveOperation` (`StudioOperation`), guards async operations with `if (IsBusy) return;`, holds immutable `AudioEffectsSettings` (`AudioRanges` bounds, `128–320 kbps` with `192 kbps` default), and renders contextual inline errors (`UploadError`, `YoutubeSearchError`, `EffectsError`, `LibraryError`) via `InlineErrorBanner`.
  - `AudioEffectsSettings` and `AudioCutSettings` are immutable `sealed record` types with normalizing `Create(...)` factories; Studio sliders/export selects are also disabled while `IsBusy`.
  - `StudioPlayerDock` lazy-imports `./js/realtime-audio.interop.js` via Blazor JS ES module `import` only when Live Preview is turned on (default off), passing `AudioRanges.MinLivePreviewFactor` to JS in `LiveAudioState`. Once pitch shift activates during a preview session, the stereo-explicit native ES6 `soundtouch-worklet.js` (configured with the worklet global `sampleRate`, zero-filled underruns, `'reset'` buffer clearing on seek/reconnect, and exposing only `pitch`) stays routed for the rest of the preview session to avoid bypass-switch discontinuities.
  - `JsRuntimeExtensions` catches circuit-teardown exceptions (`JSDisconnectedException`, `TaskCanceledException`, `ObjectDisposedException`) and catches/logs `JSException` (without swallowing `InvalidOperationException`). Core warnings route through `CoreDiagnostics.Configure(...)` (wired in `WebApplicationExtensions.InitializeSoundChangerAsync` to `ILogger`) with zero `Debug.WriteLine` calls in Core.

### B2. Resource Limits, Job Queue & Rate Limiting
- **Files:** `SoundChanger.Core/Options/AudioLimitsOptions.cs`, `SoundChanger.Core/Jobs/AudioJobScheduler.cs`, `SoundChanger.Core/Jobs/AsyncTimeout.cs`, `SoundChanger.Core/Audio/AudioSizeEstimator.cs`, `SoundChanger.Core/Audio/MediaProbe.cs`, `SoundChanger.Core/Audio/FfmpegPcmReader.cs`, `SoundChanger.Core/Audio/SampleProviderPipeSource.cs`, `SoundChanger.Core/Audio/CountingSampleProvider.cs`, `SoundChanger.Core/Services/UserFacingException.cs`, `SoundChanger.Infrastructure/YouTube/YoutubeDownloadPolicy.cs`, `SoundChanger.Infrastructure/YouTube/YoutubeSearchCache.cs`, `SoundChangerBlazorServer/Security/ActionRateLimiter.cs`, `SoundChangerBlazorServer/Security/RateLimitedAction.cs`, `SoundChangerBlazorServer/Security/RateLimitOptions.cs`, `SoundChangerBlazorServer/Services/StorageCleanupWorker.cs`, `SoundChangerBlazorServer/Utils/UiErrorFormatting.cs`.
- **Invariants:**
  - Startup validation: `AudioLimitsOptions.Validate()`, `AccessOptionsValidator`, `ReverseProxyOptionsValidator`, `YoutubeApiOptionsValidator`, and `RateLimitOptions.IsValid(...)` (`ValidateOnStart`) fail fast on invalid/negative config values.
  - Every CPU-heavy or download operation runs through `IUserWorkspace.RunJobAsync(AudioJobKind, ...)` (via `IUserWorkspace.RenderNewFileAsync` for Effects/Cut/Convert, plus `LoadYoutubeVideoAsync` and upload verification/transcoding), which enforces per-job timeouts (`ProcessingTimeout` / `DownloadTimeout`) once a slot is acquired and uses async cancellable `AudioInput.OpenAsync` for compressed decode. The singleton `AudioJobScheduler` bounds concurrency per lane (`Processing`, `Download`) via CAS admission control, allows up to 1 `Download` + 1 `Processing` job concurrently per workspace (rejecting a 2nd job in the same lane with `UserFacingException.WorkspaceBusy()`), also exposes `RunUnscopedAsync` for shared playlist fetches on the `Download` lane, isolates callback errors via `SafeEvents.Raise`, emits `Idle` before releasing the workspace busy slot, and reports `AudioJobState` (`Queued`/`Running`/`Idle`) and `QueuedJobCount` to `IUserWorkspace.JobStateChanged` (`MainLayout` shows a queue banner). Never call `RunJobAsync` from inside another job of the same lane in the same workspace.
  - Page-level cancellation: `StudioViewModel`, `CutterViewModel`, and `YoutubeMusicViewModel` own a `CancellationTokenSource` disposed with their Razor component (`Index.razor`, `Cutter.razor`, `YoutubeMusic.razor`) so closing or navigating away cancels in-flight exports/cuts/uploads/searches. Post-job metadata probing and library registration run with `CancellationToken.None` so navigating away milliseconds after a completed render never orphans the file.
  - Quotas, guest eviction, WAV RIFF ceiling, cleanup & duration probes: `MediaProbe` consolidates all async-only probing and upload inspection (fail-closed without full-file decode fallback; direct WAV/AIFF headers are read in-process via `AudioInput.TryProbeDirect`, while compressed files use `FFProbe.AnalyseAsync`). Every `FFProbe` and `FFMpeg` call reading untrusted media enforces `MediaProbe.SafeInputArgs` (`-protocol_whitelist file`, narrowed `-format_whitelist mp3,wav,flac,ogg,mov,mp4,m4a,matroska,webm,aac,aiff`, explicit audio-only `-codec_whitelist`, and `-vn -sn -dn -map 0:a:0`) plus `-t` / `-fs` output caps and internal `-ac <= 2` / `-ar <= 48000` caps. All writes use disposable `WriteReservation` (`ReserveWrite(bytes, paths)` / `ReserveUniqueFileName`), holding upfront byte estimates inside scheduler slots (calling `ReleaseBytes()` before `VerifyWithinQuota()` so written files are not double-counted) and keeping path reservations alive until registered in `AudioLibrary` ("reserve before create, reference before release"). All uploads (`AudioUploadService.SaveUploadAsync`) reserve space atomically, stage into a reserved `<unique>.upload` file, inspect real container/codec via `MediaProbe.InspectUploadAsync`, keep only direct PCM WAV codecs (`pcm_u8`, `pcm_s16le`, `pcm_s24le`, `pcm_s32le`, `pcm_f32le`) as `.wav`, verify `KeepAsMp3` uploads against forged Xing/VBRI headers via `MediaProbe.VerifyMp3DurationAsync`, transcode other whitelisted audio formats to `.mp3`, and register into `AudioLibrary` before releasing path reservations. `AudioProcessor.ApplyEffectsAsync` and `CutAsync` compute output `AudioMediaInfo` via `CountingSampleProvider` without re-probing, and `AudioService.AddTrack`/`ImportTracks` never probe. `WorkspaceStorage` (`internal sealed`) deletes oldest unused files first (stopping once enough bytes are freed) before rejecting, protects both exact reserved paths and reserved directory prefixes (`WorkspacePathGuard.IsWithinRoot`), and checks `MaxGuestStorageBytes` (`MaxGuestStoragePercent`, default 50%) and `MaxGlobalStorageBytes` across active workspaces including other workspaces' reservations (`GetAuthoritativeCommittedBytes`). When guest or global storage hits its ceiling, `UserWorkspaceManager` reclaims unused files and evicts oldest idle guest workspaces (`ActiveTabs == 0`) first, then TTL-expired guests (`CreatedUtc` older than `GuestMaxLifetimeMinutes`, default 6 h) even with active tabs, while never evicting signed-in user workspaces or any workspace with `JobState != Idle || HasReservedPaths`. `UserWorkspaceManager` keeps 64-slot striped key locks strictly O(1) (detaching directories via rename to `.deleting-<guid>` tombstones under lock and performing all recursive deletes/walks/migrations outside locks). `StorageCleanupWorker` clears valid workspace and tombstone directories on startup (`StartAsync`) and periodically removes inactive/expired workspaces, orphaned/tombstone directories, and stale unused files inside active workspaces older than `UnreferencedFileTtl` (skipping referenced library paths, reserved paths/prefixes, and active `.part`/`.ytdl` files). `IUserWorkspace.CachedUsedBytes`, `StorageChanged`, `JobStateChanged`, and `Moved` keep `MainLayout` current across tabs.
  - YouTube downloads, URL parsing & quota protection: `YoutubeIds` (`SoundChanger.Core/Utils/YoutubeIds.cs`) consolidates video/playlist ID validation (`^[A-Za-z0-9_-]{11}$`, `^[A-Za-z0-9_-]{2,64}$`), URL building, and URL/fragment parsing (`TryParseVideoId` for `v=`, `youtu.be`, `/shorts/`, `/embed/`, `/live/`, `music.youtube.com`, and scheme-less URLs; `TryParsePlaylistId`). Direct video URLs in Studio resolve via `IYoutubeDownloader.GetVideoAsync` (`videos.list`, 1 unit, cached) instead of `search.list` (100 units); free-text queries are capped at `YoutubeApiOptions.MaxSearchQueryLength` (150 chars). Singleton `YoutubeQuotaBudget` enforces an instance-wide daily `search.list` unit budget (`YoutubeApiSettings:DailySearchQuotaUnits`, default 8,000, resetting at midnight `America/Los_Angeles`). Downloads fetch `snippet,contentDetails` first, reject live/upcoming broadcasts, unknown durations, and tracks over `MaxTrackDuration`, run `yt-dlp` inside an isolated per-job staging directory (`<root>/.dl/<guid>`) cleaned up in `finally` with `YoutubeDownloadPolicy.BuildDownloadOptions` (`--max-filesize`, `--match-filters`, `--no-playlist`, `--socket-timeout`, `--ignore-config`), and move finished files to workspace root with collision avoidance. Playlist fetches validate entry IDs with `YoutubeIds.IsValidVideoId`, run on the `Download` scheduler lane with `YoutubeDownloadPolicy.BuildPlaylistOptions` (`--playlist-items 1:N`, `--socket-timeout`, `--ignore-config`), and use `YoutubeSearchCache.GetOrCreateCancellableAsync` (cancelling `yt-dlp` when zero waiters remain). Studio video/playlist searches, `YoutubeMusicService.SearchTracksAsync` (keyed by normalized query + `pageToken`), and channel recommendation shelves (fetched via channel uploads playlist `"UU" + channelId[2..]` + `videos.list` = 2 units instead of `search.list` = 101 units) share a singleton `YouTubeService` and `YoutubeSearchCache` (`SizeLimit = 512`, 30 min TTL for non-empty, 5 min negative cache for empty results; API-key data only).
  - Limit/queue/rate-limit/timeout/sign-in-required errors use the unified `UserFacingException : Exception` (with static factory methods for quota, duration, size, job queue, rate limit, and sign-in requirements); ViewModels render `ex.Message` inline, redact raw queries/filenames/emails in logs via `LogRedaction.Summarize`, and never expose raw `ex.Message` from unexpected exceptions (formatting unexpected errors with a short correlation ID via `UiErrorFormatting.WithCorrelationId` matching the server warning log). Interactive actions run over SignalR, so rate limiting is enforced via required `ActionRateLimiter` (`Security/`) in `StudioViewModel` (including `DownloadTrackAsync` when `NeedsMp3Conversion` is true), `CutterViewModel`, and `YoutubeMusicViewModel` (including `InitializeAsync` and `RetryExploreAsync`), using manually replenished `TokenBucketRateLimiter` instances (`AutoReplenishment = false` + `TryReplenish()` on demand) in bounded per-action caches (`SizeLimit = 10_000`) plus stricter `GuestSearch` (`10/600s` vs signed-in `Search` `30/600s`) and process-wide `Global*` action caps. The client IP reaches the circuit as `sc:client_ip` via `WorkspaceIdentityMiddleware.NormalizeClientIp` (IPv6 grouped by `/56`), and missing client IPs collapse into the shared `ip:unknown` bucket. Optional `Access:RequireSignInForDownloads` blocks guest downloads/exports with `UserFacingException.SignInRequiredForDownloadsAndExports()`.

### C. Cutter (`/cutter`)
- **Files:** `Pages/Cutter.razor`, `ViewModels/CutterViewModel.cs`, `wwwroot/js/cutter.interop.js` (lazy ES module), `SoundChanger.Core/Audio/AudioCutSampleProvider.cs`.
- **Invariants:**
  - Cutter operates directly against the workspace's unified `IAudioService` / `AudioLibrary` (`CutAsync`, `GetTracks(AudioFileKind.Cut)`, `DeleteTrack`) with zero directory scanning or N×ffprobe on page load. `CutterViewModel` subscribes to `IAudioService.LibraryChanged` (unsubscribing in `Dispose`), swaps immutable `SavedCuts` and `LibraryTracks` snapshots, and keeps source selection per tab (navigating to `/?trackId=<id>` on "Studio").
  - `CutterViewModel` aligns `MaxFadeSeconds` (`10.0`), `MaxCrossfadeSeconds` (`5.0`), and `MinSelectionSeconds` (`0.1`) with Core `AudioRanges`.
  - `Cutter.razor` lazy-imports `./js/cutter.interop.js` as a Blazor JS ES module when `ViewModel.IsReady` becomes true, and disposes both the module state and `IJSObjectReference` on teardown.
  - `StorageCleanupWorker.CleanOnStartupAsync()` deletes only `WorkspaceKey.IsValid` and `UserWorkspaceManager.IsTombstoneDirectoryName` subdirectories on startup (never deleting non-workspace files or directories).

### D. YouTube Music & Hardened Per-User Google OAuth (`/youtubemusic`, `/auth/youtube/*`, `/oauthcallback`)
- **Files:** `Pages/YoutubeMusic.razor`, `ViewModels/YoutubeMusicViewModel.cs`, `ViewModels/YoutubeExploreFeedBuilder.cs`, `Shared/YoutubeMusicTrackCard.razor`, `Shared/YoutubeMusicShelfSection.razor`, `Shared/YoutubeMusicTrackRow.razor`, `Endpoints/YoutubeOAuthEndpoints.cs`, `Services/OAuth/YoutubeOAuthFlowService.cs`, `Services/OAuth/OAuthCallbackFeedback.cs`, `SoundChanger.Infrastructure/Persistence/SqliteDatabase.cs`, `SoundChanger.Infrastructure/OAuth/*`, `SoundChanger.Infrastructure/YouTube/*`.
- **Invariants:**
  - YouTube OAuth uses HTTP Minimal API endpoints (`GET /auth/youtube/connect`, `GET /oauthcallback`, `POST /auth/youtube/disconnect`) backed by `YoutubeOAuthFlowService`, with PKCE (`S256`), a 10-minute DataProtected HttpOnly cookie (`sc_yt_oauth`, `Path=/oauthcallback`) deleted immediately on callback (single-use), constant-time `state` verification, `ticket.UserId == currentUserId` binding, and request-derived `RedirectUri` (`Request.Scheme`/`Host` after forwarded headers) when `Google:RedirectUri` is left empty (the default).
  - `YoutubeMusicViewModel` guards `InitializeAsync` against re-entrancy, rate-limits `RetryExploreAsync`, and refreshes page 1 of liked tracks on visit to prepend newly liked IDs ahead of the SQLite cache.
  - `IOAuthTokenStore` (`SqliteOAuthTokenStore`) and `IYoutubeTracksStore` (`SqliteYoutubeTracksStore`) require an explicit `userId` on every method; both access and refresh tokens are DataProtection-encrypted in SQLite `UserOAuthTokens`.
  - `GoogleAccessTokenProvider` serializes refreshes per `userId` via singleton `UserRefreshLockRegistry` (`ConcurrentDictionary<string, SemaphoreSlim>`), and clears stored tokens on `GoogleOAuthException` (`IsInvalidGrant`).
  - `YoutubeMusicService` never attaches user OAuth tokens to public endpoints (`YoutubeSearchCache` / `IMemoryCache`); OAuth is used strictly in `GetLikedTracksAsync`.
  - Schema upgrades from v1–v3 drop unowned legacy `YoutubeTracks`/`YoutubeCacheState` tables and ignore legacy `youtube-tracks.json` to prevent cross-user data leakage; v4->v5 rebuilds `UserOAuthTokens` without the legacy `Users` foreign key (preserving tokens) before dropping the unused `Users` table.

---

## 5. Cross-Platform & Configuration Notes

- **External tools (`ffmpeg`, `ffprobe`, `yt-dlp`):**
  - **Unified `PATH`-first discovery:** `FFMpegCore` and `YoutubeDLSharp` resolve `ffmpeg`, `ffprobe`, and `yt-dlp` from the system `PATH` by default (Docker installs `ffmpeg` via apt and copies a pinned, SHA-256-verified standalone `yt-dlp` binary from a throwaway `ytdlp` stage in `SoundChangerBlazorServer/Dockerfile`, with `python3` and `curl` omitted from the final stage).
  - **Optional config override (`ExternalTools` section):** Set `ExternalTools:BinaryFolder` (or explicit `YtDlpPath` / `FFmpegPath`) to point at a custom directory without hardcoded tool paths or OS branches.
  - **Startup probe (`ExternalToolsStartupCheck`):** Non-blocking static check scheduled via `app.Lifetime.ApplicationStarted.Register(...)` in `WebApplicationExtensions.InitializeSoundChangerAsync` runs a cross-platform process probe (`ffmpeg -version`, `ffprobe -version`, `yt-dlp --version`) in the background with a short timeout without blocking HTTP readiness and logs an OS-agnostic warning if any tool cannot be launched.
- **Audio decoding & encoding (`AudioInput`, `FfmpegPcmReader`, `SampleProviderPipeSource`):** Uncompressed PCM/IEEE float `.wav` and `.aiff` are read directly in-process via `NAudio.Core` (`WaveFileReader`/`AiffFileReader` + `SampleChannel`, with direct stream-position seek for `KeepSelection`); all compressed formats (`.mp3`, `.ogg`, `.flac`, `.m4a`, ADPCM `.wav`, etc.) stream directly from FFmpeg as 32-bit IEEE float PCM (`-f f32le pipe:1`, capped at `-ac <= 2`, `-ar <= 48000`, `-t`, and `-fs`), and MP3 exports stream 16-bit PCM (`-f s16le`) straight into `libmp3lame` via `SampleProviderPipeSource` (`FromPipeInput`) with zero temporary WAV files on disk. `AudioProcessor.BuildCutPipeline` wraps `AudioCutSampleProvider` in `LimiterSampleProvider` for `RemoveSelection` splice crossfades so correlated +3 dB peaks are limited cleanly without hard-clipping.
- **Workspace path containment & lookups:** `WorkspacePathGuard.IsWithinRoot` verifies containment using `Path.GetRelativePath` (rejecting rooted results, root itself, and `..` traversal), and workspace file/reservation lookups (`AudioService`, `WorkspaceStorage`, `UserWorkspaceManager`, `CutterViewModel`) use uniform `StringComparer.OrdinalIgnoreCase` keys across all OSes.
- **Configuration (`appsettings.json` committed with safe defaults and empty secrets; use `dotnet user-secrets`, gitignored `appsettings.Development.json`, or env vars):**
  - `AllowedHosts` (default `"localhost;127.0.0.1;[::1]"`)
  - `Access:RequireSignIn` (default `false`), `Access:RequireSignInForDownloads` (default `false`), `Access:AllowedEmails` (`[]`), `Access:AllowedNetworks` (`[]` CIDR list)
  - `Workspace:GuestIdleTimeoutMinutes` (`120`), `UserIdleTimeoutMinutes` (`720`), `CookieLifetimeDays` (`7`)
  - `ReverseProxy:Enabled` (`false`), `RejectUnconfiguredForwardedHeaders` (`false`), `ForwardLimit` (`1`), `KnownProxies` (`[]`), `KnownNetworks` (`[]`) — throws at startup if `Enabled=true` with empty lists; binds `ForwardedHeadersOptions.AllowedHosts` from `AllowedHosts`
  - `YoutubeApiSettings:ApiKey`, `DailySearchQuotaUnits` (`8000`)
  - `Google:ClientId`, `ClientSecret`, `Scope`, `RedirectUri`, `TokenUrl`, `AuthUrl` (add both `/signin-google` and `/oauthcallback` to Google Cloud Console Authorized Redirect URIs)
  - `Storage:DatabasePath` (default `App_Data/youtube-cache.db`)
  - `Storage:AudioPath` (default `App_Data/Audio`; overridden to temp directories by integration test hosts)
  - `ExternalTools:BinaryFolder`, `YtDlpPath`, `FFmpegPath` (optional; leave empty to use `PATH`)
  - `DataProtection:KeysPath` (default `DataProtectionKeys`), `CertificatePath`, `CertificatePassword`, `RequireCertificate` (`false`; warns in all non-Development environments when unencrypted, fails startup when `true` outside Development)
  - `GET /health` anonymous liveness endpoint (used by Docker `HEALTHCHECK` via `/usr/local/bin/healthcheck` — a `/bin/bash` `/dev/tcp` probe without `curl` — and by integration readiness probes even when `Access:RequireSignIn=true`)
  - **Hardened Docker runtime (`SoundChangerBlazorServer/Dockerfile`, `docker-compose.yml`, `docker-compose.test.yml`):** Non-root `USER $APP_UID` (`1654`), pre-chowned `/app/App_Data/Audio` & `/app/DataProtectionKeys`, `HOME=/tmp` & `XDG_CACHE_HOME=/tmp/.cache`, `read_only: true`, executable `tmpfs` `/tmp:size=256m,exec,nosuid,nodev` (needed by PyInstaller standalone `yt-dlp`; zero temp WAVs touch `/tmp`), `mem_limit: 2g`, `cpus: 2.0`, `pids_limit: 256`, `no-new-privileges:true`, and `cap_drop: ["ALL"]`.
  - `HttpsRedirection:Enabled` (default `true`; `false` in `docker-compose.override.yml`)
  - `SecurityHeaders:Enabled` (default `true`), `SecurityHeaders:CspReportOnly` (default `false`)
  - `AudioLimits:*` (quotas, global disk cap, `MaxGuestStoragePercent`, `MaxLiveGuestWorkspaces`, `MaxGuestWorkspacesPerIp`, `MaxGuestCircuitsPerIp`, `GuestMaxLifetimeMinutes`, durations, upload/download sizes, download/processing timeouts, unused file TTL, `StorageCleanupIntervalMinutes`, job concurrency/queue, playlist cap) and `RateLimits:*` (`Enabled`, `Search`/`GuestSearch`/`Download`/`Upload`/`Process` + `GlobalSearch`/`GlobalDownload`/`GlobalUpload`/`GlobalProcess` with `PermitLimit` + `WindowSeconds`)

---

## 6. UI / UX Conventions

- **Contextual inline errors:** Always show validation/action errors inline near the triggering control (`.inline-error` + `.input.is-invalid`) rather than at the top of the page.
- **Prominent interactive controls:** Key workflow toggles (**Live preview** animated switch, **Show versions** button with count badge and chevron) should be visually prominent and self-explanatory.
- **Blazor `@key` placement:** Always place `@key` on the component or outer element inside the parent `@foreach`, never only inside a child component's root tag.
- **Static asset versioning:** Keep `asp-append-version="true"` on CSS and JS references in `_Host.cshtml` and `Error.cshtml`.
- **Safe URL rendering:** Avoid interpolating external URLs into inline `style="background-image: url(...)"`; use `<img>` elements instead.

---

## 7. Build, Run & Test Commands

```powershell
# Build full solution (Debug / Release)
dotnet build SoundChangerBlazorServer.sln
dotnet build SoundChangerBlazorServer.sln -c Release

# Run all fast unit, component & in-process integration tests (no Docker required)
dotnet test --project SoundChanger.Tests/SoundChanger.Tests.csproj

# Run only a specific test category (Unit / Integration / Persistence / AudioDsp / Perf)
dotnet test --project SoundChanger.Tests/SoundChanger.Tests.csproj -- --filter-trait Category=Unit

# Run real Docker integration tests via Testcontainers (auto-builds Dockerfile + WireMock)
dotnet test --project SoundChanger.IntegrationTests/SoundChanger.IntegrationTests.csproj

# Run real Docker black-box stack via docker-compose (SUT + WireMock + test-runner)
docker compose -f docker-compose.test.yml up --build --abort-on-container-exit --exit-code-from test-runner
docker compose -f docker-compose.test.yml down -v --remove-orphans

# Run locally (HTTPS: https://localhost:7242)
dotnet run --project SoundChangerBlazorServer

# Run with Docker (Production defaults, bound to 127.0.0.1:8080)
docker compose up --build

# Run with Docker in Development mode
docker compose -f docker-compose.yml -f docker-compose.dev.yml up --build
```

## 8. CI & Automation

- **Build & Test (`.github/workflows/ci-tests.yml`):** Runs on `push`/`pull_request` to `master` (and manual `workflow_dispatch`) on `ubuntu-latest` with SHA-pinned GitHub Actions, .NET 11, NuGet caching, FFmpeg (`apt-get`), a vulnerable NuGet package gate (`dotnet list package --vulnerable --include-transitive`), Release build of `SoundChangerBlazorServer.sln`, `SoundChanger.Tests` (excluding `Category=Perf` benchmarks via `--filter-not-trait Category=Perf`), and a follow-up `docker-integration-tests` job on `ubuntu-latest` that verifies multi-arch `docker buildx build --platform linux/amd64,linux/arm64`, asserts non-root `id -u != 0`, `yt-dlp --version`, and absence of `curl`/`python3` under read-only/dropped-caps runtime, scans the image with Trivy (`CRITICAL`, `ignore-unfixed: true`), and executes both `SoundChanger.IntegrationTests` (Testcontainers with named volumes) and `docker-compose.test.yml`. Dependabot (`.github/dependabot.yml`) tracks weekly updates for `github-actions`, `nuget`, and `docker`.
- **Test infrastructure conventions (`SoundChanger.Tests/Testing/`):**
  - Use DI-backed harnesses (`TestServiceContainer`, `StudioTestHarness`, `CutterTestHarness`, `YoutubeMusicTestHarness`, `OAuthTestHarness`, `GoogleSignInTestHarness`) rather than manually calling multi-dependency constructors in tests.
  - Reuse stateful fakes from `Testing/Fakes/` (`FakeYoutubeDownloader`, `FakeGoogleOAuthClient`, `FakeOAuthTokenStore`, `FakeYoutubeTracksStore`, `FakeYoutubeMusicService`, `FakeUserContext`, `TestClock`, `ObservableFakeTimeProvider`) and builders from `Testing/Builders/` (`TestAudioData`, `TestUsers`, `TestYoutubeData`, `TestOptions`), and use `NSubstitute` for lightweight interaction verification or new interfaces.
  - Use `TestWorkspace`, `TestWorkspaceManager`, `TestSqliteDatabase`, `AudioTestFiles` (in-memory cached WAV/AIFF), and `SoundChangerWebAppFactory` (`DefaultWebAppFixture` / `RequireSignInWebAppFixture`) for isolated, leak-free tests; never touch `SoundChangerBlazorServer/App_Data/Audio` from tests.
- **AI PR Code Review (`.github/workflows/ai-pr-review.yml`, `.github/scripts/ai_pr_review.py`):** Runs on pull requests (and via manual `workflow_dispatch`) using the **Google AI Studio Gemini API** free tier (`GEMINI_API_KEY` repository secret). Defaults to `gemini-3.8-flash` (override via repo variable `AI_REVIEW_MODEL`, falls back to `gemini-3.6-flash` / `gemini-3.5-flash-lite` / `gemini-4-hydrogen`), loads conventions from `AGENTS.md`, and maintains a single sticky review comment per PR in English.

---

## Agent skills

### Issue tracker

Issues and specs are tracked as local markdown files under `.scratch/`. See `docs/agents/issue-tracker.md`.

### Triage labels

Default five canonical triage roles (`needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`). See `docs/agents/triage-labels.md`.

### Domain docs

Single-context layout (`GLOSSARY.md` and `docs/adr/` at the repo root). See `docs/agents/domain.md`.
