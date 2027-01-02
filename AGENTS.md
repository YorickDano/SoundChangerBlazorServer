# AGENTS.md — SoundChangerBlazorServer

> Update only when invariants, commands, structure, or CI change; keep details in code/XML docs.

## 1. Product

**.NET 11 Blazor Web App** (Interactive Server, no prerender): Studio (`/`), Cutter (`/cutter`), YouTube Music (`/youtubemusic`).
Guests use signed `sc_ws`. Google Sign-In (`openid email profile`) enables YouTube OAuth (`youtube.readonly`).
Audio expires on restart, idle/lifetime or pressure. SQLite (`App_Data/youtube-cache.db`, v8) and `DataProtectionKeys/` persist account state (likes in VM memory only).
See `README.md`.

## 2. Solution map

- `SoundChanger.Core` — audio, DSP, tenancy, jobs.
- `SoundChanger.Infrastructure` — YouTube API, yt-dlp, OAuth, SQLite.
- `SoundChangerBlazorServer` — host, security, endpoints, VMs, UI, JS/CSS.
- `SoundChanger.Tests` — xUnit v3 unit, component, HTTP.
- `SoundChanger.IntegrationTests` — hardened Docker SUT via Testcontainers. `Probe/HardenedPipelineProbe.csproj` outside solution.

## 3. Layering rules

1. Keep `SoundChanger.Core` free of ASP.NET Core; `Microsoft.Extensions.*.Abstractions` only.
2. Program to interfaces at I/O boundaries; inject single-implementation helpers directly.
3. No `IHttpContextAccessor` in components/VMs; identity flows `ClaimsPrincipal` -> `SessionRevalidatingAuthStateProvider` -> `CircuitUserContext` (HTTP uses `CurrentUserClaims`).
4. Components own markup and JS interop. State, validation and logic in `ViewModels/` and `Services/`.
5. Register DI, auth, options and middleware only in `DependencyInjection/`. Keep `Program.cs` minimal.

## 4. Invariants

- **Cutter:** Server chooses ~200 peaks/s (3200–131072 bytes). Cache 16 MiB, entries in KiB, key includes `BucketCount` (0 = auto). Zoom stops at 1 peak/bar or 1 s.
- **Workspace isolation:** Workspace key only from claims (`CurrentUserClaims.cs`); tracks only in own workspace (`AudioService.cs`).
- **Media serving:** Never serve `App_Data/Audio` statically; `/media/*` uses `IUserWorkspaceManager.ResolveFilePath` (`private, no-cache` + ETag/`304`, `private, no-store` on errors; logout `Clear-Site-Data: "cache"`) (`MediaEndpoints.cs`, `AuthEndpoints.cs`).
- **Assets:** `MapStaticAssets().ShortCircuit()` before auth/workspace middleware.
- **Hosting:** static SSR `App.razor` + `AppRoutes.razor` (`MapRazorComponents<App>().AddInteractiveServerRenderMode().WithStaticAssets()`, `UseAntiforgery()` required, `ContentSecurityFrameAncestorsPolicy = null`). Interactive pages run with `prerender: false` and pass antiforgery `App.razor -> AppRoutes -> CircuitAntiforgeryToken`. Status pages (`AuthDenied`, `AuthError`, `Error`, `NotFound`) use `StatusPageLayout` + `[ExcludeFromInteractiveRouting]` (no circuit, no `blazor.web.js`).
- **Paths:** `WorkspacePathGuard` containment, `AudioFileName` sanitization, startup `Storage:AudioPath` validation.
- **Untrusted media:** `MediaProbe.SafeInputArgs`, `ProbeArguments` & `CoverArtExtractor` (`-max_streams 8`, `-max_alloc 67108864`), 30 s probe, bounded stdout, `-t`/`-fs`, <=2 ch, 8-48 kHz, `VerifyAudioDurationAsync`.
- **Versions:** Queue Apply/Cut on submit. Replay from original and encode once. M4A target ≤256 kbps, label by file average.
- **Quotas:** Registered bytes incl. originals + reservations. Read-only preflight. `WriteNewFileAsync` reserves bytes/paths in slot (uploads before streaming), adjusts to `.dl/<guid>` size, registers and releases bytes atomically before notifying. Pin paths. Count transfers once globally. No scans. Disk free minus pending writes and `MinFreeDiskMegabytes`.
- **Job lanes:** Heavy work runs only via `AudioJobScheduler.cs` (`Processing`, `Download`, unscoped `Peaks`); never nest `RunJobAsync` on same lane/workspace. Queued jobs retry capacity after 2/5/10 s, forced moves report cancellations.
- **Rate limits:** `ActionRateLimiter.cs` (`AutoReplenishment = false`, timer-replenished) gates heavy actions and `POST /media/upload`.
- **Requests:** Security headers first (CSP blocks inline styles). Safe GETs, antiforgery on POSTs, CIDR filter. Validate `WebSockets:AllowedOrigins` at startup. Run `WebSocketOriginMiddleware` after `UseWebSockets`.
- **Cookies:** Outside Dev always set `Secure` and `__Host-`/`__Secure-` (including `__Host-sc_af`). Guest `sc_ws` uses `ITimeLimitedDataProtector` (`GuestWorkspaceCookie.cs`).
- **Session revocation:** Logout clears local cookies even if saving the user cutoff fails. Check per request and every 2 min per circuit. Ignore cutoffs >5 min ahead (`SqliteSessionCutoffStore.cs`).
- **Healthcheck:** `GET /health` (`ExternalToolsHealthCheck`) is anonymous, short-circuited, HTTP 200 (`ok`/`degraded`), loopback-allowed, host-independent.
- **Errors & logs:** UI shows `UserFacingException.Message` or correlation ID. Warning+ must omit raw keys, user IDs, paths and stderr (incl. exceptions). Use `LogRedaction`.
- **OAuth & YouTube:** Single `IYoutubeCatalog` (Data API; `yt-dlp` for `RD...` Mixes), download-only `IYoutubeDownloader`, immutable `YoutubeTrack`, `ExternalTools:BinaryFolder`. No user Bearer tokens in public calls/`YoutubeSearchCache.cs`; protect per user in `SqliteOAuthTokenStore.cs` (v2); verify subject/scope in `YoutubeConsentEvents.cs`.
- **Persistence & lock:** Eager forward-only SQLite migrations (`SqliteDatabase.cs`, v8); DP keys encrypt via `DataProtection:CertificatePath` (req non-Dev+Google); `StorageCleanupWorker.cs` holds `.instance.lock` for `WipeStorageAsync` and `RunMaintenanceAsync`.
- **Lifecycle & locks:** `WorkspaceManager` closes non-disposable `IUserWorkspace`. `OpenTab()` uses the circuit instance. Capacity lock before registry lock. Rename under registry lock, notify and delete outside both. Pages use `ViewModelPage<T>` (`ActivatorUtilities`, `BusyGate`/`RunAsync`).

