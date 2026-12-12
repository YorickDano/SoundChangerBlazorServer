using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Testing.Hosting;

internal sealed class WebAppFactoryOptions
{
    public string EnvironmentName { get; set; } = Environments.Development;
    public bool UseTestHeaderAuth { get; set; } = true;
    public bool DisableBackgroundCleanup { get; set; } = true;
    public Dictionary<string, string?> Configuration { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Action<IServiceCollection>? ConfigureTestServices { get; set; }
}

/// <summary>
/// Fully isolated in-process <see cref="WebApplicationFactory{TEntryPoint}"/> for SoundChanger.
/// Redirects audio storage and SQLite DB to a dedicated <see cref="TestDirectory"/>, replaces
/// DPAPI with <see cref="EphemeralDataProtectionProvider"/>, suppresses console log noise, and
/// substitutes external network dependencies with controllable fakes.
/// </summary>
internal sealed class SoundChangerWebAppFactory : WebApplicationFactory<Program>
{
    private readonly TestDirectory _tempDirectory = new();
    private readonly WebAppFactoryOptions _options;
    private readonly string _databasePath;

    public SoundChangerWebAppFactory(Action<WebAppFactoryOptions>? configure = null)
    {
        _options = new WebAppFactoryOptions();
        configure?.Invoke(_options);

        AudioRootPath = _tempDirectory.SubDirectory("audio");
        _databasePath = _tempDirectory.File("test-cache.db");
    }

    public string AudioRootPath { get; }

    public FakeGoogleTokenService GoogleTokenService { get; } = new();

    public FakeYoutubeDownloader YoutubeDownloader { get; } = new();

    public HttpClient CreateNoRedirectClient(bool handleCookies = true) =>
        CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = handleCookies
        });

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(_options.EnvironmentName);
        builder.UseSetting("HttpsRedirection:Enabled", "false");
        builder.UseSetting("Storage:AudioPath", AudioRootPath);
        builder.UseSetting("Storage:DatabasePath", _databasePath);
        builder.UseSetting("DataProtection:KeysPath", _tempDirectory.SubDirectory("dp-keys"));

        foreach (var (key, value) in _options.Configuration)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            logging.SetMinimumLevel(LogLevel.Warning);
        });

        builder.ConfigureTestServices(services =>
        {
            // Fast, zero-disk ephemeral keys for in-process integration tests.
            services.RemoveAll<IDataProtectionProvider>();
            services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());

            if (_options.DisableBackgroundCleanup)
            {
                var cleanupDescriptors = services
                    .Where(d => d.ServiceType == typeof(IHostedService)
                                && (d.ImplementationType == typeof(WorkspaceIdleCleanupService)
                                    || d.ImplementationType == typeof(StorageJanitor)))
                    .ToList();
                foreach (var descriptor in cleanupDescriptors)
                {
                    services.Remove(descriptor);
                }
            }

            services.Replace(ServiceDescriptor.Singleton<IGoogleTokenService>(GoogleTokenService));
            services.Replace(ServiceDescriptor.Singleton<IYoutubeDownloader>(YoutubeDownloader));

            if (_options.UseTestHeaderAuth)
            {
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestHeaderAuthHandler.SchemeName;
                    options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                })
                .AddScheme<AuthenticationSchemeOptions, TestHeaderAuthHandler>(
                    TestHeaderAuthHandler.SchemeName,
                    _ => { });
            }

            _options.ConfigureTestServices?.Invoke(services);
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        SqliteTestDatabase.ClearPool(_databasePath);
        _tempDirectory.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            SqliteTestDatabase.ClearPool(_databasePath);
            _tempDirectory.Dispose();
        }
    }
}
