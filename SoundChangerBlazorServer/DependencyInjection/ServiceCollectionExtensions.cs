using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Services;
using Google.Apis.YouTube.v3;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Options;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Infrastructure.YouTube;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Services.OAuth;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.DependencyInjection;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddSoundChangerWeb(
        this IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment)
    {
        services.AddRazorComponents()
            .AddInteractiveServerComponents();
        services.AddScoped<AuthenticationStateProvider, SessionRevalidatingAuthStateProvider>();
        services.AddScoped<IHostEnvironmentAuthenticationStateProvider>(sp =>
            (IHostEnvironmentAuthenticationStateProvider)sp.GetRequiredService<AuthenticationStateProvider>());

        return services.AddSoundChanger(configuration, environment);
    }

    public static IServiceCollection AddSoundChanger(
        this IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment)
    {
        var storage = configuration.GetSection(StorageOptions.SectionName).Get<StorageOptions>() ?? new();
        var dataProtection = configuration.GetSection(DataProtectionSettings.SectionName).Get<DataProtectionSettings>() ?? new();
        var audioStoragePath = ResolveAudioPath(storage, environment);
        var databasePath = ResolveDatabasePath(storage, environment);
        var keysDirectory = ResolveDataProtectionKeysPath(dataProtection, environment);
        StoragePathValidator.ValidateAudioPath(
            audioStoragePath,
            environment.ContentRootPath,
            databasePath,
            keysDirectory);

        var google = configuration.GetSection(GoogleOAuthOptions.SectionName).Get<GoogleOAuthOptions>() ?? new();
        AddSoundChangerOptions(services, configuration);
        AddSoundChangerStorageAndTools(services, configuration, environment, audioStoragePath);
        AddSoundChangerPersistence(services, databasePath);
        AddSoundChangerYoutubeAndOAuth(services, google);
        AddSoundChangerWorkspacesAndViewModels(services);
        AddSoundChangerAuth(services, google, environment);
        AddSoundChangerDataProtection(services, dataProtection, environment, keysDirectory, google.IsSignInConfigured);

        return services;
    }

    private static void AddSoundChangerOptions(IServiceCollection services, IConfiguration configuration)
    {
        AddValidatedOptions<YoutubeApiOptions>(services, configuration, YoutubeApiOptions.SectionName);
        AddValidatedOptions<GoogleOAuthOptions>(services, configuration, GoogleOAuthOptions.SectionName);
        AddValidatedOptions<WorkspaceOptions>(services, configuration, WorkspaceOptions.SectionName);
        AddValidatedOptions<AccessOptions>(services, configuration, AccessOptions.SectionName);
        AddValidatedOptions<WebSocketOriginOptions>(services, configuration, WebSocketOriginOptions.SectionName);
        AddValidatedOptions<ReverseProxyOptions>(services, configuration, ReverseProxyOptions.SectionName);
        AddValidatedOptions<RateLimitOptions>(services, configuration, RateLimitOptions.SectionName);
        AddValidatedOptions<AudioLimitsOptions>(services, configuration, AudioLimitsOptions.SectionName);
        AddValidatedOptions<DataProtectionSettings>(services, configuration, DataProtectionSettings.SectionName);

        services.AddSingleton(sp => sp.GetRequiredService<IOptions<AudioLimitsOptions>>().Value);
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<WorkspaceOptions>>().Value);
        services.AddSingleton<AudioJobScheduler>();
        services.AddSingleton(sp =>
        {
            var limits = sp.GetRequiredService<AudioLimitsOptions>();
            var timeProvider = sp.GetRequiredService<TimeProvider>();
            var logger = sp.GetRequiredService<ILogger<AudioJobQueue>>();
            return new AudioJobQueue(limits, timeProvider, logger, (ex, operation) =>
            {
                var fallback = AudioJobQueue.GetFallbackErrorMessage(operation);
                var message = UiErrorFormatting.WithCorrelationId(fallback, out var correlationId);
                logger.LogWarning("Background audio job {Operation} failed ({FailureType}, ref: {CorrelationId}).",
                    operation, ex.GetType().Name, correlationId);
                return message;
            });
        });
        services.AddHostedService<AudioJobWorker>();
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
        services.AddHttpClient(GoogleOAuthHttpClientFactory.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            });

        services.AddHttpClient(YoutubeThumbnailFetcher.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            });

        var externalTools = (configuration.GetSection(ExternalToolsOptions.SectionName).Get<ExternalToolsOptions>()
            ?? new ExternalToolsOptions())
            .Resolve(environment.ContentRootPath);

        AudioProcessor.ConfigureFFmpeg(externalTools.BinaryFolder);

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(externalTools);
        services.AddSingleton<ExternalToolsStatus>();
        services.AddHealthChecks()
            .AddCheck<ExternalToolsHealthCheck>("external-tools", HealthStatus.Degraded);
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
        services.AddHostedService<SqliteDatabaseInitializer>();
        services.AddSingleton<SqliteOAuthTokenStore>();
        services.AddSingleton<IOAuthTokenStore>(sp => sp.GetRequiredService<SqliteOAuthTokenStore>());
        services.AddHostedService<OAuthTokenMaintenanceService>();
        services.AddSingleton<ISessionCutoffStore, SqliteSessionCutoffStore>();
        services.AddSingleton<IAudioPresetStore, SqliteAudioPresetStore>();
    }

    private static void AddSoundChangerYoutubeAndOAuth(
        IServiceCollection services,
        GoogleOAuthOptions google)
    {
        if (google.IsSignInConfigured)
        {
            services.AddSingleton<IAuthorizationCodeFlow>(sp =>
                new GoogleAuthorizationCodeFlow(new CustomGoogleFlowInitializer(
                    string.IsNullOrWhiteSpace(google.AuthUrl) ? GoogleAuthConsts.OidcAuthorizationUrl : google.AuthUrl,
                    string.IsNullOrWhiteSpace(google.TokenUrl) ? GoogleAuthConsts.OidcTokenUrl : google.TokenUrl,
                    string.IsNullOrWhiteSpace(google.RevokeUrl) ? GoogleAuthConsts.RevokeTokenUrl : google.RevokeUrl)
                {
                    ClientSecrets = new ClientSecrets
                    {
                        ClientId = google.ClientId,
                        ClientSecret = google.ClientSecret
                    },
                    Scopes = [YoutubeScopes.ReadOnly],
                    HttpClientFactory = new GoogleOAuthHttpClientFactory(
                        sp.GetRequiredService<IHttpMessageHandlerFactory>(),
                        GoogleOAuthHttpClientFactory.HttpClientName,
                        TimeSpan.FromSeconds(30))
                }));
        }

        services.AddSingleton<YoutubeConnectionService>();
        services.AddSingleton<GoogleAccessTokenProvider>();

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
        services.AddSingleton<IYtDlpRunner>(sp => new YtDlpRunner(
            sp.GetRequiredService<ExternalToolsOptions>().ToolPath("yt-dlp"),
            sp.GetRequiredService<ILogger<YtDlpRunner>>()));
        services.AddSingleton<YoutubeThumbnailFetcher>();
        services.AddSingleton<IYoutubeCatalog, YoutubeCatalog>();
        services.AddSingleton<IYoutubeDownloader, YoutubeDownloader>();
    }

    private static void AddSoundChangerWorkspacesAndViewModels(IServiceCollection services)
    {
        services.AddSingleton<IUserWorkspaceManager, WorkspaceManager>();
        services.AddSingleton<CircuitLimiter>();
        services.AddScoped<CircuitAdmission>();
        services.AddScoped<SignInNavigation>();
        services.AddScoped<CircuitNavigationState>();
        services.AddScoped<CircuitUserContext>();
        services.AddScoped<IUserContext>(sp => sp.GetRequiredService<CircuitUserContext>());
        services.AddScoped<IUserWorkspace>(sp =>
        {
            var userContext = sp.GetRequiredService<IUserContext>();
            return sp.GetRequiredService<IUserWorkspaceManager>().GetOrCreate(
                userContext.WorkspaceKey,
                userContext.Current.ClientIp);
        });
        services.AddScoped(sp => sp.GetRequiredService<IUserWorkspace>().AudioService);
        services.AddScoped<StudioPresetService>();
        services.AddScoped<PlayerDockState>();
        services.AddScoped<CircuitAntiforgeryToken>();
        services.AddScoped<CircuitHandler, WorkspaceTabTracker>();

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

        services.AddHsts(options => options.MaxAge = TimeSpan.FromDays(365));
        services.Configure<KestrelServerOptions>(options => options.AddServerHeader = false);
        services.AddAntiforgery(options =>
        {
            options.Cookie = new AntiforgeryCookieBuilder
            {
                Name = AuthConstants.GetAntiforgeryCookieName(isDevelopment),
                Path = "/",
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                IsEssential = true,
                SecurePolicy = CookieSecurePolicy.SameAsRequest,
                ForceSecure = !isDevelopment
            };
        });

        services.AddScoped<AuthCookieEvents>();
        services.AddScoped<GoogleAuthEvents>();
        services.AddScoped<YoutubeConsentEvents>();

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
            options.EventsType = typeof(AuthCookieEvents);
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
                ConfigureCommonGoogleOptions(
                    options,
                    google,
                    AuthConstants.GetGoogleCorrelationCookieName(isDevelopment),
                    securePolicy);
                options.CallbackPath = "/signin-google";
                options.Scope.Clear();
                options.Scope.Add("openid");
                options.Scope.Add("email");
                options.Scope.Add("profile");
                options.EventsType = typeof(GoogleAuthEvents);
            });

            authBuilder.AddGoogle(AuthConstants.YoutubeConsentScheme, options =>
            {
                ConfigureCommonGoogleOptions(
                    options,
                    google,
                    AuthConstants.GetYoutubeCorrelationCookieName(isDevelopment),
                    securePolicy);
                options.CallbackPath = "/oauthcallback";
                options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.Scope.Clear();
                options.Scope.Add("openid");
                options.Scope.Add(YoutubeScopes.ReadOnly);
                options.AccessType = "offline";
                options.SaveTokens = false;
                options.EventsType = typeof(YoutubeConsentEvents);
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
        DataProtectionSettings settings,
        IWebHostEnvironment environment,
        string keysDirectory,
        bool googleConfigured)
    {
        var dpBuilder = services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(keysDirectory))
            .SetApplicationName("SoundChangerBlazorServer");

        var certPath = settings.CertificatePath;
        var certPassword = settings.CertificatePassword;
        var requireCertificate = settings.RequireCertificate ?? googleConfigured;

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

    private static void ConfigureCommonGoogleOptions(
        GoogleOptions options,
        GoogleOAuthOptions google,
        string correlationCookieName,
        CookieSecurePolicy securePolicy)
    {
        options.ClientId = google.ClientId;
        options.ClientSecret = google.ClientSecret;
        options.UsePkce = true;
        options.CorrelationCookie.Name = correlationCookieName;
        options.CorrelationCookie.SameSite = SameSiteMode.Lax;
        options.CorrelationCookie.HttpOnly = true;
        options.CorrelationCookie.SecurePolicy = securePolicy;

        if (!string.IsNullOrWhiteSpace(google.AuthUrl))
        {
            options.AuthorizationEndpoint = google.AuthUrl;
        }

        if (!string.IsNullOrWhiteSpace(google.TokenUrl))
        {
            options.TokenEndpoint = google.TokenUrl;
        }

        if (!string.IsNullOrWhiteSpace(google.UserInfoUrl))
        {
            options.UserInformationEndpoint = google.UserInfoUrl;
        }
    }

    private sealed class CustomGoogleFlowInitializer(
        string authorizationServerUrl,
        string tokenServerUrl,
        string revokeTokenUrl)
        : GoogleAuthorizationCodeFlow.Initializer(authorizationServerUrl, tokenServerUrl, revokeTokenUrl);

    private static string ResolveAudioPath(StorageOptions storage, IWebHostEnvironment environment) =>
        ResolvePath(storage.AudioPath, environment.ContentRootPath, "App_Data", "Audio");

    private static string ResolveDatabasePath(StorageOptions storage, IWebHostEnvironment environment) =>
        ResolvePath(storage.DatabasePath, environment.ContentRootPath, "App_Data", "youtube-cache.db");

    internal static string ResolveDataProtectionKeysPath(DataProtectionSettings settings, IWebHostEnvironment environment) =>
        ResolvePath(settings.KeysPath, environment.ContentRootPath, "DataProtectionKeys");

    private static string ResolvePath(string? configuredPath, string contentRootPath, params string[] defaultSegments) =>
        string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine([contentRootPath, .. defaultSegments])
            : Path.GetFullPath(configuredPath, contentRootPath);
}
