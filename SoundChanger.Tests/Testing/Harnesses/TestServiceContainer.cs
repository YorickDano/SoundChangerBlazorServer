using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using SoundChanger.Core.OAuth;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Endpoints;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Services.OAuth;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.Testing.Harnesses;

/// <summary>
/// Lightweight DI-backed test container pre-populated with safe, deterministic test defaults.
/// Resolving services and ViewModels through DI prevents constructor changes from cascading
/// across dozens of unit tests and guarantees deterministic disposal of all owned resources.
/// </summary>
internal class TestServiceContainer : IDisposable, IAsyncDisposable
{
    private readonly ServiceCollection _services = new();
    private readonly DisposableBag _ownedDisposables = new();
    private ServiceProvider? _provider;
    private IServiceScope? _scope;

    public TestServiceContainer(
        FakeTimeProvider? clock = null,
        AudioLimitsOptions? audioLimits = null,
        FakeYoutubeDownloader? downloader = null,
        string? workspaceKey = null)
    {
        Clock = clock ?? TestOptions.Clock();
        Downloader = downloader ?? new FakeYoutubeDownloader();
        Workspace = Track(new TestWorkspace(
            workspaceKey: workspaceKey,
            limits: audioLimits,
            downloader: Downloader,
            clock: Clock));
        UserContext = workspaceKey is not null && !WorkspaceKey.IsGuest(workspaceKey)
            ? FakeUserContext.Authenticated()
            : FakeUserContext.Guest(Workspace.WorkspaceKey);
        Navigation = new FakeNavigationManager();
        JsRuntime = new FakeJsRuntime();
        YoutubeMusicService = new FakeYoutubeMusicService();
        YoutubeTracksStore = new FakeYoutubeTracksStore();
        GoogleTokenService = new FakeGoogleTokenService();
        TokenStorage = new FakeTokenStorageService();
        NextPageTokens = new YoutubeNextPageTokenService();
        AntiforgeryToken = new CircuitAntiforgeryToken();
        DataProtection = new EphemeralDataProtectionProvider();

        RegisterDefaults();
    }

    public FakeTimeProvider Clock { get; }
    public FakeYoutubeDownloader Downloader { get; }
    public TestWorkspace Workspace { get; }
    public FakeUserContext UserContext { get; private set; }
    public FakeNavigationManager Navigation { get; }
    public FakeJsRuntime JsRuntime { get; }
    public FakeYoutubeMusicService YoutubeMusicService { get; }
    public FakeYoutubeTracksStore YoutubeTracksStore { get; }
    public FakeGoogleTokenService GoogleTokenService { get; }
    public FakeTokenStorageService TokenStorage { get; }
    public YoutubeNextPageTokenService NextPageTokens { get; }
    public CircuitAntiforgeryToken AntiforgeryToken { get; }
    public IDataProtectionProvider DataProtection { get; }

    public IServiceProvider Services => EnsureScope().ServiceProvider;

    public ActionRateLimiter RateLimiter => GetRequiredService<ActionRateLimiter>();

    public T GetRequiredService<T>() where T : notnull =>
        Services.GetRequiredService<T>();

    public void ApplyConfigureServices(Action<IServiceCollection> configure)
    {
        ThrowIfBuilt();
        configure(_services);
    }

    public void Replace<TService>(TService instance) where TService : class
    {
        ThrowIfBuilt();
        _services.Replace(ServiceDescriptor.Singleton(instance));
    }

    public void ApplyUser(FakeUserContext userContext)
    {
        ThrowIfBuilt();
        UserContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _services.Replace(ServiceDescriptor.Singleton<IUserContext>(userContext));
    }

    public void ApplyRateLimit(Action<RateLimitOptions> configure)
    {
        ThrowIfBuilt();
        var options = TestOptions.RateLimits(configure);
        _services.Replace(ServiceDescriptor.Singleton(Options.Create(options)));
    }

    public void ApplyGoogleOAuth(Action<GoogleOAuthSettings> configure)
    {
        ThrowIfBuilt();
        var settings = TestOptions.GoogleOAuth(configure);
        _services.Replace(ServiceDescriptor.Singleton(Options.Create(settings)));
    }

