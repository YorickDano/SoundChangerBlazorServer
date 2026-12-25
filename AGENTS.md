# AGENTS.md — SoundChangerBlazorServer

> **Update rule:** Update only when invariants, commands, project structure, or CI change. Keep implementation details in code and XML docs.

## 1. Product

Multi-user **.NET 11 Blazor Server** audio processor: Studio (`/`), Cutter (`/cutter`), YouTube Music (`/youtubemusic`).
Guests use signed cookie workspaces (`sc_ws`); optional Google Sign-In (`openid email profile`) adds YouTube OAuth (`youtube.readonly`).
All workspace audio is ephemeral (cleared on restart, idle/lifetime expiry, or storage pressure).
Persistent state: SQLite (`App_Data/youtube-cache.db`, v6: OAuth tokens, liked-track caches, session cutoffs) and Data Protection keys (`DataProtectionKeys/`).
Features & config reference: `README.md`.

## 2. Solution map

- `SoundChanger.Core.csproj` - framework-free audio domain, DSP, tenancy, scheduler.
- `SoundChanger.Infrastructure.csproj` - YouTube API, `yt-dlp` runner, Google OAuth, SQLite v6.
- `SoundChangerBlazorServer.csproj` - Blazor host, security middleware, Minimal APIs, VMs, UI, JS/CSS.
- `SoundChanger.Tests.csproj` - xUnit v3 unit, component, and HTTP tests.
- `SoundChanger.IntegrationTests.csproj` - Docker suite (Testcontainers, WireMock, `docker-compose.test.yml`).
- `HardenedPipelineProbe.csproj` - integration probe exe (`SoundChanger.IntegrationTests/Probe/`, not in `SoundChangerBlazorServer.sln`).

## 3. Layering rules

1. Keep `SoundChanger.Core` free of ASP.NET Core and `Microsoft.Extensions.*` packages.
2. Program to interfaces at I/O boundaries; inject single-implementation helpers directly.
3. No `IHttpContextAccessor` in components/VMs; identity flows `ClaimsPrincipal` -> `SessionRevalidatingAuthStateProvider` -> `CircuitUserContext` (HTTP uses `CurrentUserClaims`).
4. Components own markup and JS interop; state, validation, and logic live in `ViewModels/` and `Services/`.
5. Register DI, auth, options, and middleware only in `DependencyInjection/` (`ServiceCollectionExtensions.cs`, `WebApplicationExtensions.cs`); keep `Program.cs` minimal.

## 4. Invariants

- **Workspace isolation:** Workspace key only from claims (`CurrentUserClaims.cs`); tracks only in own workspace (`AudioService.cs`) - `CurrentUserClaimsTests.cs`.
- **Media serving:** Never mount `App_Data/Audio` via `UseStaticFiles`; serve `/media/*` via `IUserWorkspaceManager.ResolveFilePath` with `Cache-Control: private, no-store` on audio/peaks/errors (`MediaEndpoints.cs`) - `MultiUserEndpointsIntegrationTests.cs`.
- **Path safety:** Containment (`WorkspacePathGuard.cs`), sanitization (`AudioFileName.cs`), startup `Storage:AudioPath` validation (`StoragePathValidator.cs`) - `WorkspacePathGuardTests.cs`, `StoragePathValidatorTests.cs`.
- **Untrusted media:** FFmpeg/ffprobe use `MediaProbe.SafeInputArgs`/`ProbeArguments`, 30 s timeout, bounded stdout, `-t`/`-fs`, `<= 2` ch / `8-48 kHz` (WAV/AIFF capped in `AudioInput.cs`), `VerifyMp3DurationAsync` (`MediaProbe.cs`, `AudioUploadService.cs`) - `MediaProbeTests.cs`.
- **Writes & quotas:** Reserve bytes/paths before create, register in `AudioLibrary` before release (`WriteReservation.cs`, `WorkspaceStorage.cs`); `ReleaseBytes()` before `VerifyWithinQuota()` avoids double-counting finished files (partials overlap) - `WorkspaceStorageTests.cs`.
- **Job lanes:** Heavy work runs only via `AudioJobScheduler.cs` (`Processing`, `Download`, unscoped `Peaks`); never nest `RunJobAsync` on same lane/workspace - `AudioJobSchedulerTests.cs`.
- **Rate limits:** `ActionRateLimiter.cs` (`PartitionedRateLimiter`; `AutoReplenishment = false` is intentional, timer-replenished) gates heavy actions and `POST /media/upload` - `ActionRateLimiterTests.cs`.
- **Request & network guards:** Antiforgery on POSTs (`AuthEndpoints.cs`, `YoutubeOAuthEndpoints.cs`, `MediaEndpoints.cs`), side-effect-free GETs, WebSocket `Origin` guard (`WebApplicationExtensions.cs`), CIDR allowlist (`ClientNetworkFilterMiddleware.cs`) - `AuthEndpointsTests.cs`.
- **Cookies:** Outside Dev use `__Host-`/`__Secure-` + `Secure=Always`, except unprefixed `sc_af` (`SameAsRequest`, `ServiceCollectionExtensions.cs`); guest `sc_ws` uses `ITimeLimitedDataProtector` (`GuestWorkspaceCookie.cs`) - `WorkspaceIdentityMiddlewareTests.cs`.
- **Session revocation:** Logout writes per-user cutoff (`SqliteSessionCutoffStore.cs`) enforced per request and 2-min circuit revalidation (`SessionRevalidatingAuthStateProvider.cs`) - `SessionPolicyTests.cs`.
- **Healthcheck:** `GET /health` is anonymous, short-circuited, loopback-allowed under `Access:AllowedNetworks`, host-independent (`WebApplicationExtensions.cs`, `healthcheck.sh`) - `ContainerHealthAndStaticAssetsTests.cs`.
- **Errors & logs:** UI shows only `UserFacingException.Message` or correlation ID (`UiErrorFormatting.cs`); redact queries/filenames/emails via `LogRedaction.cs` - `StudioViewModelTests.cs`.
- **OAuth & YouTube:** Never pass user Bearer tokens to public calls or `YoutubeSearchCache.cs`; protect tokens per user in `SqliteOAuthTokenStore.cs` (v2, no cache); check subject/scope in `YoutubeConsentHandler.cs` - `SqliteOAuthTokenStoreTests.cs`, `YoutubeConsentHandlerTests.cs`.
- **Persistence & lock:** Forward-only SQLite migrations (`SqliteDatabase.cs`, v6); DP keys encrypt at rest only with `DataProtection:CertificatePath` (required outside Dev with Google sign-in); `StorageCleanupWorker.cs` holds `.instance.lock` (single instance) - `DataProtectionConfigurationTests.cs`.
- **Lifecycle & locks:** `IUserWorkspace` is not `IDisposable` (closed via `UserWorkspaceManager.cs`; O(1) key locks, global locks for eviction/scans); create `IDisposable` page VMs via `ActivatorUtilities.CreateInstance`, not `AddTransient` - `UserWorkspaceManagerTests.cs`, `DependencyInjectionSmokeTests.cs`.

