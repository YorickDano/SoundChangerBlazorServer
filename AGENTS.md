# AGENTS.md — SoundChangerBlazorServer

> **Living document rule for agents:** Keep this file accurate and up to date whenever you add, remove, or change features, routes, services, JS interop, architecture, dependencies, or conventions. Future sessions rely on this file as the source of truth to avoid re-scanning the repository.

---

## 1. Project Overview

**SoundChangerBlazorServer** is a local, single-user web application built with **.NET 10 Blazor Server** for processing and modifying audio tracks.

### What it does
- **Upload or fetch audio:** Upload local audio files (MP3/WAV directly, other audio formats converted via FFmpeg) or search/load tracks and playlists from YouTube (`yt-dlp` + YouTube Data API v3).
- **Real-time live modification in Studio:** Adjust **Tempo** (`0.1x–2.0x`), **Pitch** (`0.1x–2.0x`, live worklet clamped to `0.25x–2.0x`), **Volume** (`0–10`), and **Bass boost** (`-10 dB` to `+10 dB`) and hear changes live during playback via Web Audio API + SoundTouch AudioWorklet, with a prominent **Live preview On/Off** switch for instant A/B comparison.
- **Offline export & version history:** Apply the exact same DSP settings (plus output **Quality** sample-rate scaling, **MP3/WAV** format, and MP3 bitrate `128–320 kbps`) locally using SoundTouch.Net + NAudio + FFmpeg, keeping a session version history with one-click switching, revert, and deletion.
- **Audio Cutter:** Trim a segment (`KeepSelection`) or remove a middle section and stitch the edges (`RemoveSelection`) on a unified interactive HiDPI waveform timeline bar, with zoom/minimap, live fade-in/fade-out and splice-skip auditioning, raised-cosine fades, equal-power splice crossfade, MP3/WAV export, chained re-cutting, download, and delete.
- **YouTube Music browser:** Connect a Google account (read-only OAuth 2.0) to browse liked music videos (category `"10"`), personalized artist recommendation shelves, and full YouTube Music search, backed by a local SQLite cache.

### Intentional scope boundaries
- **Single-user/local design:** The audio library (`AudioService`) and OAuth tokens (`TokenStorageService`) live in process memory as shared singletons across circuits. The workspace folder `App_Data/Audio` is cleared on startup by `ClearService`.
- **Intentionally removed features:** The old canvas **Visualizer** (`/visualizer/{id}`) and **Waveform / AudioExtractor** (`/AudioExtractor`, `/waveform`) pages and all their services/JS/CSS/tests were deliberately removed. Do not re-add them unless requested.

---

## 2. Solution Architecture & Layering Rules

```text
SoundChangerBlazorServer.sln
├── SoundChanger.Core/            Pure domain & DSP (NO ASP.NET Core / Microsoft.Extensions deps)
├── SoundChanger.Infrastructure/  YouTube API, yt-dlp, Google OAuth HTTP/DataProtection, SQLite cache
├── SoundChangerBlazorServer/     Blazor Server host, thin Razor pages, ViewModels, JS interop, CSS
└── SoundChanger.Tests/           xUnit tests covering Core, Infrastructure, and Blazor ViewModels
```

### Layering rules
1. **`SoundChanger.Core` stays framework-free:** Keep domain models, DSP providers, `AudioService`, `OAuthStateService`, `GoogleAuthorizationUrlBuilder`, filename/ID utilities, and service interfaces (`IAudioService`, `IYoutubeDownloader`, `IYoutubeMusicService`, `IGoogleTokenService`, `ITokenProvider`, `ITokenStorageService`, `IYoutubeTracksStore`, `INextPageTokenService`, `IOAuthService`) free of ASP.NET Core and `Microsoft.Extensions.*` packages.
2. **Program to Core interfaces:** ViewModels and web services depend on Core interfaces (`IAudioService`, `IYoutubeMusicService`, `IYoutubeDownloader`, etc.), never concrete Infrastructure types.
3. **Thin `.razor` components:** Pages and shared components own only markup, bindings, and minimal Blazor lifecycle hooks for JS interop. All state, validation, and orchestration live in `ViewModels/` and `Services/`.
4. **Centralized DI:** All service, HttpClient, DataProtection, and options registrations live in `SoundChangerBlazorServer/DependencyInjection/ServiceCollectionExtensions.cs` (called from `Program.cs`).

---

## 3. Technology Stack & Rationale