    public void ApplyUnconfiguredGoogleOAuth()
    {
        ThrowIfBuilt();
        _services.Replace(ServiceDescriptor.Singleton(Options.Create(new GoogleOAuthSettings())));
    }

    public void ExhaustRateLimit(RateLimitedAction action, int permits = 1)
    {
        var limiter = RateLimiter;
        for (var i = 0; i < permits; i++)
        {
            limiter.EnsureAllowed(action, UserContext.Current);
        }
    }

    protected T Track<T>(T disposable) where T : IDisposable => _ownedDisposables.Track(disposable);

    protected void ThrowIfBuilt()
    {
        if (_provider is not null)
        {
            throw new InvalidOperationException(
                "Cannot modify test services after the container has already been built.");
        }
    }

    private void RegisterDefaults()
    {
        _services.AddSingleton<TimeProvider>(Clock);
        _services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        _services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        _services.AddMemoryCache();
        _services.AddSingleton(DataProtection);

        _services.AddSingleton(Options.Create(TestOptions.GoogleOAuth()));
        _services.AddSingleton(Options.Create(TestOptions.DisabledRateLimits()));
        _services.AddSingleton(Options.Create(TestOptions.Access()));
        _services.AddSingleton(Options.Create(TestOptions.Workspace()));
        _services.AddSingleton(Workspace.Workspace.Limits);

        _services.AddSingleton<ActionRateLimiter>();
        _services.AddSingleton<UserRefreshLockRegistry>();
        _services.AddSingleton<IOAuthFlowProtector>(sp =>
            new OAuthFlowProtector(sp.GetRequiredService<IDataProtectionProvider>(), sp.GetRequiredService<TimeProvider>()));

        _services.AddSingleton<IYoutubeDownloader>(Downloader);
        _services.AddSingleton<IYoutubeMusicService>(YoutubeMusicService);
        _services.AddSingleton<IYoutubeTracksStore>(YoutubeTracksStore);
        _services.AddSingleton<IGoogleTokenService>(GoogleTokenService);
        _services.AddSingleton<ITokenStorageService>(TokenStorage);
        _services.AddSingleton<INextPageTokenService>(NextPageTokens);

        _services.AddSingleton<IUserContext>(UserContext);
        _services.AddSingleton<IUserWorkspace>(Workspace.Workspace);
        _services.AddSingleton(Workspace.AudioService);
        _services.AddSingleton(AntiforgeryToken);
        _services.AddSingleton<NavigationManager>(Navigation);
        _services.AddSingleton<IJSRuntime>(JsRuntime);

        _services.AddScoped<ITokenProvider, GoogleTokenProvider>();
        _services.AddScoped<IOAuthService, GoogleOAuthService>();
        _services.AddScoped<AudioUploadService>();
        _services.AddScoped<CutterService>();
        _services.AddSingleton<OAuthCallbackHandler>();

        _services.AddTransient<HomeViewModel>();
        _services.AddTransient<CutterViewModel>();
        _services.AddTransient<YoutubeMusicViewModel>();
        _services.AddTransient<AudioPlayerViewModel>();
        _services.AddTransient<LayoutViewModel>();
    }

    private IServiceScope EnsureScope()
    {
        if (_scope is not null)
        {
            return _scope;
        }

        _provider = _services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });
        _scope = _provider.CreateScope();
        return _scope;
    }

    public virtual void Dispose()
    {
        _scope?.Dispose();
        _scope = null;
        _provider?.Dispose();
        _provider = null;
        _ownedDisposables.Dispose();
    }

    public virtual async ValueTask DisposeAsync()
    {
        if (_scope is IAsyncDisposable asyncScope)
        {
            await asyncScope.DisposeAsync();
        }
        else
        {
            _scope?.Dispose();
        }

        _scope = null;

        if (_provider is not null)
        {
            await _provider.DisposeAsync();
            _provider = null;
        }

        _ownedDisposables.Dispose();
    }
}
