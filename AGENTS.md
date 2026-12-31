# AGENTS.md — SoundChangerBlazorServer

> Update only when invariants, commands, structure, or CI change; keep details in code/XML docs.

## 1. Product

Multi-user **.NET 11 Blazor Web App** (Interactive Server, no prerender) audio processor: Studio (`/`), Cutter (`/cutter`), YouTube Music (`/youtubemusic`).
Guests use signed cookie workspaces (`sc_ws`); optional Google Sign-In (`openid email profile`) adds YouTube OAuth (`youtube.readonly`).
Workspace audio is ephemeral (cleared on restart, idle/lifetime expiry, or pressure); SQLite (`App_Data/youtube-cache.db`, v8) and `DataProtectionKeys/` persist account state (likes in VM memory only).
Features & config: `README.md`.

## 2. Solution map

- `SoundChanger.Core` - audio, DSP, tenancy, scheduler.
- `SoundChanger.Infrastructure` - YouTube API, `yt-dlp`, OAuth, SQLite.
- `SoundChangerBlazorServer` - Blazor host, security, APIs, VMs, UI, JS/CSS.
- `SoundChanger.Tests` - xUnit v3 unit, component, HTTP tests.
- `SoundChanger.IntegrationTests` - Docker (Testcontainers, hardened SUT by default).
- `HardenedPipelineProbe.csproj` - probe (`SoundChanger.IntegrationTests/Probe/`, outside `.slnx`).

## 3. Layering rules

1. Keep `SoundChanger.Core` free of ASP.NET Core; `Microsoft.Extensions.*.Abstractions` only.
2. Program to interfaces at I/O boundaries; inject single-implementation helpers directly.
3. No `IHttpContextAccessor` in components/VMs; identity flows `ClaimsPrincipal` -> `SessionRevalidatingAuthStateProvider` -> `CircuitUserContext` (HTTP uses `CurrentUserClaims`).
4. Components own markup and JS interop; state, validation, and logic live in `ViewModels/` and `Services/`.
5. Register DI, auth, options and middleware only in `DependencyInjection/`. Keep `Program.cs` minimal.

## 4. Invariants