| Technology | Role | Why it is used |
| :--- | :--- | :--- |
| **.NET 10 / Blazor Server** | Web UI & server runtime | Keeps file I/O, FFmpeg, yt-dlp, and NAudio local on the host without exposing REST APIs or shipping heavy WASM binaries. |
| **NAudio 3.3.0** | Float PCM sample pipeline | Clean `ISampleProvider` composition for volume, resampling (`WdlResamplingSampleProvider`), low-shelf EQ (`BiQuadFilter`), clamping, and 16-bit WAV writing. |
| **SoundTouch.Net 2.3.2** | Offline independent tempo & pitch | Industry-standard WSOLA time-stretching/pitch-shifting. Uses a custom `SoundTouchSampleProvider` adapter because the official NAudio support package targets NAudio 1.x (binary-incompatible with NAudio 3.x). |
| **Web Audio API + `soundtouch-worklet.js`** | Real-time browser preview | Enables zero-wait live preview of Tempo (`playbackRate` with `preservesPitch`), Pitch (`AudioWorkletNode`), Bass (`BiquadFilterNode` lowshelf 100 Hz), and Volume (`GainNode` + `DynamicsCompressorNode` soft limiter) directly on the Studio `<audio>` element. |
| **FFMpegCore 6.0.0 (FFmpeg + FFProbe)** | MP3 encoding, cutting, cross-platform decode/probe | NAudio relies on Windows Media Foundation for MP3 decoding. On Linux/macOS, `AudioInput` decodes non-WAV/AIFF via FFmpeg, and `AudioProcessor.GetDuration` uses fast `FFProbe.Analyse` metadata probing to avoid full-file decodes. Uses v6 `FFMpegResult.Success` and `WithStartTime(...)`. |
| **YoutubeDLSharp + `yt-dlp`** | Downloading YouTube audio & playlist entries | Reliable extraction of YouTube audio streams and playlist metadata without needing a YouTube API key for pasted playlist URLs. |
| **Google.Apis.YouTube.v3** | YouTube search, video metadata, liked tracks | Official Data API client for search, video details enrichment, and OAuth-authenticated liked music videos. |
| **Microsoft.Data.Sqlite 11.0.0** | Liked-track cache (`App_Data/youtube-cache.db`) | Embedded, transactional, WAL-mode persistence with `PRAGMA user_version` migrations (currently v3) and no external DB server or ORM overhead. |
| **ASP.NET Core Data Protection** | Encrypting OAuth refresh tokens | Protects stored Google refresh tokens with keys persisted to `DataProtectionKeys/`. |
| **Custom CSS (`wwwroot/css/main.css`)** | Design system & responsive layout | Self-contained Misty Sumi-e Ink Noir dark theme (monochrome diffused ink-wash, circular/capsule geometry, rare crimson hanko red `#d62828` accent, full-color track covers) without Bootstrap (Bootstrap assets were removed). |
| **xUnit v3 (`xunit.v3 4.0.4`)** | Automated testing | Fast standalone executable unit test suite (`<OutputType>Exe</OutputType>`, `Microsoft.Testing.Platform` configured in `global.json`) covering DSP, audio library concurrency, OAuth, SQLite migrations, and all Blazor ViewModels. |

---

## 4. How Core Workflows Work (Key Files & Invariants)

### A. Studio & Real-Time Live Preview (`/`, `/{id:length(11)}`, `/home`)
- **Files:** `Pages/Index.razor`, `ViewModels/HomeViewModel.cs`, `Shared/AudioPlayer.razor`, `Shared/CustomAudioPlayer.razor`, `ViewModels/AudioPlayerViewModel.cs`, `wwwroot/js/audio-player.interop.js`, `wwwroot/js/realtime-audio.interop.js`, `wwwroot/js/soundtouch-worklet.js`, `wwwroot/js/app.js`.
- **Flow:**
  1. Loading a track (upload via `AudioUploadService`, YouTube search/load, `/youtubemusic` click routing to `/{videoId}`, or opening a version) updates `IAudioService` and sets `HomeViewModel.PendingScrollToEditor = true`.
  2. `Index.razor` calls `ViewModel.ConsumePendingScrollToEditor()` in `OnAfterRenderAsync` and invokes `window.scrollToElement("edit-section")` so the page smoothly scrolls to Step 02.
  3. All playback controls across Studio (sticky dock & Version History) and Cutter ("Your cuts") use the reusable `CustomAudioPlayer.razor` component (backed by `wwwroot/js/audio-player.interop.js`) styled in the Sumi-e Ink Noir theme with custom play/pause, scrubbable timeline, hover time preview, volume slider, keyboard seeking, and mutual-exclusion playback across `<audio>` elements.
  4. `AudioPlayer.razor` renders `CustomAudioPlayer` with `AudioElementId="audioPlayer"`, attaches `window.realtimeAudio` to `#audioPlayer` once (safe against `createMediaElementSource` re-attachment errors), syncs `(Enabled, Tempo, Pitch, Volume, Bass)` on parameter/slider changes using smooth `setTargetAtTime` ramps, and detaches on `DisposeAsync`.
  5. Clicking **Apply changes** calls `AudioService.ChangeSound(Settings)` -> `AudioProcessor.ProcessAsync` (`SoundTouchSampleProvider` -> `BassBoostSampleProvider` -> `VolumeSampleProvider` -> optional `WdlResamplingSampleProvider` -> `ClampingSampleProvider` -> WAV / optional FFmpeg MP3). On success, `HomeViewModel` calls `Settings.ResetEffects()` so live preview returns to neutral and never double-processes the newly baked track.
