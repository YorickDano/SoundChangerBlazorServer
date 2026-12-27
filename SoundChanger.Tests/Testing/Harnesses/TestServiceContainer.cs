using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Options;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Services.OAuth;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.Testing.Harnesses;

/// <summary>
/// Lightweight DI-backed test container pre-populated with safe, deterministic test defaults.
/// Resolving services and ViewModels through DI prevents constructor changes from cascading
/// across unit tests and guarantees deterministic disposal of all owned resources.
/// </summary>
internal class TestServiceContainer : IDisposable, IAsyncDisposable
{
    private readonly ServiceCollection _services = new();
    private readonly DisposableBag _ownedDisposables = new();
    private ServiceProvider? _provider;
    private IServiceScope? _scope;
    private CancellationTokenSource? _jobWorkerCts;
    private Task? _jobWorkerTask;

    public TestServiceContainer(
        FakeTimeProvider? clock = null,
        AudioLimitsOptions? audioLimits = null,
        FakeYoutubeDownloader? downloader = null)
    {
        Clock = clock ?? TestClock.Create();
        Downloader = downloader ?? new FakeYoutubeDownloader();
        Workspace = Track(new TestWorkspace(
            limits: audioLimits,
            downloader: Downloader,
            clock: Clock));
        UserContext = FakeUserContext.Guest(Workspace.WorkspaceKey);
        Navigation = new FakeNavigationManager();
        JsRuntime = new FakeJsRuntime();
        YoutubeMusicService = new FakeYoutubeMusicService();
        OAuthTokenStore = new FakeOAuthTokenStore();
        PresetStore = new FakeAudioPresetStore();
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
    public FakeOAuthTokenStore OAuthTokenStore { get; }
    public FakeAudioPresetStore PresetStore { get; }
    public CircuitAntiforgeryToken AntiforgeryToken { get; }
    public IDataProtectionProvider DataProtection { get; }

    public IServiceProvider Services => EnsureScope().ServiceProvider;

    public ActionRateLimiter RateLimiter => GetRequiredService<ActionRateLimiter>();

    public T GetRequiredService<T>() where T : notnull =>
        Services.GetRequiredService<T>();

    public void Replace<TService>(TService instance) where TService : class
    {
        ThrowIfBuilt();
        _services.Replace(ServiceDescriptor.Singleton(instance));
    }

    public void ExhaustRateLimit(RateLimitedAction action, int permits = 1)
    {
        var limiter = RateLimiter;
        for (var i = 0; i < permits; i++)
        {
            limiter.EnsureAllowed(action, UserContext.Current);
        }
    }

    internal void ApplyConfigureServices(Action<IServiceCollection> configure)
    {
        ThrowIfBuilt();
        configure(_services);
    }

    internal void ApplyUser(FakeUserContext userContext)
    {
        ThrowIfBuilt();
        UserContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _services.Replace(ServiceDescriptor.Singleton<IUserContext>(userContext));
    }

    internal void ApplyRateLimit(Action<RateLimitOptions> configure)
    {
        ThrowIfBuilt();
        var options = TestOptions.RateLimits(configure);
        _services.Replace(ServiceDescriptor.Singleton(Options.Create(options)));
    }

    internal void ApplyUnconfiguredGoogleOAuth()
    {
        ThrowIfBuilt();
        _services.Replace(ServiceDescriptor.Singleton(Options.Create(new GoogleOAuthOptions())));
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
        _services.AddSingleton(DataProtection);

        _services.AddSingleton(Options.Create(TestOptions.GoogleOAuth()));
        _services.AddSingleton(Options.Create(TestOptions.DisabledRateLimits()));
        _services.AddSingleton(Options.Create(TestOptions.Access()));
        _services.AddSingleton(Options.Create(TestOptions.Workspace()));
        _services.AddSingleton(Workspace.UserWorkspace.Limits);
        _services.AddSingleton<AudioJobScheduler>();
        _services.AddSingleton(sp => new AudioJobQueue(
            sp.GetRequiredService<AudioLimitsOptions>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<AudioJobQueue>>()));

        _services.AddSingleton<ActionRateLimiter>();

        _services.AddSingleton<IYoutubeDownloader>(Downloader);
        _services.AddSingleton<IYoutubeMusicService>(YoutubeMusicService);
        _services.AddSingleton<IOAuthTokenStore>(OAuthTokenStore);
        _services.AddSingleton<IAudioPresetStore>(PresetStore);

        _services.AddSingleton<IUserContext>(UserContext);
        _services.AddSingleton<IUserWorkspace>(Workspace.UserWorkspace);
        _services.AddSingleton(Workspace.AudioService);
        _services.AddSingleton(AntiforgeryToken);
        _services.AddSingleton<NavigationManager>(Navigation);
        _services.AddSingleton<IJSRuntime>(JsRuntime);

        _services.AddSingleton<GoogleAccessTokenProvider>();
        _services.AddSingleton<WaveformPeaksService>();
        _services.AddSingleton<YoutubeConnectionService>();

        _services.AddTransient<StudioViewModel>();
        _services.AddTransient<CutterViewModel>();
        _services.AddScoped<SignInNavigation>();
        _services.AddScoped<StudioPresetService>();
        _services.AddScoped<PlayerDockState>();
        _services.AddTransient<YoutubeMusicViewModel>();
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

        var jobQueue = _provider.GetRequiredService<AudioJobQueue>();
        _jobWorkerCts = new CancellationTokenSource();
        _jobWorkerTask = Task.Run(() => jobQueue.RunAsync(_jobWorkerCts.Token));

        return _scope;
    }

    public AudioJobQueue JobQueue => GetRequiredService<AudioJobQueue>();

    public virtual void Dispose()
    {
        StopJobWorker();
        _scope?.Dispose();
        _scope = null;
        _provider?.Dispose();
        _provider = null;
        _ownedDisposables.Dispose();
    }

    public virtual async ValueTask DisposeAsync()
    {
        await StopJobWorkerAsync();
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

    private void StopJobWorker()
    {
        var cts = Interlocked.Exchange(ref _jobWorkerCts, null);
        var task = Interlocked.Exchange(ref _jobWorkerTask, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
            task?.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
        }
        finally
        {
            cts.Dispose();
        }
    }

    private async Task StopJobWorkerAsync()
    {
        var cts = Interlocked.Exchange(ref _jobWorkerCts, null);
        var task = Interlocked.Exchange(ref _jobWorkerTask, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            await cts.CancelAsync();
            if (task is not null)
            {
                await task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        catch
        {
        }
        finally
        {
            cts.Dispose();
        }
    }
}