## 5. Gotchas

- **Docker:** Read-only rootfs, `HOME=/tmp`, `/tmp` `64m,noexec,nosuid,nodev` (onedir `yt-dlp` in `/opt/yt-dlp`, `/usr/bin/tini`, no `curl`/`python3`). Keep `RequiresAspNetWebAssets=true` in `SoundChangerBlazorServer.csproj`.
- **Cookies & proxy:** Dev omits `__Host-` (`SameAsRequest`). Outside Dev, guest `X-Forwarded-For` without `ReverseProxy:Enabled` returns 403 unless `RejectUnconfiguredForwardedHeaders=false`.
- **Preview vs export:** Tempo uses `playbackRate` (`preservesPitch`), `soundtouch-worklet.js` shifts pitch only (~100 ms latency); live preview approximates export DSP (limiter, bass shelf, resampler differ). Cutter splice crossfade is export-only.
- **OAuth rejections:** `GoogleHandler`/`RemoteAuthenticationHandler` ignore `OnCreatingTicket` failures unless enforced via redirect + `HandleResponse()` in `OnTicketReceived` (`GoogleSignInHandler.cs`, `YoutubeConsentHandler.cs`).
- **Removed features:** Canvas Visualizer and AudioExtractor/Waveform pages were intentionally removed; do not re-add.
- **Configuration:** Full table in `README.md`.

## 6. UI conventions

- Inline errors near triggering controls (`.inline-error` + `.input.is-invalid`).
- Prominent workflow toggles (**Live preview**, **Show versions**).
- Place `@key` on the element/component inside `@foreach`, never only on a child root.
- Keep `asp-append-version="true"` on CSS/JS links in `_Host.cshtml` and `Error.cshtml`.
- Use `<img>` for external images, never `style="background-image: url(...)"`.
- Root-absolute URLs (`/media/...`); `PathBase` is not supported.

## 7. Commands

```powershell
# Build & tests (non-Perf skips benchmarks; ffmpeg-dependent tests skip without ffmpeg)
dotnet build SoundChangerBlazorServer.sln -c Release
dotnet test --project SoundChanger.Tests/SoundChanger.Tests.csproj -- --filter-not-trait Category=Perf
dotnet test --project SoundChanger.Tests/SoundChanger.Tests.csproj -- --filter-trait Category=Perf

# Docker integration tests
dotnet test --project SoundChanger.IntegrationTests/SoundChanger.IntegrationTests.csproj
docker compose -f docker-compose.test.yml up --build --abort-on-container-exit --exit-code-from test-runner
docker compose -f docker-compose.test.yml down -v --remove-orphans

# Run locally (default http: http://localhost:5282)
dotnet run --project SoundChangerBlazorServer --launch-profile https  # https://localhost:7242

# Docker Compose (Prod 127.0.0.1:8080 / Dev override)
docker compose up --build
docker compose -f docker-compose.yml -f docker-compose.dev.yml up --build
```

## 8. Tests & CI

- Reuse `SoundChanger.Tests/Testing/` (`TestServiceContainer`, `*TestHarness`, fakes, builders, `SoundChangerWebAppFactory`); never touch `App_Data/Audio`.
- `ci-tests.yml`: vulnerable NuGet check, Release build, non-Perf tests, multi-arch `docker buildx`, hardening checks, Trivy `CRITICAL`, Testcontainers, `docker-compose.test.yml`.
- `ai-pr-review.yml` / `ai_pr_review.py` loads `AGENTS.md` up to `10_000` chars - keep `<= 10,000` chars.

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
