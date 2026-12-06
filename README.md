# SoundChangerBlazorServer

A web-based audio processing application built with Blazor Server. Users can upload audio, search YouTube, preview and apply tempo/pitch/volume/bass changes in real time, and cut tracks.

The audio library and Google authorization live in memory for the whole process. The YouTube Music track cache is persisted in a local SQLite database. The application is intended to run as a single-user/local application rather than as a multi-tenant service.

## Features

### Audio processing
- Upload MP3/WAV files (other formats are converted to MP3 with FFmpeg)
- Real-time live preview for tempo, pitch, volume, and bass boost right in the Studio player (Web Audio API + SoundTouch AudioWorklet)
- Independent tempo and pitch export with SoundTouch
- Volume, bass boost, quality (output sample rate), output format and MP3 bitrate controls
- Cut tracks with the built-in cutter
- Download the current track as MP3

### YouTube integration
- Search YouTube videos and playlists
- Download audio with yt-dlp
- Browse your liked tracks and personalized picks from YouTube Music (Google OAuth)

## Technology stack

- **Backend:** .NET 10, Blazor Server, ASP.NET Core
- **Audio:** NAudio, SoundTouch.Net, FFMpegCore
- **YouTube:** Google.Apis.YouTube.v3, YoutubeDLSharp (yt-dlp)
- **Persistence:** SQLite via `Microsoft.Data.Sqlite` for the YouTube Music track cache
- **UI:** Custom dark CSS design system (`main.css`), native range controls, Web Audio real-time preview

## Prerequisites

- .NET 10 SDK
- FFmpeg and yt-dlp
  - Windows: place `ffmpeg.exe` and `yt-dlp.exe` in `SoundChangerBlazorServer/Tools` (these files are ignored by git)
  - Linux/macOS: install both tools and make sure they are on `PATH`
- A YouTube Data API key for search/download metadata
- Google OAuth credentials for YouTube Music (optional)

## Configuration

Configuration lives in `appsettings.json`. The following sections are used:

- `YoutubeApiSettings:ApiKey` – YouTube Data API key
- `YoutubeDownloaderSettings` – YouTube video/playlist base URLs
- `Google` – OAuth client ID/secret, scopes, redirect URI and token endpoints
- `YoutubeCache:DatabasePath` – SQLite database for the liked-track cache
  (defaults to `App_Data/youtube-cache.db`; relative paths are resolved against
  the content root)
- `DataProtection:KeysPath` – optional key directory (defaults to `DataProtectionKeys` in the content root)
- `HttpsRedirection:Enabled` – set to `false` when the app is served over plain HTTP (defaults to `true`)

The track cache is stored in normalized SQLite tables instead of JSON. On the
first start after upgrading, `App_Data/youtube-tracks.json` is imported into the
database and then removed. The database uses WAL mode and is written in
transactions, so it survives restarts and does not require a separate server.

For local development, keep real credentials out of `appsettings.json` (which is tracked in git with empty secret placeholders) and use user secrets (or the gitignored `appsettings.Development.json`):

```bash
dotnet user-secrets set "YoutubeApiSettings:ApiKey" "..." --project SoundChangerBlazorServer
dotnet user-secrets set "Google:ClientId" "..." --project SoundChangerBlazorServer
dotnet user-secrets set "Google:ClientSecret" "..." --project SoundChangerBlazorServer
```

In Docker, provide the same values as environment variables, for example
`Google__ClientSecret` and `YoutubeApiSettings__ApiKey`. The OAuth redirect URI
must point at the host and port where the browser reaches the container
(for the default compose setup: `http://localhost:8080/OauthCallback`).

> Keep API keys and OAuth client secrets out of source control by using user secrets locally or environment variables in Docker/production.

## Run locally

```bash
dotnet restore SoundChangerBlazorServer/SoundChangerBlazorServer.csproj
dotnet run --project SoundChangerBlazorServer
```

Open the HTTPS URL printed by the application (the development profile uses
`https://localhost:7242`).

## Run with Docker

```bash
docker compose up --build
```

Open `http://localhost:8080`. The compose file mounts named volumes for the
ASP.NET Core data protection keys at `/app/DataProtectionKeys` and for the
SQLite cache at `/app/App_Data`, so both survive container recreation.

## Layering

The UI is intentionally thin:

- **Pages/components** contain markup, bindings and the minimal Blazor lifecycle code needed for JavaScript interop. They do not call audio, OAuth or persistence APIs directly.
- **ViewModels** (`SoundChangerBlazorServer/ViewModels`) own page state and commands: loading files, YouTube search, paging, OAuth callback handling, cutter actions and visualization preparation.
- **Application services** (`SoundChangerBlazorServer/Services`) contain browser-adjacent orchestration such as uploads and cut creation.
- **Core/Infrastructure** contain reusable domain logic (audio processing, settings validation) and external integrations (YouTube, Google OAuth, track cache persistence).

This keeps calculations and business rules testable and out of `.razor` files.

## Project structure

The solution is split into four projects:

- `SoundChanger.Core` - domain models, audio processing, filename utilities, OAuth state and the in-memory audio library. It has no dependency on ASP.NET Core or Blazor.
- `SoundChanger.Infrastructure` - YouTube API/yt-dlp integration, Google OAuth token exchange/refresh, token storage and the SQLite track cache.
- `SoundChangerBlazorServer` - ASP.NET Core host, Blazor pages/components, browser JavaScript interop and configuration.
- `SoundChanger.Tests` - xUnit unit tests for the core audio logic, OAuth state, token handling, YouTube URL parsing, audio library behavior and SQLite cache migration.

## Tests

Run the full test suite from the repository root:

```bash
dotnet test --solution SoundChangerBlazorServer.sln
```

Run only the test project:

```bash
dotnet test --project SoundChanger.Tests/SoundChanger.Tests.csproj
```