- **Invariants:**
  - `HomeViewModel` guards `UploadAsync`, `SearchYoutubeAsync`, `ModifyVideoAsync`, and `ChangeSoundAsync` with `if (IsLoading) return;`.
  - Errors are **contextual** (`UploadError`, `YoutubeSearchError`, `EffectsError`, `LibraryError`) and render inline right next to the relevant control/section — never as a global top-of-page banner.

### B. Audio Library & Static Files
- **Files:** `SoundChanger.Core/Services/AudioService.cs`, `SoundChangerBlazorServer/Services/AudioUploadService.cs`, `SoundChangerBlazorServer/Services/ClearService.cs`, `SoundChangerBlazorServer/Program.cs`.
- **Invariants:**
  - Files live in `App_Data/Audio` and are served at `/` via `PhysicalFileProvider` with an explicit `.mp3` / `.wav` whitelist (`ServeUnknownFileTypes = false`).
  - `AudioService` uses monotonic IDs (`++_nextId`) so IDs are never reused after deletion.
  - File size & duration probing happen **outside** `_gate` to avoid blocking concurrent operations.
  - Concurrent YouTube downloads (`_inFlightDownloads`) and MP3 conversions (`_inFlightConversions`) are deduplicated with `Lazy<Task<...>>` and cleaned up using `TryRemove(KeyValuePair.Create(...))`. Orphaned MP3s whose source was deleted mid-conversion are deleted rather than leaked in `_convertedMp3Cache`.
  - `AudioFileName.Sanitize` caches forbidden chars in `SearchValues<char>` and prefixes Windows reserved device names (`CON`, `NUL`, `COM1`–`COM9`, `LPT1`–`LPT9`).

### C. Cutter (`/cutter`)
- **Files:** `Pages/Cutter.razor`, `ViewModels/CutterViewModel.cs`, `Services/CutterService.cs`, `wwwroot/js/cutter.interop.js`, `SoundChanger.Core/Audio/AudioCutSampleProvider.cs`, `SoundChanger.Core/Models/AudioCutMode.cs`, `SoundChanger.Core/Models/AudioCutSettings.cs`.
- **Invariants:**
  - `AudioCutSampleProvider` performs sample-accurate streaming cuts for both `KeepSelection` (trim) and `RemoveSelection` (cut-out + stitch), with raised-cosine fade-in/fade-out and equal-power splice crossfade, wrapped by `ClampingSampleProvider` and `CancellableSampleProvider` in `AudioProcessor.CutAsync`.
  - `CutterService.LoadAsync` copies the current `AudioFile` into a snapshot (never mutating shared `AudioService` instances), skips re-probing duration when already known, and guards `DeleteCutAsync` against paths outside `AudioStorageOptions.RootPath` while offloading disk I/O via `Task.Run`.
  - `Cutter.razor` initializes `cutterInterop.init` in `OnAfterRenderAsync` whenever `!_jsInitialized && !_jsInitializing && ViewModel.IsReady` (handles async `OnInitializedAsync` yields) and reloads tracks via `cutterInterop.loadTrack` when switching source or chaining a cut (`Cut again`).
  - `CutterViewModel.StateChanged` pushes immediate UI updates so `IsCutting` renders `"Cutting…"` while processing runs.
  - `LoadError` (no track loaded -> empty state) is separate from `ActionError` (inline dismissible error under the cutter controls without unmounting JS bindings).

