using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.OAuth;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Infrastructure.YouTube;
using SoundChangerBlazorServer.Endpoints;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Services.Interfaces;
using SoundChangerBlazorServer.Services.OAuth;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChangerBlazorServer.DependencyInjection;

public sealed record DataProtectionDiagnostics(bool KeysUnencrypted);

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddSoundChangerWeb(
        this IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment)
    {
        services.AddRazorPages();
        services.AddServerSideBlazor()
            .AddCircuitOptions(options =>
                options.DetailedErrors = configuration.GetValue<bool>("DetailedErrors"));

        return services.AddSoundChanger(configuration, environment);
    }

    public static IServiceCollection AddSoundChanger(
        this IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment)
    {
        services.Configure<YoutubeApiSettings>(configuration.GetSection(nameof(YoutubeApiSettings)));
        services.Configure<YoutubeDownloaderSettings>(configuration.GetSection(nameof(YoutubeDownloaderSettings)));
        services.Configure<GoogleOAuthSettings>(configuration.GetSection("Google"));
        services.Configure<AccessOptions>(configuration.GetSection(AccessOptions.SectionName));
        services.Configure<WorkspaceOptions>(configuration.GetSection(WorkspaceOptions.SectionName));
        services.Configure<ReverseProxyOptions>(configuration.GetSection(ReverseProxyOptions.SectionName));
        services.Configure<SecurityHeadersOptions>(configuration.GetSection(SecurityHeadersOptions.SectionName));
        services.AddSingleton<IValidateOptions<RateLimitOptions>, RateLimitOptionsValidator>();
        services.AddOptions<RateLimitOptions>()
            .Bind(configuration.GetSection(RateLimitOptions.SectionName))
            .ValidateOnStart();

        // Resource limits: quotas, durations, and the shared audio job queue.
        var audioLimits = configuration.GetSection(AudioLimitsOptions.SectionName).Get<AudioLimitsOptions>()
            ?? new AudioLimitsOptions();
        audioLimits.Validate();
        services.AddSingleton(audioLimits);
        services.AddSingleton<AudioJobScheduler>();
        services.AddSingleton<ActionRateLimiter>();

        services.AddMemoryCache();
        services.AddHttpClient();
        services.AddHttpClient(GoogleTokenService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        var configuredAudioPath = configuration["Storage:AudioPath"];
        var audioStoragePath = string.IsNullOrWhiteSpace(configuredAudioPath)
            ? Path.Combine(environment.ContentRootPath, "App_Data", "Audio")
            : Path.GetFullPath(configuredAudioPath, environment.ContentRootPath);
        Directory.CreateDirectory(audioStoragePath);

        var externalTools = (configuration.GetSection(ExternalToolsOptions.SectionName).Get<ExternalToolsOptions>()
            ?? new ExternalToolsOptions())
            .Resolve(environment.ContentRootPath);

        AudioProcessor.ConfigureFFmpeg(externalTools.GetFFmpegBinaryFolder());

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(externalTools);
        services.AddSingleton(new AudioStorageOptions
        {
            RootPath = audioStoragePath
        });

        // Persistence (SQLite v4)
        var configuredCachePath = configuration["Storage:DatabasePath"];
        if (string.IsNullOrWhiteSpace(configuredCachePath))
        {
            configuredCachePath = configuration["YoutubeCache:DatabasePath"];
        }

        var cacheDatabasePath = string.IsNullOrWhiteSpace(configuredCachePath)
            ? Path.Combine(environment.ContentRootPath, "App_Data", "youtube-cache.db")
            : Path.GetFullPath(configuredCachePath, environment.ContentRootPath);

        services.AddSingleton(sp =>
            new SqliteDatabase(
                cacheDatabasePath,
                sp.GetRequiredService<ILogger<SqliteDatabase>>()));
        services.AddSingleton<IUserStore, SqliteUserStore>();
        services.AddSingleton<ITokenStorageService, SqliteTokenStorageService>();
        services.AddSingleton<IYoutubeTracksStore, YoutubeTracksStore>();

        // OAuth & YouTube services
        services.AddSingleton<IOAuthFlowProtector, OAuthFlowProtector>();
        services.AddSingleton<UserRefreshLockRegistry>();
        services.AddSingleton<IGoogleTokenService, GoogleTokenService>();
        services.AddSingleton<OAuthCallbackHandler>();
        services.AddScoped<ITokenProvider, GoogleTokenProvider>();
        services.AddSingleton<IYoutubeDownloader, YoutubeDownloader>();
        services.AddScoped<INextPageTokenService, YoutubeNextPageTokenService>();
        services.AddScoped<YoutubeMusicService>();
        services.AddScoped<IYoutubeMusicService>(sp => sp.GetRequiredService<YoutubeMusicService>());
        services.AddScoped<IOAuthService, GoogleOAuthService>();

        // Workspace & tenancy
        services.AddSingleton<IUserWorkspaceManager, UserWorkspaceManager>();
        services.AddScoped<CircuitUserContext>();
        services.AddScoped<IUserContext>(sp => sp.GetRequiredService<CircuitUserContext>());
        services.AddScoped<IUserWorkspace>(sp =>
        {
            var userContext = sp.GetRequiredService<IUserContext>();
            return sp.GetRequiredService<IUserWorkspaceManager>().GetOrCreate(userContext.WorkspaceKey);
        });
        services.AddScoped<IAudioService>(sp => sp.GetRequiredService<IUserWorkspace>().AudioService);
        services.AddScoped<CircuitAntiforgeryToken>();
        services.AddScoped<CircuitHandler, WorkspaceCircuitHandler>();

        // Per-workspace web services & background cleanup
        services.AddScoped<AudioUploadService>();
        services.AddScoped<CutterService>();
        services.AddSingleton<TempAudioFileSweeper>();
        services.AddSingleton<IClearService, ClearService>();
        services.AddHostedService<WorkspaceIdleCleanupService>();
        services.AddHostedService<StorageJanitor>();

        // ViewModels
        services.AddTransient<LayoutViewModel>();
        services.AddTransient<HomeViewModel>();
        services.AddTransient<YoutubeMusicViewModel>();
        services.AddTransient<CutterViewModel>();
        services.AddTransient<AudioPlayerViewModel>();

        // Authentication & Authorization
        var googleSettings = configuration.GetSection("Google").Get<GoogleOAuthSettings>() ?? new GoogleOAuthSettings();
        var googleConfigured = !string.IsNullOrWhiteSpace(googleSettings.ClientId)
            && !string.IsNullOrWhiteSpace(googleSettings.ClientSecret);

        var authBuilder = services.AddAuthentication(options =>
        {
            options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = googleConfigured
                ? GoogleDefaults.AuthenticationScheme
                : CookieAuthenticationDefaults.AuthenticationScheme;
        })
        .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
        {
            options.Cookie.Name = WorkspaceClaims.AuthCookieName;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.Cookie.IsEssential = true;
            options.ExpireTimeSpan = TimeSpan.FromDays(7);
            options.SlidingExpiration = true;
            options.LoginPath = "/auth/google/login";
            options.AccessDeniedPath = "/auth/denied";
        });

        if (googleConfigured)
        {
            authBuilder.AddGoogle(GoogleDefaults.AuthenticationScheme, options =>
            {
                options.ClientId = googleSettings.ClientId;
                options.ClientSecret = googleSettings.ClientSecret;
                options.CallbackPath = "/signin-google";
                options.Scope.Clear();
                options.Scope.Add("openid");
                options.Scope.Add("email");
                options.Scope.Add("profile");
                options.UsePkce = true;
                options.CorrelationCookie.SameSite = SameSiteMode.Lax;
                options.CorrelationCookie.HttpOnly = true;
                options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.Events = new OAuthEvents
                {
                    OnCreatingTicket = GoogleSignInHandler.HandleCreatingTicketAsync,
                    OnRemoteFailure = GoogleSignInHandler.HandleRemoteFailureAsync
                };
            });
        }

        services.AddAuthorization();
        services.AddOptions<Microsoft.AspNetCore.Authorization.AuthorizationOptions>()
            .Configure<IOptions<AccessOptions>>((options, accessOptionsAccessor) =>
            {
                options.AddPolicy(WorkspaceClaims.AppAccessPolicyName, policy =>
                {
                    policy.RequireAuthenticatedUser();
                    policy.RequireAssertion(context =>
                        accessOptionsAccessor.Value.IsEmailAllowed(context.User.FindFirstValue(ClaimTypes.Email)));
                });
            });
        services.AddOptions<RazorPagesOptions>()
            .Configure<IOptions<AccessOptions>>((razorOptions, accessOptionsAccessor) =>
            {
                if (accessOptionsAccessor.Value.RequireSignIn)
                {
                    razorOptions.Conventions.AuthorizePage("/_Host", WorkspaceClaims.AppAccessPolicyName);
                }
            });

        // Data Protection
        var configuredKeysPath = configuration["DataProtection:KeysPath"];
        var keysDirectory = string.IsNullOrWhiteSpace(configuredKeysPath)
            ? Path.Combine(environment.ContentRootPath, "DataProtectionKeys")
            : Path.GetFullPath(configuredKeysPath, environment.ContentRootPath);

        Directory.CreateDirectory(keysDirectory);

        var dpBuilder = services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(keysDirectory))
            .SetApplicationName("SoundChangerBlazorServer");

        var certPath = configuration["DataProtection:CertificatePath"];
        var certPassword = configuration["DataProtection:CertificatePassword"];
        var dataProtectionKeysUnencrypted = false;

        if (!string.IsNullOrWhiteSpace(certPath))
        {
            var resolvedCertPath = Path.GetFullPath(certPath, environment.ContentRootPath);
            var certificate = X509CertificateLoader.LoadPkcs12FromFile(resolvedCertPath, certPassword);
            dpBuilder.ProtectKeysWithCertificate(certificate);
        }
        else
        {
            dataProtectionKeysUnencrypted = true;
        }

        services.AddSingleton(new DataProtectionDiagnostics(dataProtectionKeysUnencrypted));

        return services;
    }
}
