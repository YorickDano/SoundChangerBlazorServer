# AGENTS.md — SoundChangerBlazorServer

> **Update rule:** Update only when invariants, commands, project structure, or CI change. Keep implementation details in code and XML docs.

## 1. Product

Multi-user **.NET 11 Blazor Server** audio processor: Studio (`/`), Cutter (`/cutter`), YouTube Music (`/youtubemusic`).
Guests use signed cookie workspaces (`sc_ws`); optional Google Sign-In (`openid email profile`) adds YouTube OAuth (`youtube.readonly`).
Workspace audio is ephemeral (cleared on restart, idle/lifetime expiry, or pressure); SQLite (`App_Data/youtube-cache.db`, v8) and `DataProtectionKeys/` persist account state (likes in VM memory only).
Features & config: `README.md`.

## 2. Solution map

- `SoundChanger.Core.csproj` - audio domain, DSP, tenancy, scheduler (framework-free).
- `SoundChanger.Infrastructure.csproj` - YouTube API, `yt-dlp`, OAuth, SQLite v8.
- `SoundChangerBlazorServer.csproj` - Blazor host, security, APIs, VMs, UI, JS/CSS.
- `SoundChanger.Tests.csproj` - xUnit v3 unit, component, HTTP tests.
- `SoundChanger.IntegrationTests.csproj` - Docker suite (Testcontainers, WireMock, `docker-compose.test.yml`).
- `HardenedPipelineProbe.csproj` - probe (`SoundChanger.IntegrationTests/Probe/`, outside `.sln`).

## 3. Layering rules

1. Keep `SoundChanger.Core` free of ASP.NET Core and `Microsoft.Extensions.*` packages.
2. Program to interfaces at I/O boundaries; inject single-implementation helpers directly.
3. No `IHttpContextAccessor` in components/VMs; identity flows `ClaimsPrincipal` -> `SessionRevalidatingAuthStateProvider` -> `CircuitUserContext` (HTTP uses `CurrentUserClaims`).
4. Components own markup and JS interop; state, validation, and logic live in `ViewModels/` and `Services/`.
5. Register DI, auth, options, and middleware only in `DependencyInjection/` (`ServiceCollectionExtensions.cs`, `WebApplicationExtensions.cs`); keep `Program.cs` minimal.

## 4. Invariants