## 5. Gotchas

- Disconnect revokes the whole Google grant including sign-in scopes. The local auth cookie survives.
- Accepted login-CSRF risk on GET `/auth/google/login` triggers sign-in to the visitor’s own account. `RequireSignIn` can challenge on any page.
- **Docker:** Read-only rootfs, `HOME=/tmp`, `/tmp` `64m,noexec,nosuid,nodev` (onedir `yt-dlp` in `/opt/yt-dlp`, `/usr/bin/tini`, no `curl`/`python3`). Keep `RequiresAspNetWebAssets=true`.
- **Cookies & proxy:** Dev omits `__Host-` (`SameAsRequest`). Non-Dev guest `X-Forwarded-For` without `ReverseProxy:Enabled` returns 403 unless `RejectUnconfiguredForwardedHeaders=false`.
- **Preview vs export:** Server is DSP ref (neutral passthrough, undithered 16-bit `Pcm16WaveWriter`, clamped `f32le` MP3 pipe, low-shelf `S=1`, 5 ms `LimiterSampleProvider`/`limiter-worklet.js`, splice limiter, OFF bypass, post-limiter vol). Gaps: `playbackRate`, WSOLA (~100 ms), Quality (honest MP3 bitrate), export-only crossfade & -14 LUFS loudnorm.
- **AudioContext:** Suspends 1.5 s after pause/ended, resumes on play/gesture, closes only in `dispose()`, never routes into suspended ctx (`realtime-audio`/`cutter.interop.js`).
- **OAuth:** Enforce `CreatingTicket` failures via redirect + `HandleResponse()` in `TicketReceived` for both Google handlers.
- **Removed:** Visualizer, AudioExtractor/Waveform, `ExternalTools:YtDlpPath`/`FFmpegPath`.

## 6. UI conventions

- Use `Aria.Bool(value)` for dynamic `aria-*` booleans.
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
- `ci-tests.yml` runs NuGet Audit, Release build, tests (incl. worklet & AI review), cached amd64 Docker build (`GIT_SHA`), Trivy HIGH/CRITICAL SARIF (CRITICAL blocks, `.trivyignore`), Testcontainers, failure TRX. Weekly fresh amd64 build + explicit perf/yt-dlp smoke and native arm64 build.
- `ytdlp-release-check.yml` checks `YTDLP_VERSION` weekly, opens/updates an issue with both SHA-256 digests.
- `ai_pr_review.py` uses `AI_REVIEW_MODEL` (+ optional `AI_REVIEW_FALLBACK_MODELS`) and base commit AGENTS.md. Forks require dispatch with `allow_fork`. Gemini failures never fail CI.

## Agent skills

- Issue tracker (`[SC]` on Plane `DEV`; `.scratch/` lazy): `docs/agents/issue-tracker.md`
- Triage labels: `docs/agents/triage-labels.md`
- Domain docs (lazy; keep ADRs in tracker): `docs/agents/domain.md`
