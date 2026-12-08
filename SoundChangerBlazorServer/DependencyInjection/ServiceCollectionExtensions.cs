using Microsoft.AspNetCore.DataProtection;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.OAuth;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.YouTube;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Services.Interfaces;
using SoundChangerBlazorServer.Services.OAuth;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChangerBlazorServer.DependencyInjection;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddSoundChanger(
        this IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        out string audioStoragePath)
    {
        services.Configure<YoutubeApiSettings>(configuration.GetSection(nameof(YoutubeApiSettings)));
        services.Configure<YoutubeDownloaderSettings>(configuration.GetSection(nameof(YoutubeDownloaderSettings)));
        services.Configure<GoogleOAuthSettings>(configuration.GetSection("Google"));

        services.AddMemoryCache();
        services.AddHttpClient();
        services.AddHttpClient(GoogleTokenService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        audioStoragePath = Path.Combine(environment.ContentRootPath, "App_Data", "Audio");
        var toolsPath = Path.Combine(environment.ContentRootPath, "Tools");
        Directory.CreateDirectory(audioStoragePath);

        if (OperatingSystem.IsWindows() && File.Exists(Path.Combine(toolsPath, "ffmpeg.exe")))
        {
            AudioProcessor.ConfigureFFmpeg(toolsPath);
        }

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new AudioStorageOptions
        {
            RootPath = audioStoragePath,
            ToolsPath = toolsPath
        });

        // Core & Infrastructure services
        services.AddSingleton<OAuthStateService>();
        services.AddSingleton<ITokenStorageService, TokenStorageService>();
        services.AddSingleton<IGoogleTokenService, GoogleTokenService>();
        services.AddScoped<ITokenProvider, GoogleTokenProvider>();
        services.AddSingleton<IYoutubeDownloader, YoutubeDownloader>();
        services.AddSingleton<AudioService>();
        services.AddSingleton<IAudioService>(sp => sp.GetRequiredService<AudioService>());
        services.AddScoped<INextPageTokenService, YoutubeNextPageTokenService>();
        services.AddScoped<YoutubeMusicService>();
        services.AddScoped<IYoutubeMusicService>(sp => sp.GetRequiredService<YoutubeMusicService>());
        services.AddScoped<IOAuthService, GoogleOAuthService>();

        var configuredCachePath = configuration["YoutubeCache:DatabasePath"];
        var cacheDatabasePath = string.IsNullOrWhiteSpace(configuredCachePath)
            ? Path.Combine(environment.ContentRootPath, "App_Data", "youtube-cache.db")
            : Path.GetFullPath(configuredCachePath, environment.ContentRootPath);

        services.AddSingleton<IYoutubeTracksStore>(serviceProvider =>
            new YoutubeTracksStore(
                cacheDatabasePath,
                serviceProvider.GetRequiredService<ILogger<YoutubeTracksStore>>()));

        // Web application services
        services.AddSingleton<AudioUploadService>();
        services.AddSingleton<IClearService, ClearService>();
        services.AddSingleton<CutterService>();

        // ViewModels
        services.AddTransient<LayoutViewModel>();
        services.AddTransient<HomeViewModel>();
        services.AddTransient<YoutubeMusicViewModel>();
        services.AddTransient<CutterViewModel>();
        services.AddTransient<AudioPlayerViewModel>();
        services.AddTransient<OAuthCallbackViewModel>();

        // Data Protection
        var configuredKeysPath = configuration["DataProtection:KeysPath"];
        var keysDirectory = string.IsNullOrWhiteSpace(configuredKeysPath)
            ? Path.Combine(environment.ContentRootPath, "DataProtectionKeys")
            : Path.GetFullPath(configuredKeysPath, environment.ContentRootPath);

        Directory.CreateDirectory(keysDirectory);

        services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(keysDirectory))
            .SetApplicationName("SoundChangerBlazorServer");

        return services;
    }
}