- **Workspace isolation:** Workspace key only from claims (`CurrentUserClaims.cs`); tracks only in own workspace (`AudioService.cs`) - `CurrentUserClaimsTests.cs`.
- **Media serving:** Never expose `App_Data/Audio` statically; `/media/*` uses `IUserWorkspaceManager.ResolveFilePath` (`private, no-cache` + ETag/`304`, `private, no-store` on errors; logout sends `Clear-Site-Data: "cache"`) (`MediaEndpoints.cs`, `AuthEndpoints.cs`) - `MultiUserEndpointsIntegrationTests.cs`.
- **Static assets:** `MapStaticAssets().ShortCircuit()` runs before auth/workspace middleware (`WebApplicationExtensions.cs`) - `StaticAssetsIntegrationTests.cs`.
- **Path safety:** Containment (`WorkspacePathGuard.cs`), sanitization (`AudioFileName.cs`), startup `Storage:AudioPath` validation (`StoragePathValidator.cs`) - `WorkspacePathGuardTests.cs`, `StoragePathValidatorTests.cs`.
- **Untrusted media:** FFmpeg/ffprobe use `MediaProbe.SafeInputArgs`/`ProbeArguments`, 30 s timeout, bounded stdout, `-t`/`-fs`, `<= 2` ch / `8-48 kHz` (WAV/AIFF in `AudioInput.cs`), `VerifyMp3DurationAsync` (`MediaProbe.cs`, `AudioUploadService.cs`) - `MediaProbeTests.cs`.
- **Writes & quotas:** Reserve bytes/paths before create, register in `AudioLibrary` before release (`WriteReservation.cs`, `WorkspaceStorage.cs`); `ReleaseBytes()` before `VerifyWithinQuota()` prevents finished-file double-count - `WorkspaceStorageTests.cs`.
- **Job lanes:** Heavy work runs only via `AudioJobScheduler.cs` (`Processing`, `Download`, unscoped `Peaks`); never nest `RunJobAsync` on same lane/workspace - `AudioJobSchedulerTests.cs`.
- **Rate limits:** `ActionRateLimiter.cs` (`AutoReplenishment = false`, timer-replenished) gates heavy actions and `POST /media/upload` - `ActionRateLimiterTests.cs`.
- **Request & network guards:** Antiforgery on POSTs (`AuthEndpoints.cs`, `YoutubeOAuthEndpoints.cs`, `MediaEndpoints.cs`), safe GETs, WebSocket `Origin` guard (`WebApplicationExtensions.cs`), CIDR allowlist (`ClientNetworkFilterMiddleware.cs`) - `AuthEndpointsTests.cs`.
- **Cookies:** Outside Dev use `__Host-`/`__Secure-` + `Secure=Always`, except `sc_af` (`SameAsRequest`, `ServiceCollectionExtensions.cs`); guest `sc_ws` uses `ITimeLimitedDataProtector` (`GuestWorkspaceCookie.cs`) - `WorkspaceIdentityMiddlewareTests.cs`.
- **Session revocation:** Logout writes per-user cutoff (`SqliteSessionCutoffStore.cs`) enforced per request and 2-min circuit check (`SessionRevalidatingAuthStateProvider.cs`) - `SessionPolicyTests.cs`.
- **Healthcheck:** `GET /health` is anonymous, short-circuited, loopback-allowed (`Access:AllowedNetworks`), host-independent (`WebApplicationExtensions.cs`, `healthcheck.sh`) - `ContainerHealthAndStaticAssetsTests.cs`.
- **Errors & logs:** UI shows `UserFacingException.Message` or correlation ID (`UiErrorFormatting.cs`); redact via `LogRedaction.cs` - `StudioViewModelTests.cs`.
- **OAuth & YouTube:** Never pass user Bearer tokens to public calls/`YoutubeSearchCache.cs`; protect per user in `SqliteOAuthTokenStore.cs` (v2); verify subject/scope in `YoutubeConsentHandler.cs` - `SqliteOAuthTokenStoreTests.cs`.
- **Persistence & lock:** Eager forward-only SQLite migrations (`SqliteDatabase.cs`, v8, `SqliteDatabaseInitializer.cs`); DP keys encrypt via `DataProtection:CertificatePath` (req outside Dev+Google); `StorageCleanupWorker.cs` holds `.instance.lock` - `SqliteDatabaseTests.cs`, `DataProtectionConfigurationTests.cs`.
- **Lifecycle & locks:** `IUserWorkspace` is not `IDisposable` (closed via `UserWorkspaceManager.cs`; O(1) key locks, global locks for eviction/scans); create `IDisposable` VMs via `ActivatorUtilities.CreateInstance`, not `AddTransient` - `UserWorkspaceManagerTests.cs`.

## 5. Gotchas

- **Docker:** Read-only rootfs, `HOME=/tmp`, `/tmp` `64m,noexec,nosuid,nodev` (onedir `yt-dlp` in `/opt/yt-dlp`, `/usr/bin/tini`, no `curl`/`python3`). Keep `RequiresAspNetWebAssets=true` in `SoundChangerBlazorServer.csproj`.
- **Cookies & proxy:** Dev omits `__Host-` (`SameAsRequest`). Outside Dev, guest `X-Forwarded-For` without `ReverseProxy:Enabled` returns 403 unless `RejectUnconfiguredForwardedHeaders=false`.
- **Preview vs export:** Server is DSP ref (neutral passthrough, `Pcm16WaveWriter`, low-shelf `S=1`, 5 ms `LimiterSampleProvider`/`limiter-worklet.js`, splice limiter, OFF bypass, post-limiter vol). Gaps: `playbackRate`, WSOLA (~100 ms), Quality, export-only crossfade.
- **AudioContext:** Suspends 1.5 s after pause/ended, resumes on play/gesture, closes only in `dispose()`, never routes playing audio into suspended ctx (`realtime-audio`/`cutter.interop.js`).
- **OAuth rejections:** `GoogleHandler`/`RemoteAuthenticationHandler` ignore `OnCreatingTicket` failures unless enforced via redirect + `HandleResponse()` in `OnTicketReceived` (`GoogleSignInHandler.cs`, `YoutubeConsentHandler.cs`).
- **Removed:** Canvas Visualizer and AudioExtractor/Waveform; do not re-add. Config: `README.md`.