### D. YouTube Music & Google OAuth (`/youtubemusic`, `/oauthcallback`)
- **Files:** `Pages/YoutubeMusic.razor`, `ViewModels/YoutubeMusicViewModel.cs`, `Pages/OauthCallback.razor`, `ViewModels/OAuthCallbackViewModel.cs`, `SoundChanger.Infrastructure/YouTube/*`, `SoundChanger.Infrastructure/OAuth/*`, `SoundChanger.Core/OAuth/*`.
- **Invariants:**
  - OAuth uses one-time 10-minute CSRF state tokens (`OAuthStateService`). `OauthCallback.razor` **must** call `StateHasChanged()` after `await ViewModel.ProcessAsync()` in `OnAfterRenderAsync` so errors render instead of spinning forever.
  - `GoogleTokenProvider` serializes concurrent token refreshes per `ITokenStorageService` via `ConditionalWeakTable<ITokenStorageService, SemaphoreSlim>`.
  - `YoutubeMusicService` caches public endpoints in `IMemoryCache` for 20 minutes as `IReadOnlyList<YoutubeTrack>` (never returning mutable cached lists) and filters liked videos client-side to Music category `"10"`.
  - `YoutubeMusicViewModel` implements `IDisposable` (cancels/disposes search `CancellationTokenSource`), always overwrites `NextPageToken` (clearing `CanLoadMore` on the final page), enriches **all** liked tracks missing `Duration`/`ChannelId` (in 50-item chunks, with no 50-track cap) before persisting to SQLite, and tracks `_attemptedEnrichmentIds` per session.
  - `YoutubeTracksStore` stores tracks in SQLite WAL mode (schema v3: `YoutubeTracks`, `YoutubeCacheState`) with automatic one-time migration from legacy `youtube-tracks.json`.

---

## 5. Cross-Platform & Configuration Notes

- **External tools:**
  - **Windows:** Bundled `SoundChangerBlazorServer/Tools/ffmpeg.exe`, `ffprobe.exe`, and `yt-dlp.exe` (gitignored); `AudioProcessor.ConfigureFFmpeg(toolsPath)` and `YoutubeDownloader` prefer `Tools/` when present and fall back to global `PATH` binaries otherwise.
  - **Linux / Docker:** `ffmpeg` and `yt-dlp` are installed globally on `PATH` (see `SoundChangerBlazorServer/Dockerfile`); Windows `.exe` files are excluded via MSBuild condition.
- **Configuration (`appsettings.json` committed with safe defaults and empty secrets; use `dotnet user-secrets`, gitignored `appsettings.Development.json`, or env vars for real credentials):**
  - `YoutubeApiSettings:ApiKey`
  - `YoutubeDownloaderSettings:BaseVideoUrl`, `BasePlaylistUrl`
  - `Google:ClientId`, `ClientSecret`, `Scope`, `RedirectUri`, `TokenUrl`, `AuthUrl`
  - `YoutubeCache:DatabasePath` (default `App_Data/youtube-cache.db`)
  - `DataProtection:KeysPath` (default `DataProtectionKeys`)
  - `HttpsRedirection:Enabled` (default `true`; `false` in `docker-compose.override.yml`)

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

# Run all unit tests (Core + Infrastructure + ViewModels, via Microsoft.Testing.Platform)
dotnet test --project SoundChanger.Tests/SoundChanger.Tests.csproj

# Run locally (HTTPS: https://localhost:7242)
dotnet run --project SoundChangerBlazorServer

# Run with Docker (HTTP: http://localhost:8080)
docker compose up --build
```

## 8. CI & Automation

- **Build & Test (`.github/workflows/ci-tests.yml`):** Runs on `push`/`pull_request` to `master` (and manual `workflow_dispatch`) on `ubuntu-latest` with .NET 10, NuGet caching, Release build of `SoundChangerBlazorServer.sln`, and `dotnet test --project SoundChanger.Tests/SoundChanger.Tests.csproj --configuration Release --no-build`.
- **AI PR Code Review (`.github/workflows/ai-pr-review.yml`, `.github/scripts/ai_pr_review.py`):** Runs on pull requests (and via manual `workflow_dispatch`) using the **Google AI Studio Gemini API** free tier (`GEMINI_API_KEY` repository secret). Defaults to `gemini-3.8-flash` (override via repo variable `AI_REVIEW_MODEL`, falls back to `gemini-3.6-flash` / `gemini-3.5-flash-lite` / `gemini-4-hydrogen`), loads conventions from `AGENTS.md`, and maintains a single sticky review comment per PR in English.

---

## Agent skills

### Issue tracker

Issues and specs are tracked as local markdown files under `.scratch/`. See `docs/agents/issue-tracker.md`.

### Triage labels

Default five canonical triage roles (`needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`). See `docs/agents/triage-labels.md`.

### Domain docs

Single-context layout (`GLOSSARY.md` and `docs/adr/` at the repo root). See `docs/agents/domain.md`.