- **Cutter:** Server chooses ~200 peaks/s (3200–131072 bytes). Cache 16 MiB, entries in KiB, key includes `BucketCount` (0 = auto). Zoom stops at 1 peak/bar or 1 s.
- **Workspace isolation:** Workspace key only from claims (`CurrentUserClaims.cs`); tracks only in own workspace (`AudioService.cs`) - `CurrentUserClaimsTests.cs`.
- **Media serving:** Never serve `App_Data/Audio` statically; `/media/*` uses `IUserWorkspaceManager.ResolveFilePath` (`private, no-cache` + ETag/`304`, `private, no-store` on errors; logout `Clear-Site-Data: "cache"`) (`MediaEndpoints.cs`, `AuthEndpoints.cs`).
- **Static assets:** `MapStaticAssets().ShortCircuit()` runs before auth/workspace middleware (`WebApplicationExtensions.cs`).
- **Hosting:** `App.razor` (static SSR root) + `AppRoutes.razor` (`MapRazorComponents<App>().AddInteractiveServerRenderMode().WithStaticAssets()`, `UseAntiforgery()` required, `ContentSecurityFrameAncestorsPolicy = null`). Interactive pages run with `prerender: false` and pass antiforgery `App.razor -> AppRoutes -> CircuitAntiforgeryToken`. Status pages (`AuthDenied`, `AuthError`, `Error`, `NotFound`) use `StatusPageLayout` + `[ExcludeFromInteractiveRouting]` (no circuit, no `blazor.web.js`).
- **Path safety:** Containment (`WorkspacePathGuard.cs`), sanitization (`AudioFileName.cs`), startup `Storage:AudioPath` validation (`StoragePathValidator.cs`) - `WorkspacePathGuardTests.cs`, `StoragePathValidatorTests.cs`.
- **Untrusted media:** `MediaProbe.SafeInputArgs`, `ProbeArguments` & `CoverArtExtractor` (`-max_streams 8`, `-max_alloc 67108864`), 30 s probe, bounded stdout, `-t`/`-fs`, <=2 ch, 8-48 kHz, `VerifyAudioDurationAsync` - `MediaProbeTests.cs`.
- **Versions:** Queue Apply/Cut on submit. Replay from original and encode once.
- **Quotas:** Registered bytes incl. originals + reservations. Read-only preflight. `WriteNewFileAsync` reserves bytes/paths in slot (uploads before streaming), adjusts to `.dl/<guid>` size, registers and releases bytes atomically before notifying. Pin paths. Count transfers once globally. No scans. Disk free minus pending writes and `MinFreeDiskMegabytes` - `WorkspaceStorageTests.cs`.
- **Job lanes:** Heavy work runs only via `AudioJobScheduler.cs` (`Processing`, `Download`, unscoped `Peaks`); never nest `RunJobAsync` on same lane/workspace - `AudioJobSchedulerTests.cs`.
- **Rate limits:** `ActionRateLimiter.cs` (`AutoReplenishment = false`, timer-replenished) gates heavy actions and `POST /media/upload` - `ActionRateLimiterTests.cs`.
- **Requests:** Security headers first (CSP blocks inline styles). Safe GETs, antiforgery on POSTs, CIDR filter. Validate `WebSockets:AllowedOrigins` at startup. Run `WebSocketOriginMiddleware` after `UseWebSockets`.
- **Cookies:** Outside Dev always set `Secure` and `__Host-`/`__Secure-` (including `__Host-sc_af`). Guest `sc_ws` uses `ITimeLimitedDataProtector` (`GuestWorkspaceCookie.cs`).
- **Session revocation:** Logout clears local cookies even if saving the user cutoff fails. Check per request and every 2 min per circuit. Ignore cutoffs >5 min ahead (`SqliteSessionCutoffStore.cs`).
- **Healthcheck:** `GET /health` (`ExternalToolsHealthCheck`) is anonymous, short-circuited, HTTP 200 (`ok`/`degraded`), loopback-allowed, host-independent (`WebApplicationExtensions.cs`, `healthcheck.sh`).
- **Errors & logs:** UI shows `UserFacingException.Message` or correlation ID. Warning+ must omit raw keys, user IDs, paths and stderr (incl. exceptions). Use `LogRedaction`.
- **OAuth & YouTube:** Single `IYoutubeCatalog` (Data API; `yt-dlp` for `RD...` Mixes), download-only `IYoutubeDownloader`, immutable `YoutubeTrack`, `ExternalTools:BinaryFolder`. No user Bearer tokens in public calls/`YoutubeSearchCache.cs`; protect per user in `SqliteOAuthTokenStore.cs` (v2); verify subject/scope in `YoutubeConsentEvents.cs`.
- **Persistence & lock:** Eager forward-only SQLite migrations (`SqliteDatabase.cs`, v8); DP keys encrypt via `DataProtection:CertificatePath` (req non-Dev+Google); `StorageCleanupWorker.cs` holds `.instance.lock` for `WipeStorageAsync` and `RunMaintenanceAsync`.
- **Lifecycle & locks:** `WorkspaceManager` closes non-disposable `IUserWorkspace`. `OpenTab()` uses the circuit instance. Capacity lock before registry lock. Rename under registry lock, notify and delete outside both. Pages use `ViewModelPage<T>` (`ActivatorUtilities`, `BusyGate`/`RunAsync`).

## 5. Gotchas

- **Docker:** Read-only rootfs, `HOME=/tmp`, `/tmp` `64m,noexec,nosuid,nodev` (onedir `yt-dlp` in `/opt/yt-dlp`, `/usr/bin/tini`, no `curl`/`python3`). Keep `RequiresAspNetWebAssets=true`.
- **Cookies & proxy:** Dev omits `__Host-` (`SameAsRequest`). Non-Dev guest `X-Forwarded-For` without `ReverseProxy:Enabled` returns 403 unless `RejectUnconfiguredForwardedHeaders=false`.
- **Preview vs export:** Server is DSP ref (neutral passthrough, undithered 16-bit `Pcm16WaveWriter`, clamped `f32le` MP3 pipe, low-shelf `S=1`, 5 ms `LimiterSampleProvider`/`limiter-worklet.js`, splice limiter, OFF bypass, post-limiter vol). Gaps: `playbackRate`, WSOLA (~100 ms), Quality (honest MP3 bitrate), export-only crossfade.
- **AudioContext:** Suspends 1.5 s after pause/ended, resumes on play/gesture, closes only in `dispose()`, never routes into suspended ctx (`realtime-audio`/`cutter.interop.js`).
- **OAuth rejections:** `GoogleHandler`/`RemoteAuthenticationHandler` ignore `CreatingTicket` failures unless enforced via redirect + `HandleResponse()` in `TicketReceived` (`GoogleAuthEvents.cs`, `YoutubeConsentEvents.cs`).
- **Removed:** Canvas Visualizer, AudioExtractor/Waveform, `ExternalTools:YtDlpPath`/`FFmpegPath`. Config: `README.md`.

## 6. UI conventions

