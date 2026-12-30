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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Utils;

namespace SoundChanger.Tests.Testing.Hosting;

internal sealed class WebAppFactoryOptions
{
    public string EnvironmentName { get; set; } = Environments.Production;
    public bool UseTestHeaderAuth { get; set; } = true;
    public bool DisableBackgroundCleanup { get; set; } = true;
    public Dictionary<string, string?> Configuration { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Action<IServiceCollection>? ConfigureTestServices { get; set; }
}

/// <summary>
/// Fully isolated in-process <see cref="WebApplicationFactory{TEntryPoint}"/> for SoundChanger.
/// Redirects audio storage and SQLite DB to a dedicated <see cref="TestDirectory"/>, replaces
/// the disk key ring with <see cref="EphemeralDataProtectionProvider"/>, suppresses console log
/// noise, and substitutes external network dependencies with controllable fakes.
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
        _databasePath = _tempDirectory.GetFilePath("test-cache.db");
        ClientOptions.BaseAddress = new Uri("https://localhost");
    }

    public string AudioRootPath { get; }

    public FakeYoutubeDownloader YoutubeDownloader { get; } = new();

    public FakeYoutubeCatalog YoutubeCatalog { get; } = new();

    public HttpClient CreateNoRedirectClient(bool handleCookies = true) =>
        CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = ClientOptions.BaseAddress,
            AllowAutoRedirect = false,
            HandleCookies = handleCookies
        });

    public bool IsDevelopment =>
        string.Equals(_options.EnvironmentName, Environments.Development, StringComparison.OrdinalIgnoreCase);

    public string CreateAuthCookie(string userId, string email, DateTimeOffset authTime)
    {
        var cookieOptions = Services
            .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);

        var principal = TestUsers.Authenticated(userId, email,
            authenticationType: CookieAuthenticationDefaults.AuthenticationScheme, authTime: authTime);
        var ticket = new AuthenticationTicket(
            principal,
            new AuthenticationProperties { IssuedUtc = authTime, ExpiresUtc = authTime.AddDays(7) },
            CookieAuthenticationDefaults.AuthenticationScheme);

        var protectedTicket = cookieOptions.TicketDataFormat.Protect(ticket);
        return $"{AuthConstants.GetAuthCookieName(IsDevelopment)}={protectedTicket}";
    }

    public string ReadGuestWorkspaceKey(HttpResponseMessage response)
    {
        var dpProvider = Services.GetRequiredService<IDataProtectionProvider>();
        var protector = dpProvider
            .CreateProtector(AuthConstants.GuestWorkspaceCookieProtectorPurpose)
            .ToTimeLimitedDataProtector();
        var cookieName = AuthConstants.GetGuestWorkspaceCookieName(IsDevelopment);
        var (_, rawCookie) = HttpClientTestExtensions.ParseSetCookie(response, $"{cookieName}=");
        return protector.Unprotect(rawCookie);
    }

    public async Task<string> SeedWorkspaceFileAsync(
        string workspaceKey,
        string fileName,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        var storage = Services.GetRequiredService<AudioStorageOptions>();
        var dir = Path.Combine(storage.RootPath, workspaceKey);
        Directory.CreateDirectory(dir);
        var fullPath = Path.Combine(dir, fileName);
        await File.WriteAllBytesAsync(fullPath, content, cancellationToken);
        return fullPath;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(_options.EnvironmentName);
        builder.UseStaticWebAssets();
        builder.UseSetting("HttpsRedirection:Enabled", "false");
        builder.UseSetting("DataProtection:RequireCertificate", "false");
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
                                && d.ImplementationType == typeof(StorageCleanupWorker))
                    .ToList();
                foreach (var descriptor in cleanupDescriptors)
                {
                    services.Remove(descriptor);
                }
            }

            services.Replace(ServiceDescriptor.Singleton<IYoutubeCatalog>(YoutubeCatalog));
            services.Replace(ServiceDescriptor.Singleton<IYoutubeDownloader>(YoutubeDownloader));
            services.Replace(ServiceDescriptor.Singleton(sp => new ExternalToolsStatus(
                sp.GetRequiredService<SoundChanger.Infrastructure.Options.ExternalToolsOptions>(),
                sp.GetRequiredService<TimeProvider>(),
                static (_, _, _, _) => Task.FromResult(true),
                sp.GetRequiredService<ILogger<ExternalToolsStatus>>())));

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
        JsRuntimeExtensions.ConfigureLoggerFactory(NullLoggerFactory.Instance);
        TestSqliteDatabase.ClearPool(_databasePath);
        _tempDirectory.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            JsRuntimeExtensions.ConfigureLoggerFactory(NullLoggerFactory.Instance);
            TestSqliteDatabase.ClearPool(_databasePath);
            _tempDirectory.Dispose();
        }
    }
}
