using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using Google.Apis.Services;
using Google.Apis.YouTube.v3;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.OAuth;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Infrastructure.YouTube;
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
        var audioStoragePath = ResolveAudioPath(configuration, environment);
        var databasePath = ResolveDatabasePath(configuration, environment);
        var keysDirectory = ResolveDataProtectionKeysPath(configuration, environment);
        StoragePathValidator.ValidateAudioPath(
            audioStoragePath,
            environment.ContentRootPath,
            databasePath,
            keysDirectory);

        AddSoundChangerOptions(services, configuration);
        AddSoundChangerStorageAndTools(services, configuration, environment, audioStoragePath);
        AddSoundChangerPersistence(services, databasePath);
        AddSoundChangerYoutubeAndOAuth(services);
        AddSoundChangerWorkspacesAndViewModels(services);
        AddSoundChangerAuth(services, configuration);
        AddSoundChangerDataProtection(services, configuration, environment, keysDirectory);

        return services;
    }

    private static void AddSoundChangerOptions(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<YoutubeApiOptions>, YoutubeApiOptionsValidator>();
        services.AddOptions<YoutubeApiOptions>()
            .Bind(configuration.GetSection(YoutubeApiOptions.SectionName))
            .ValidateOnStart();
        services.Configure<YoutubeDownloaderOptions>(configuration.GetSection(YoutubeDownloaderOptions.SectionName));
        services.Configure<GoogleOAuthOptions>(configuration.GetSection(GoogleOAuthOptions.SectionName));
        services.Configure<WorkspaceOptions>(configuration.GetSection(WorkspaceOptions.SectionName));
        services.Configure<SecurityHeadersOptions>(configuration.GetSection(SecurityHeadersOptions.SectionName));

        services.AddSingleton<IValidateOptions<AccessOptions>, AccessOptionsValidator>();
        services.AddOptions<AccessOptions>()
            .Bind(configuration.GetSection(AccessOptions.SectionName))
            .ValidateOnStart();

        services.AddSingleton<IValidateOptions<ReverseProxyOptions>, ReverseProxyOptionsValidator>();
        services.AddOptions<ReverseProxyOptions>()
            .Bind(configuration.GetSection(ReverseProxyOptions.SectionName))
            .ValidateOnStart();

        services.AddSingleton<IValidateOptions<RateLimitOptions>, RateLimitOptionsValidator>();
        services.AddOptions<RateLimitOptions>()
            .Bind(configuration.GetSection(RateLimitOptions.SectionName))
            .ValidateOnStart();

        var audioLimits = configuration.GetSection(AudioLimitsOptions.SectionName).Get<AudioLimitsOptions>()
            ?? new AudioLimitsOptions();
        audioLimits.Validate();
        services.AddSingleton(audioLimits);
        services.AddSingleton<AudioJobScheduler>();
        services.AddSingleton<ActionRateLimiter>();
    }

    private static void AddSoundChangerStorageAndTools(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string audioStoragePath)
    {
        services.AddMemoryCache();
        services.AddHttpClient(GoogleOAuthClient.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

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
    }

    private static void AddSoundChangerPersistence(
        IServiceCollection services,
        string databasePath)
    {
        services.AddSingleton(sp =>
            new SqliteDatabase(
                databasePath,
                sp.GetRequiredService<ILogger<SqliteDatabase>>()));
        services.AddSingleton<IUserStore, SqliteUserStore>();
        services.AddSingleton<IOAuthTokenStore, SqliteOAuthTokenStore>();
        services.AddSingleton<IYoutubeTracksStore, SqliteYoutubeTracksStore>();
    }

    private static void AddSoundChangerYoutubeAndOAuth(IServiceCollection services)
    {
        services.AddSingleton<IOAuthFlowProtector, OAuthFlowProtector>();
        services.AddSingleton<UserRefreshLockRegistry>();
        services.AddSingleton<IGoogleOAuthClient, GoogleOAuthClient>();
        services.AddSingleton<YoutubeOAuthFlowService>();
        services.AddScoped<IGoogleAccessTokenProvider, GoogleAccessTokenProvider>();

        // Share one thread-safe YouTubeService and bounded public cache across downloader and music catalogue.
        services.AddSingleton(sp =>
        {
            var apiKey = sp.GetRequiredService<IOptions<YoutubeApiOptions>>().Value.ApiKey;
            return new YouTubeService(new BaseClientService.Initializer
            {
                ApiKey = apiKey,
                ApplicationName = "SoundChanger"
            });
        });
        services.AddSingleton<YoutubeSearchCache>();
        services.AddSingleton<YoutubeQuotaBudget>();
        services.AddSingleton<IYoutubeDownloader, YoutubeDownloader>();
        services.AddScoped<IYoutubeMusicService, YoutubeMusicService>();
    }

    private static void AddSoundChangerWorkspacesAndViewModels(IServiceCollection services)
    {
        services.AddSingleton<IUserWorkspaceManager, UserWorkspaceManager>();
        services.AddSingleton<GuestCircuitLimiter>();
        services.AddScoped<CircuitUserContext>();
        services.AddScoped<IUserContext>(sp => sp.GetRequiredService<CircuitUserContext>());
        services.AddScoped<IUserWorkspace>(sp =>
        {
            var userContext = sp.GetRequiredService<IUserContext>();
            return sp.GetRequiredService<IUserWorkspaceManager>().GetOrCreate(
                userContext.WorkspaceKey,
                userContext.Current.ClientIp);
        });
        services.AddScoped<IAudioService>(sp => sp.GetRequiredService<IUserWorkspace>().AudioService);
        services.AddScoped<CircuitAntiforgeryToken>();
        services.AddScoped<CircuitHandler, WorkspaceTabTracker>();

        services.AddScoped<AudioUploadService>();
        services.AddScoped<CutterService>();
        services.AddSingleton<IAudioCleaner, AudioCleaner>();
        services.AddHostedService<StorageCleanupWorker>();

        // LayoutViewModel is non-disposable; IDisposable page/component ViewModels
        // (StudioViewModel, CutterViewModel, YoutubeMusicViewModel, StudioPlayerDockViewModel)
        // are instantiated via ActivatorUtilities.CreateInstance in their owning components
        // so the circuit DI scope does not retain disposed instances across navigations.
        services.AddTransient<LayoutViewModel>();
    }

    private static void AddSoundChangerAuth(IServiceCollection services, IConfiguration configuration)
    {
        var googleOptions = configuration.GetSection(GoogleOAuthOptions.SectionName).Get<GoogleOAuthOptions>()
            ?? new GoogleOAuthOptions();
        var googleConfigured = googleOptions.IsSignInConfigured;

        var authBuilder = services.AddAuthentication(options =>
        {
            options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = googleConfigured
                ? GoogleDefaults.AuthenticationScheme
                : CookieAuthenticationDefaults.AuthenticationScheme;
        })
        .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
        {
            options.Cookie.Name = AuthConstants.AuthCookieName;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.Cookie.IsEssential = true;
            options.SlidingExpiration = true;
            options.LoginPath = "/auth/google/login";
            options.AccessDeniedPath = "/auth/denied";
        });

        services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
            .Configure<IOptions<WorkspaceOptions>>((cookieOptions, workspaceOptions) =>
            {
                cookieOptions.ExpireTimeSpan = workspaceOptions.Value.CookieLifetime;
            });

        if (googleConfigured)
        {
            authBuilder.AddGoogle(GoogleDefaults.AuthenticationScheme, options =>
            {
                options.ClientId = googleOptions.ClientId;
                options.ClientSecret = googleOptions.ClientSecret;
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
        services.AddOptions<AuthorizationOptions>()
            .Configure<IOptions<AccessOptions>>((options, accessOptionsAccessor) =>
            {
                options.AddPolicy(AuthConstants.AppAccessPolicyName, policy =>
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
                    razorOptions.Conventions.AuthorizePage("/_Host", AuthConstants.AppAccessPolicyName);
                }
            });
    }

    private static void AddSoundChangerDataProtection(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string keysDirectory)
    {
        Directory.CreateDirectory(keysDirectory);

        var dpBuilder = services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(keysDirectory))
            .SetApplicationName("SoundChangerBlazorServer");

        var certPath = configuration["DataProtection:CertificatePath"];
        var certPassword = configuration["DataProtection:CertificatePassword"];
        var requireCertificate = configuration.GetValue<bool>("DataProtection:RequireCertificate");
        var dataProtectionKeysUnencrypted = false;

        if (!string.IsNullOrWhiteSpace(certPath))
        {
            var resolvedCertPath = Path.GetFullPath(certPath, environment.ContentRootPath);
            var certificate = X509CertificateLoader.LoadPkcs12FromFile(resolvedCertPath, certPassword);
            if (!certificate.HasPrivateKey)
            {
                throw new InvalidOperationException(
                    "DataProtection:CertificatePath must reference a PKCS#12 certificate containing a private key.");
            }

            dpBuilder.ProtectKeysWithCertificate(certificate);
        }
        else
        {
            if (requireCertificate && !environment.IsDevelopment())
            {
                throw new InvalidOperationException(
                    "DataProtection:RequireCertificate is enabled, but DataProtection:CertificatePath is not configured.");
            }

            dataProtectionKeysUnencrypted = true;
        }

        services.AddSingleton(new DataProtectionDiagnostics(dataProtectionKeysUnencrypted));
    }

    private static string ResolveAudioPath(IConfiguration configuration, IWebHostEnvironment environment) =>
        ResolvePath(configuration["Storage:AudioPath"], environment.ContentRootPath, "App_Data", "Audio");

    private static string ResolveDatabasePath(IConfiguration configuration, IWebHostEnvironment environment)
    {
        var configured = configuration["Storage:DatabasePath"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = configuration["YoutubeCache:DatabasePath"];
        }

        return ResolvePath(configured, environment.ContentRootPath, "App_Data", "youtube-cache.db");
    }

    private static string ResolveDataProtectionKeysPath(IConfiguration configuration, IWebHostEnvironment environment) =>
        ResolvePath(configuration["DataProtection:KeysPath"], environment.ContentRootPath, "DataProtectionKeys");

    private static string ResolvePath(string? configuredPath, string contentRootPath, params string[] defaultSegments) =>
        string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine([contentRootPath, .. defaultSegments])
            : Path.GetFullPath(configuredPath, contentRootPath);
}