- Render dynamic boolean `aria-*` attributes via `Aria.Bool(value)` to emit literal `"true"` and `"false"`.
- Inline errors (`.inline-error` + `.input.is-invalid`); prominent toggles (**Live preview**, **Show versions**); `@key` on `@foreach` items, never only child roots.
- Local controls: sliders use `@onchange` + `data-format`/`data-value-for`/`data-live-key` (`app.js`, `realtime-audio.interop.js`); Cutter uses `data-cutter-action` + `OnRangeUpdated` (JS owns `#cutterWaveUnavailable` overlay and time badges); `AudioPlayerBar` delegates globally + `sc.volume`.
- DOM ownership: JS either owns a node completely (Razor renders a static literal without `@`) or mutates `firstChild.nodeValue` in place; never assign `textContent =` on a node containing a Razor expression.
- Version static assets via `Assets[...]` (no `asp-append-version`) + `MapStaticAssets`; dynamic JS via `$"./{Assets["js/..."]}"`; external images via `<img>`; root-absolute URLs only.

## 7. Commands

```powershell
# Build & tests (ffmpeg tests skip without ffmpeg)
dotnet build SoundChangerBlazorServer.slnx -c Release
dotnet test --project SoundChanger.Tests/SoundChanger.Tests.csproj
dotnet test --project SoundChanger.Tests/SoundChanger.Tests.csproj -- --explicit only

# Docker integration (hardened SUT via Testcontainers; explicit yt-dlp network smoke)
dotnet test --project SoundChanger.IntegrationTests/SoundChanger.IntegrationTests.csproj
dotnet test --project SoundChanger.IntegrationTests/SoundChanger.IntegrationTests.csproj -- --explicit only

# Local (http://localhost:5282) & Docker Compose (Prod 127.0.0.1:8080 / Dev)
dotnet run --project SoundChangerBlazorServer --launch-profile https  # https://localhost:7242
docker compose up --build
docker compose -f docker-compose.yml -f docker-compose.dev.yml up --build
```

## 8. Tests & CI

- Reuse `SoundChanger.Tests/Testing/` (`TestServiceContainer`, `GoogleSignInTestHarness`, fakes, builders, `SoundChangerWebAppFactory`); never touch `App_Data/Audio`.
- `ci-tests.yml`: NuGet Audit, Release build, unit/HTTP tests + JS worklet smoke + AI review tests, cached amd64 Docker build (`GIT_SHA`), Trivy `HIGH,CRITICAL` SARIF + blocking `CRITICAL` (`.trivyignore`), Testcontainers, TRX artifacts on failure; weekly fresh `--pull --no-cache` build + explicit perf/yt-dlp smoke (`weekly-amd64`) and native `ubuntu-24.04-arm` build (`weekly-arm64`).
- `ytdlp-release-check.yml`: weekly check comparing `Dockerfile` `YTDLP_VERSION` against latest `yt-dlp` release, opening/updating a GitHub issue with both SHA-256 digests.
- `ai_pr_review.py`: model from repo variable `AI_REVIEW_MODEL` (+ optional `AI_REVIEW_FALLBACK_MODELS`); rules = whole `AGENTS.md` from the base commit; fork PRs only via dispatch with `allow_fork`; Gemini failures never fail the check.

## 9. Where to look

- Auth, cookies, sessions, rate limits -> `SoundChangerBlazorServer/Security/`, `SoundChangerBlazorServer/Endpoints/`
- `WorkspaceLimits`, `WorkspaceCleanup`, `WorkspaceFolders`, `GuestTransfer`, jobs, options -> `SoundChanger.Core/Tenancy/`, `SoundChanger.Core/Jobs/`, `SoundChanger.Core/Options/`
- Audio DSP, probing, covers, peaks -> `SoundChanger.Core/Audio/`, `SoundChangerBlazorServer/Services/`
- Single-flight cache, YouTube, `yt-dlp`, OAuth, SQLite -> `SoundChanger.Infrastructure/{Caching,YouTube,OAuth,Persistence}/`
- UI, VMs, JS -> `SoundChangerBlazorServer/Pages/`, `Shared/`, `ViewModels/`, `wwwroot/js/`
- DI & pipeline -> `SoundChangerBlazorServer/DependencyInjection/`
- Docker & CI -> `SoundChangerBlazorServer/Dockerfile`, `docker-compose.yml`, `.github/workflows/`, `.github/scripts/`

## Agent skills

- Issue tracker (`[SC]` on Plane `DEV`; `.scratch/` lazy): `docs/agents/issue-tracker.md`
- Triage labels: `docs/agents/triage-labels.md`
- Domain docs (lazy; keep ADRs in tracker): `docs/agents/domain.md`
