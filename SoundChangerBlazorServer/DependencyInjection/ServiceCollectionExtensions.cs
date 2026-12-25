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
using Microsoft.Extensions.Options;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Options;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Infrastructure.YouTube;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Services.OAuth;

namespace SoundChangerBlazorServer.DependencyInjection;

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
        var google = configuration.GetSection(GoogleOAuthOptions.SectionName).Get<GoogleOAuthOptions>() ?? new();
        AddSoundChangerAuth(services, google, environment);
        AddSoundChangerDataProtection(services, configuration, environment, keysDirectory, google.IsSignInConfigured);

        return services;
    }

    private static void AddSoundChangerOptions(IServiceCollection services, IConfiguration configuration)
    {
        AddValidatedOptions<YoutubeApiOptions>(services, configuration, YoutubeApiOptions.SectionName);
        AddValidatedOptions<GoogleOAuthOptions>(services, configuration, GoogleOAuthOptions.SectionName);
        AddValidatedOptions<WorkspaceOptions>(services, configuration, WorkspaceOptions.SectionName);
        AddValidatedOptions<AccessOptions>(services, configuration, AccessOptions.SectionName);
        AddValidatedOptions<ReverseProxyOptions>(services, configuration, ReverseProxyOptions.SectionName);
        AddValidatedOptions<RateLimitOptions>(services, configuration, RateLimitOptions.SectionName);
        AddValidatedOptions<AudioLimitsOptions>(services, configuration, AudioLimitsOptions.SectionName);

        services.AddSingleton(sp => sp.GetRequiredService<IOptions<AudioLimitsOptions>>().Value);
        services.AddSingleton<AudioJobScheduler>();
        services.AddSingleton<ActionRateLimiter>();
    }

    private static void AddValidatedOptions<TOptions>(
        IServiceCollection services,
        IConfiguration configuration,
        string sectionName)
        where TOptions : class
    {
        services.AddOptions<TOptions>()
            .Bind(configuration.GetSection(sectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
    }

    private static void AddSoundChangerStorageAndTools(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string audioStoragePath)
    {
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
        services.AddSingleton<SqliteOAuthTokenStore>();
        services.AddSingleton<IOAuthTokenStore>(sp => sp.GetRequiredService<SqliteOAuthTokenStore>());
        services.AddHostedService<OAuthTokenMaintenanceService>();
        services.AddSingleton<IYoutubeTracksStore, SqliteYoutubeTracksStore>();
    }

    private static void AddSoundChangerYoutubeAndOAuth(IServiceCollection services)
    {
        services.AddSingleton<OAuthFlowProtector>();
        services.AddSingleton<UserRefreshLockRegistry>();
        services.AddSingleton<IGoogleOAuthClient, GoogleOAuthClient>();
        services.AddSingleton<YoutubeOAuthFlowService>();
        services.AddScoped<GoogleAccessTokenProvider>();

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
        services.AddSingleton<CircuitLimiter>();
        services.AddScoped<CircuitAdmission>();
        services.AddScoped<SignInNavigation>();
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

        services.AddSingleton<AudioUploadService>();
        services.AddSingleton<WaveformPeaksService>();
        services.AddHostedService<StorageCleanupWorker>();
    }

    private static void AddSoundChangerAuth(
        IServiceCollection services,
        GoogleOAuthOptions google,
        IWebHostEnvironment environment)
    {
        var isDevelopment = environment.IsDevelopment();
        var securePolicy = isDevelopment ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;

        services.AddAntiforgery(options =>
        {
            // Omit the __Host- prefix on the antiforgery cookie so plain-HTTP Docker/local
            // Production runs remain browser-compatible (RFC 6265bis rejects __Host- without Secure);
            // SameAsRequest still emits Secure on HTTPS and behind ReverseProxy:Enabled=true proxies.
            options.Cookie.Name = AuthConstants.AntiforgeryCookieName;
            options.Cookie.Path = "/";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        });

        var authBuilder = services.AddAuthentication(options =>
        {
            options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = google.IsSignInConfigured
                ? GoogleDefaults.AuthenticationScheme
                : CookieAuthenticationDefaults.AuthenticationScheme;
        })
        .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
        {
            options.Cookie.Name = AuthConstants.GetAuthCookieName(isDevelopment);
            options.Cookie.Path = "/";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = securePolicy;
            options.Cookie.IsEssential = true;
            options.SlidingExpiration = true;
            options.LoginPath = "/auth/google/login";
            options.AccessDeniedPath = "/auth/denied";
            options.Events = new CookieAuthenticationEvents
            {
                OnValidatePrincipal = GoogleSignInHandler.ValidateCookiePrincipalAsync
            };
        });

        services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
            .Configure<IOptions<WorkspaceOptions>>((cookieOptions, workspaceOptions) =>
            {
                cookieOptions.ExpireTimeSpan = workspaceOptions.Value.CookieLifetime;
            });

        if (google.IsSignInConfigured)
        {
            authBuilder.AddGoogle(GoogleDefaults.AuthenticationScheme, options =>
            {
                options.ClientId = google.ClientId;
                options.ClientSecret = google.ClientSecret;
                options.CallbackPath = "/signin-google";
                options.Scope.Clear();
                options.Scope.Add("openid");
                options.Scope.Add("email");
                options.Scope.Add("profile");
                options.UsePkce = true;
                options.CorrelationCookie.Name = AuthConstants.GetGoogleCorrelationCookieName(isDevelopment);
                options.CorrelationCookie.SameSite = SameSiteMode.Lax;
                options.CorrelationCookie.HttpOnly = true;
                options.CorrelationCookie.SecurePolicy = securePolicy;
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
                var accessOptions = accessOptionsAccessor.Value;
                var appAccessPolicy = new AuthorizationPolicyBuilder()
                    .RequireAuthenticatedUser()
                    .RequireAssertion(context =>
                        accessOptions.IsEmailAllowed(context.User.FindFirstValue(ClaimTypes.Email)))
                    .Build();

                options.AddPolicy(AuthConstants.AppAccessPolicyName, appAccessPolicy);

                if (accessOptions.RequireSignIn)
                {
                    options.FallbackPolicy = appAccessPolicy;
                }
            });
    }

    private static void AddSoundChangerDataProtection(
        IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string keysDirectory,
        bool googleConfigured)
    {
        Directory.CreateDirectory(keysDirectory);

        var dpBuilder = services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(keysDirectory))
            .SetApplicationName("SoundChangerBlazorServer");

        var certPath = configuration["DataProtection:CertificatePath"];
        var certPassword = configuration["DataProtection:CertificatePassword"];
        var requireCertificate = configuration.GetValue<bool?>("DataProtection:RequireCertificate")
            ?? googleConfigured;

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
        else if (requireCertificate && !environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                "DataProtection:CertificatePath is required to encrypt the key ring outside Development " +
                "(default when Google sign-in is configured). See README or explicitly set DataProtection:RequireCertificate=false to opt out.");
        }
    }

    private static string ResolveAudioPath(IConfiguration configuration, IWebHostEnvironment environment) =>
        ResolvePath(configuration["Storage:AudioPath"], environment.ContentRootPath, "App_Data", "Audio");

    private static string ResolveDatabasePath(IConfiguration configuration, IWebHostEnvironment environment) =>
        ResolvePath(configuration["Storage:DatabasePath"], environment.ContentRootPath, "App_Data", "youtube-cache.db");

    internal static string ResolveDataProtectionKeysPath(IConfiguration configuration, IWebHostEnvironment environment) =>
        ResolvePath(configuration["DataProtection:KeysPath"], environment.ContentRootPath, "DataProtectionKeys");

    private static string ResolvePath(string? configuredPath, string contentRootPath, params string[] defaultSegments) =>
        string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine([contentRootPath, .. defaultSegments])
            : Path.GetFullPath(configuredPath, contentRootPath);
}