## 6. UI conventions

- Inline errors (`.inline-error` + `.input.is-invalid`); prominent toggles (**Live preview**, **Show versions**); `@key` on `@foreach` items, never only child roots.
- Local controls: sliders use `@onchange` + `data-format`/`data-value-for`/`data-live-key` (`app.js`, `realtime-audio.interop.js`); Cutter uses `data-cutter-action` + `OnRangeUpdated`; `AudioPlayerBar` delegates globally + `sc.volume` (no interop). Mutate Blazor text via `firstChild.nodeValue`, never `textContent`.
- Keep `asp-append-version="true"` (`_Host.cshtml`/`Error.cshtml`) + `MapStaticAssets`; dynamic JS via `$"./{Assets["js/..."]}"`; external images via `<img>`; root-absolute URLs only.

## 7. Commands

```powershell
# Build & tests (ffmpeg tests skip without ffmpeg)
dotnet build SoundChangerBlazorServer.sln -c Release
dotnet test --project SoundChanger.Tests/SoundChanger.Tests.csproj -- --filter-not-trait Category=Perf
dotnet test --project SoundChanger.Tests/SoundChanger.Tests.csproj -- --filter-trait Category=Perf

# Docker integration
dotnet test --project SoundChanger.IntegrationTests/SoundChanger.IntegrationTests.csproj
docker compose -f docker-compose.test.yml up --build --abort-on-container-exit --exit-code-from test-runner
docker compose -f docker-compose.test.yml down -v --remove-orphans

# Local (http://localhost:5282) & Docker Compose (Prod 127.0.0.1:8080 / Dev)
dotnet run --project SoundChangerBlazorServer --launch-profile https  # https://localhost:7242
docker compose up --build
docker compose -f docker-compose.yml -f docker-compose.dev.yml up --build
```

## 8. Tests & CI

- Reuse `SoundChanger.Tests/Testing/` (`TestServiceContainer`, `*TestHarness`, fakes, builders, `SoundChangerWebAppFactory`); never touch `App_Data/Audio`.
- `ci-tests.yml`: NuGet vulns, Release build, non-Perf tests, multi-arch `docker buildx`, hardening, Trivy `CRITICAL`, Testcontainers, `docker-compose.test.yml`.
- `ai_pr_review.py` reads first `10_000` chars of `AGENTS.md` - keep `<= 10,000`.

## 9. Where to look

- Auth, cookies, sessions, rate limits -> `SoundChangerBlazorServer/Security/`, `SoundChangerBlazorServer/Endpoints/`
- Workspaces, quotas, jobs, options -> `SoundChanger.Core/Tenancy/`, `SoundChanger.Core/Jobs/`, `SoundChanger.Core/Options/`
- Audio DSP, probing, covers, peaks -> `SoundChanger.Core/Audio/`, `SoundChangerBlazorServer/Services/`
- YouTube, `yt-dlp`, OAuth, SQLite -> `SoundChanger.Infrastructure/YouTube/`, `SoundChanger.Infrastructure/OAuth/`, `SoundChanger.Infrastructure/Persistence/`
- UI, VMs, JS -> `SoundChangerBlazorServer/Pages/`, `Shared/`, `ViewModels/`, `wwwroot/js/`
- DI & pipeline -> `SoundChangerBlazorServer/DependencyInjection/`
- Docker & CI -> `SoundChangerBlazorServer/Dockerfile`, `docker-compose.yml`, `.github/workflows/`, `.github/scripts/`

## Agent skills

- Issue tracker (`[SC]` on Plane `DEV`; `.scratch/` lazy): `docs/agents/issue-tracker.md`
- Triage labels: `docs/agents/triage-labels.md`
- Domain docs (glossary/ADRs lazy; keep ADRs in tracker): `docs/agents/domain.md`
