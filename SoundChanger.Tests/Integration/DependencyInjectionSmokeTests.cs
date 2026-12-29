using Google.Apis.Auth.OAuth2.Flows;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using SoundChanger.Tests.Testing.Hosting;
using NSubstitute;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.DependencyInjection;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Services.OAuth;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.Integration;

[TestCategory(TestCategory.Integration)]
public class DependencyInjectionSmokeTests
{
    [Theory]
    [InlineData("not-an-origin")]
    [InlineData("ws://app.example")]
    [InlineData("https://app.example/private")]
    [InlineData("https://app.example/private/..")]
    [InlineData("https://app.example/%2e")]
    [InlineData(@"https://app.example\private\..")]
    [InlineData("https://user@app.example")]
    [InlineData("https://app.example?query")]
    public void InvalidWebSocketAllowedOrigin_FailsOnStart(string origin)
    {
        using var factory = new SoundChangerWebAppFactory(o =>
            o.Configuration["WebSockets:AllowedOrigins:0"] = origin);
        var error = Assert.Throws<OptionsValidationException>(() => _ = factory.Services);
        Assert.Contains("WebSockets:AllowedOrigins:0", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OpenSignIn_InProduction_LogsWarning()
    {
        using var dir = new TestDirectory();
        var keys = dir.SubDirectory("legacy-keys");
        DataProtectionProvider.Create(new DirectoryInfo(keys)).CreateProtector("legacy").Protect("test");

        var provider = Substitute.For<ILoggerProvider>();
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        provider.CreateLogger(Arg.Any<string>()).Returns(logger);
        using var factory = new SoundChangerWebAppFactory(o =>
        {
            o.EnvironmentName = Environments.Production;
            o.Configuration["Google:ClientId"] = "test";
            o.Configuration["Google:ClientSecret"] = "test";
            o.Configuration["DataProtection:KeysPath"] = keys;
            o.Configuration["DataProtection:CertificatePath"] = TestCertificate.WritePfx(dir);
            o.Configuration["DataProtection:CertificatePassword"] = TestCertificate.Password;
            o.ConfigureTestServices = services => services.AddSingleton(provider);
        });

        using var client = factory.CreateNoRedirectClient();

        var warnings = logger.ReceivedCalls().Select(call => call.GetArguments())
            .Where(args => args.Length == 5 && args[0] is LogLevel.Warning)
            .Select(args => args[2]?.ToString() ?? "");
        Assert.Contains(warnings, line => line.Contains("1 Data Protection keys are stored unencrypted", StringComparison.Ordinal));
        Assert.Contains(warnings, line => line.Contains("Access:AllowedEmails", StringComparison.Ordinal));
        Assert.Contains(warnings, line => line.Contains("Plain-HTTP Production", StringComparison.Ordinal));
    }

    [Fact]
    public void Production_GoogleConfigured_WildcardAllowedHosts_LogsWarning()
    {
        using var dir = new TestDirectory();
        var provider = Substitute.For<ILoggerProvider>();
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        provider.CreateLogger(Arg.Any<string>()).Returns(logger);
        using var factory = new SoundChangerWebAppFactory(o =>
        {
            o.EnvironmentName = Environments.Production;
            o.Configuration["AllowedHosts"] = "*";
            o.Configuration["Google:ClientId"] = "test";
            o.Configuration["Google:ClientSecret"] = "test";
            o.Configuration["DataProtection:CertificatePath"] = TestCertificate.WritePfx(dir);
            o.Configuration["DataProtection:CertificatePassword"] = TestCertificate.Password;
            o.ConfigureTestServices = services => services.AddSingleton(provider);
        });

        using var _ = factory.CreateNoRedirectClient();

        var warnings = logger.ReceivedCalls().Select(call => call.GetArguments())
            .Where(args => args.Length == 5 && args[0] is LogLevel.Warning)
            .Select(args => args[2]?.ToString() ?? "");
        Assert.Contains(warnings, line => line.Contains("AllowedHosts is '*' or empty", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ExternalTools:FFmpegPath")]
    [InlineData("ExternalTools:YtDlpPath")]
    public void DeprecatedExternalToolPathKeys_LogsStartupWarning(string deprecatedKey)
    {
        var provider = Substitute.For<ILoggerProvider>();
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        provider.CreateLogger(Arg.Any<string>()).Returns(logger);
        using var factory = new SoundChangerWebAppFactory(o =>
        {
            o.Configuration[deprecatedKey] = "/opt/custom/tool";
            o.ConfigureTestServices = services => services.AddSingleton(provider);
        });

        using var _ = factory.CreateNoRedirectClient();

        var warnings = logger.ReceivedCalls().Select(call => call.GetArguments())
            .Where(args => args.Length == 5 && args[0] is LogLevel.Warning)
            .Select(args => args[2]?.ToString() ?? "");
        Assert.Contains(warnings, line => line.Contains("ExternalTools:YtDlpPath and ExternalTools:FFmpegPath are no longer supported", StringComparison.Ordinal));
    }

    [Fact]
    public void AddSoundChanger_BuildsValidContainerAndResolvesAllViewModelsAndCoreServices()
    {
        using var dir = new TestDirectory();
        using var provider = BuildProvider(dir, dbFileName: "di-smoke.db", includeGoogleCredentials: true);

        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;

        Assert.NotNull(sp.GetRequiredService<IUserWorkspaceManager>());
        Assert.NotNull(sp.GetRequiredService<IUserWorkspace>());
        Assert.NotNull(sp.GetRequiredService<AudioService>());
        Assert.NotNull(sp.GetRequiredService<IYoutubeCatalog>());
        Assert.NotNull(sp.GetRequiredService<IYoutubeDownloader>());
        Assert.NotNull(sp.GetRequiredService<IAuthorizationCodeFlow>());
        Assert.NotNull(sp.GetRequiredService<GoogleAccessTokenProvider>());
        Assert.NotNull(sp.GetRequiredService<IOAuthTokenStore>());
        Assert.NotNull(sp.GetRequiredService<IAudioPresetStore>());
        Assert.NotNull(sp.GetRequiredService<StudioPresetService>());
        Assert.NotNull(sp.GetRequiredService<YoutubeConnectionService>());
        Assert.NotNull(sp.GetRequiredService<ActionRateLimiter>());
        Assert.NotNull(sp.GetRequiredService<CircuitLimiter>());
        Assert.False(sp.GetRequiredService<CircuitAdmission>().IsRejected);
        Assert.NotNull(sp.GetRequiredService<WaveformPeaksService>());

        // IDisposable page ViewModels are instantiated via ActivatorUtilities so the circuit scope does not retain them.
        Assert.Null(sp.GetService<StudioViewModel>());
        Assert.Null(sp.GetService<CutterViewModel>());
        Assert.Null(sp.GetService<YoutubeMusicViewModel>());

        using var studioVm = ActivatorUtilities.CreateInstance<StudioViewModel>(sp);
        using var cutterVm = ActivatorUtilities.CreateInstance<CutterViewModel>(sp);
        using var ytVm = ActivatorUtilities.CreateInstance<YoutubeMusicViewModel>(sp);
        Assert.NotNull(studioVm);
        Assert.NotNull(cutterVm);
        Assert.NotNull(ytVm);
    }

    [Fact]
    public void AuthStateProvider_IsRevalidating_AndSameInstanceAsHostEnvironmentProvider()
    {
        using var factory = new SoundChangerWebAppFactory();
        using var scope = factory.Services.CreateScope();

        var authProvider = scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        var hostProvider = scope.ServiceProvider.GetRequiredService<IHostEnvironmentAuthenticationStateProvider>();

        Assert.IsType<SessionRevalidatingAuthStateProvider>(authProvider);
        Assert.Same(authProvider, hostProvider);
    }

    [Fact]
    public void DisposingCircuitScope_DoesNotDisposeSharedUserWorkspaceOrUnsubscribeChanged()
    {
        using var dir = new TestDirectory();
        using var provider = BuildProvider(dir, dbFileName: "di-workspace.db", includeGoogleCredentials: false);

        IUserWorkspace sharedWorkspace;
        using (var firstScope = provider.CreateScope())
        {
            sharedWorkspace = firstScope.ServiceProvider.GetRequiredService<IUserWorkspace>();
            Assert.False(sharedWorkspace is IDisposable);
        }

        var storageNotifications = 0;
        sharedWorkspace.Changed += () => Interlocked.Increment(ref storageNotifications);

        var track = sharedWorkspace.AudioService.AddTrack(TestAudioData.Metadata("after-reload", sizeBytes: 1024));
        Assert.True(storageNotifications >= 1);

        var beforeDelete = storageNotifications;
        sharedWorkspace.AudioService.DeleteTrack(track.Id);
        Assert.True(storageNotifications > beforeDelete);
    }

    [Fact]
    public async Task Startup_InitializesDatabaseEagerly()
    {
        using var db = new TestSqliteDatabase("eager-init.db");
        var ct = TestContext.Current.CancellationToken;

        using var factory = new SoundChangerWebAppFactory(o =>
        {
            o.Configuration["Storage:DatabasePath"] = db.DatabasePath;
        });

        // Accessing Services triggers host startup without hitting any endpoint that touches SQLite.
        var hostedServices = factory.Services.GetServices<IHostedService>().ToList();
        Assert.IsType<SqliteDatabaseInitializer>(hostedServices.First(s => s is SqliteDatabaseInitializer or OAuthTokenMaintenanceService));

        Assert.True(File.Exists(db.DatabasePath));
        Assert.Equal(SqliteDatabase.CurrentSchemaVersion, await db.GetUserVersionAsync(ct));
    }

    [Fact]
    public void Startup_CorruptDatabaseFile_FailsToStart()
    {
        using var db = new TestSqliteDatabase("corrupt.db");
        db.Directory.WriteText("corrupt.db", "not a sqlite database");

        using var factory = new SoundChangerWebAppFactory(o =>
        {
            o.Configuration["Storage:DatabasePath"] = db.DatabasePath;
        });

        Assert.ThrowsAny<SqliteException>(() => _ = factory.Services);
    }

    [Fact]
    public void CircuitOptions_DetailedErrors_BoundFromConfiguration()
    {
        using var factory = new SoundChangerWebAppFactory(o =>
        {
            o.Configuration["DetailedErrors"] = "true";
        });

        var options = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Components.Server.CircuitOptions>>().Value;
        Assert.True(options.DetailedErrors);
    }

    [Fact]
    public void AddSoundChanger_DoesNotCreateDirectories()
    {
        using var dir = new TestDirectory();
        var audioPath = Path.Combine(dir.RootPath, "uncreated-audio");
        var keysPath = Path.Combine(dir.RootPath, "uncreated-keys");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:AudioPath"] = audioPath,
                ["Storage:DatabasePath"] = dir.GetFilePath("no-mkdir.db"),
                ["DataProtection:KeysPath"] = keysPath
            })
            .Build();

        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(dir.RootPath);
        env.EnvironmentName.Returns(Environments.Development);
        env.ContentRootFileProvider.Returns(new NullFileProvider());

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRouting();
        services.AddSingleton<IHostEnvironment>(env);
        services.AddSoundChanger(config, env);

        Assert.False(Directory.Exists(audioPath));
        Assert.False(Directory.Exists(keysPath));
    }

    private static ServiceProvider BuildProvider(
        TestDirectory dir,
        string dbFileName,
        bool includeGoogleCredentials)
    {
        var values = new Dictionary<string, string?>
        {
            ["Storage:AudioPath"] = dir.SubDirectory("audio"),
            ["Storage:DatabasePath"] = dir.GetFilePath(dbFileName),
            ["DataProtection:KeysPath"] = dir.SubDirectory("dp-keys")
        };

        if (includeGoogleCredentials)
        {
            values["Google:ClientId"] = "test-id";
            values["Google:ClientSecret"] = "test-secret";
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(dir.RootPath);
        env.EnvironmentName.Returns(Environments.Development);
        env.ContentRootFileProvider.Returns(new NullFileProvider());

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRouting();
        services.AddSingleton<IHostEnvironment>(env);
        services.AddSoundChanger(config, env);

        var guestPrincipal = TestUsers.Guest();
        services.Replace(ServiceDescriptor.Scoped<AuthenticationStateProvider>(_ =>
            FakeAuthStateProvider.ForPrincipal(guestPrincipal)));
        services.Replace(ServiceDescriptor.Scoped<NavigationManager>(_ => new FakeNavigationManager()));
        services.Replace(ServiceDescriptor.Scoped<IJSRuntime>(_ => new FakeJsRuntime()));

        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });
    }
}
