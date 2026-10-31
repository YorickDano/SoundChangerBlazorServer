# SoundChangerBlazorServer

A web-based audio processing and visualization application built with Blazor Server. Users can upload audio, search YouTube, change tempo/pitch/volume, cut and mix tracks, and open a full-screen audio visualizer.

The application keeps its audio library, YouTube paging state and Google authorization in memory for the whole process. It is intended to run as a single-user/local application rather than as a multi-tenant service.

## Features

### Audio processing
- Upload MP3/WAV files (other formats are converted to MP3 with FFmpeg)
- Independent tempo and pitch adjustment with SoundTouch
- Volume, quality (output sample rate), output format and MP3 bitrate controls
- Mix a track from randomized segments
- Cut tracks with the built-in cutter
- Download the current track as MP3

### Audio visualization
- Real-time audio visualizer with bars, waveform, circle and particle modes
- Tempo, pitch, volume and bass controls in the visualizer

### YouTube integration
- Search YouTube videos and playlists
- Download audio with yt-dlp
- Browse liked tracks and top charts from YouTube Music (Google OAuth)

## Technology stack

- **Backend:** .NET 10, Blazor Server, ASP.NET Core
- **Audio:** NAudio, SoundTouch.Net, FFMpegCore
- **YouTube:** Google.Apis.YouTube.v3, YoutubeDLSharp (yt-dlp)
- **UI:** IgniteUI Blazor (sliders), Bootstrap, canvas visualizer

## Prerequisites

- .NET 10 SDK
- FFmpeg and yt-dlp
  - Windows: place `ffmpeg.exe` and `yt-dlp.exe` in `SoundChangerBlazorServer/wwwroot` (these files are ignored by git)
  - Linux/macOS: install both tools and make sure they are on `PATH`
- A YouTube Data API key for search/download metadata
- Google OAuth credentials for YouTube Music (optional)

## Configuration

Configuration lives in `appsettings.json`. The following sections are used:

- `YoutubeApiSettings:ApiKey` – YouTube Data API key
- `YoutubeDownloaderSettings` – YouTube video/playlist base URLs
- `Google` – OAuth client ID/secret, scopes, redirect URI and token endpoints
- `DataProtection:KeysPath` – optional key directory (defaults to `DataProtectionKeys` in the content root)
- `HttpsRedirection:Enabled` – set to `false` when the app is served over plain HTTP (defaults to `true`)

For local development, prefer user secrets:

```bash
dotnet user-secrets set "YoutubeApiSettings:ApiKey" "..." --project SoundChangerBlazorServer
dotnet user-secrets set "Google:ClientSecret" "..." --project SoundChangerBlazorServer
```

In Docker, provide the same values as environment variables, for example
`Google__ClientSecret` and `YoutubeApiSettings__ApiKey`. The OAuth redirect URI
must point at the host and port where the browser reaches the container
(for the default compose setup: `http://localhost:8080/OauthCallback`).

> `appsettings.json` currently contains real Google and YouTube credentials.
> They should be rotated and replaced with user secrets or environment
> variables before the repository or an image is published.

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

Open `http://localhost:8080`. The compose file mounts a named volume for the
ASP.NET Core data protection keys at `/app/DataProtectionKeys`.

## Project structure

The solution is split into four projects:

- `SoundChanger.Core` - domain models, audio processing, filename utilities, OAuth state and the in-memory audio library. It has no dependency on ASP.NET Core or Blazor.
- `SoundChanger.Infrastructure` - YouTube API/yt-dlp integration, Google OAuth token exchange/refresh and token storage.
- `SoundChangerBlazorServer` - ASP.NET Core host, Blazor pages/components, browser JavaScript interop and configuration.
- `SoundChanger.Tests` - xUnit unit tests for the core audio logic, OAuth state, token handling, YouTube URL parsing and audio library behavior.

## Tests

Run the full test suite from the repository root:

```bash
dotnet test SoundChangerBlazorServer.sln
```

Run only the test project:

```bash
dotnet test SoundChanger.Tests/SoundChanger.Tests.csproj
```
