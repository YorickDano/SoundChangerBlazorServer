using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChanger.Tests.Testing.Hosting;
using SoundChangerBlazorServer.DependencyInjection;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Testing.Harnesses;

/// <summary>
/// Lazy DI test host built on the real <see cref="ServiceCollectionExtensions.AddSoundChanger"/>
/// composition so unit and ViewModel tests exercise production lifetimes, options validation,
/// single-scheduler semantics, and <see cref="SqliteOAuthTokenStore"/>.
/// </summary>
internal sealed class TestServiceContainer : IAsyncDisposable, IDisposable
{
    private readonly TestDirectory _dir = new();
    private readonly string _databasePath;
    private readonly Dictionary<string, string?> _config;
    private readonly List<Action<IServiceCollection>> _mutations = [];
    private readonly List<object> _created = [];
    private string _environmentName = Environments.Production;
    private ServiceProvider? _root;
    private AsyncServiceScope _scope;
    private bool _hasScope;
    private CancellationTokenSource? _jobWorkerCts;
    private Task? _jobWorkerTask;

    public TestServiceContainer(FakeTimeProvider? clock = null)
    {
        Clock = clock ?? TestClock.Create();
        _databasePath = _dir.GetFilePath("test-cache.db");
        _config = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Storage:AudioPath"] = _dir.SubDirectory("audio"),
            ["Storage:DatabasePath"] = _databasePath,
            ["DataProtection:KeysPath"] = _dir.SubDirectory("dp-keys"),
            ["DataProtection:RequireCertificate"] = "false",
            ["RateLimits:Enabled"] = "false",
            ["Google:ClientId"] = "test-client-id",
            ["Google:ClientSecret"] = "test-client-secret"
        };
    }

    public FakeTimeProvider Clock { get; }
    public FakeUserContext User { get; private set; } = FakeUserContext.Guest();
    public FakeYoutubeDownloader Downloader { get; } = new();
    public FakeYoutubeCatalog Catalog { get; } = new();
    public FakeAudioPresetStore PresetStore { get; } = new();
    public FakeNavigationManager Navigation { get; } = new();
    public FakeJsRuntime JsRuntime { get; } = new();
    public IDataProtectionProvider DataProtection { get; } = new EphemeralDataProtectionProvider();

    public IUserWorkspace Workspace => Get<IUserWorkspace>();
    public AudioJobQueue JobQueue => Get<AudioJobQueue>();
    public ActionRateLimiter RateLimiter => Get<ActionRateLimiter>();
    public IServiceProvider Services => Scope;

    public T Get<T>() where T : notnull => Scope.GetRequiredService<T>();

    public T Create<T>(params object[] args) where T : class
    {
        var instance = ActivatorUtilities.CreateInstance<T>(Scope, args);
        _created.Add(instance);
        return instance;
    }

    public AsyncServiceScope CreateScope()
    {
        _root ??= Build();
        return _root.CreateAsyncScope();
    }

    public TestServiceContainer WithEnvironment(string environmentName)
    {
        ThrowIfBuilt();
        _environmentName = environmentName;
        return this;
    }

    public TestServiceContainer WithUser(FakeUserContext user)
    {
        ThrowIfBuilt();
        User = user ?? throw new ArgumentNullException(nameof(user));
        return this;
    }

    public TestServiceContainer WithConfig(string key, string? value)
    {
        ThrowIfBuilt();
        _config[key] = value;
        return this;
    }

    public TestServiceContainer Configure<TOptions>(Action<TOptions> configure) where TOptions : class
    {
        ThrowIfBuilt();
        _mutations.Add(s => s.PostConfigure(configure));
        return this;
    }

    public TestServiceContainer WithRateLimit(Action<RateLimitOptions> configure) =>
        WithConfig("RateLimits:Enabled", "true").Configure(configure);

    public TestServiceContainer WithUnconfiguredGoogleOAuth() =>
        WithConfig("Google:ClientId", null).WithConfig("Google:ClientSecret", null);

    public TestServiceContainer Replace<TService>(TService instance) where TService : class
    {
        ThrowIfBuilt();
        _mutations.Add(s => s.Replace(ServiceDescriptor.Singleton(instance)));
        return this;
    }

    public TestServiceContainer ConfigureServices(Action<IServiceCollection> configure)
    {
        ThrowIfBuilt();
        _mutations.Add(configure);
        return this;
    }

    public void ExhaustRateLimit(RateLimitedAction action, int permits = 1)
    {
        var limiter = RateLimiter;
        for (var i = 0; i < permits; i++)
        {
            limiter.EnsureAllowed(action, User.Current);
        }
    }

    public Task SeedOAuthTokensAsync(
        string userId,
        string accessToken,
        string? refreshToken = null,
        DateTimeOffset? expiresAtUtc = null,
        string? scopes = null,
        CancellationToken cancellationToken = default) =>
        Get<IOAuthTokenStore>().StoreTokensAsync(
            userId,
            accessToken,
            refreshToken,
            expiresAtUtc ?? Clock.GetUtcNow().AddHours(1),
            scopes,
            cancellationToken);

    private IServiceProvider Scope
    {
        get
        {
            _root ??= Build();
            return _scope.ServiceProvider;
        }
    }

    private ServiceProvider Build()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(_config).Build();
        var env = TestHost.CreateEnvironment(_dir.RootPath, _environmentName);
        var s = new ServiceCollection().AddLogging().AddRouting();
        s.AddSingleton<IHostEnvironment>(env);
        s.AddSoundChanger(cfg, env);
        s.RemoveAll<IHostedService>();

        s.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
        s.Replace(ServiceDescriptor.Singleton(DataProtection));
        s.Replace(ServiceDescriptor.Singleton<IYoutubeDownloader>(Downloader));
        s.Replace(ServiceDescriptor.Singleton<IYoutubeCatalog>(Catalog));
        s.Replace(ServiceDescriptor.Singleton<IAudioPresetStore>(PresetStore));

        s.Replace(ServiceDescriptor.Scoped<IUserContext>(_ => User));
        s.Replace(ServiceDescriptor.Scoped<AuthenticationStateProvider>(_ => FakeAuthStateProvider.Anonymous()));
        s.Replace(ServiceDescriptor.Scoped<NavigationManager>(_ => Navigation));
        s.Replace(ServiceDescriptor.Scoped<IJSRuntime>(_ => JsRuntime));

        foreach (var mutation in _mutations)
        {
            mutation(s);
        }

        var root = s.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        try
        {
            _scope = root.CreateAsyncScope();
            _hasScope = true;

            var jobQueue = root.GetRequiredService<AudioJobQueue>();
            _jobWorkerCts = new CancellationTokenSource();
            _jobWorkerTask = Task.Run(() => jobQueue.RunAsync(_jobWorkerCts.Token));
        }
        catch
        {
            if (_hasScope)
            {
                _scope.Dispose();
                _hasScope = false;
            }

            root.Dispose();
            throw;
        }

        return root;
    }

    private void ThrowIfBuilt()
    {
        if (_root is not null)
        {
            throw new InvalidOperationException(
                "Cannot modify test services after the container has already been built.");
        }
    }

    public void Dispose()
    {
        try
        {
            StopJobWorker();
            for (var i = _created.Count - 1; i >= 0; i--)
            {
                if (_created[i] is IDisposable disposable)
                {
                    disposable.Dispose();
                }
                else if (_created[i] is IAsyncDisposable asyncDisposable)
                {
                    asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }
        }
        finally
        {
            _created.Clear();
            CloseWorkspaces();

            if (_hasScope)
            {
                _scope.Dispose();
                _hasScope = false;
            }

            _root?.Dispose();
            _root = null;
            TestSqliteDatabase.ClearPool(_databasePath);
            _dir.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopJobWorkerAsync();
            for (var i = _created.Count - 1; i >= 0; i--)
            {
                if (_created[i] is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync();
                }
                else if (_created[i] is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }
        finally
        {
            _created.Clear();
            CloseWorkspaces();

            if (_hasScope)
            {
                await _scope.DisposeAsync();
                _hasScope = false;
            }

            if (_root is not null)
            {
                await _root.DisposeAsync();
                _root = null;
            }

            TestSqliteDatabase.ClearPool(_databasePath);
            _dir.Dispose();
        }
    }

    private void CloseWorkspaces()
    {
        if (_root?.GetService<IUserWorkspaceManager>() is not WorkspaceManager manager)
        {
            return;
        }

        List<UserWorkspace> snapshot;
        lock (manager.RegistryLock)
        {
            snapshot = [.. manager.All];
        }

        foreach (var workspace in snapshot)
        {
            workspace.Close(WorkspaceCloseReason.Shutdown);
        }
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
