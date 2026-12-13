using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.JSInterop;
using NSubstitute;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.DependencyInjection;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Services.Interfaces;
using SoundChangerBlazorServer.Services.OAuth;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.Integration;

[TestCategory(TestCategory.Integration)]
public class DependencyInjectionSmokeTests
{
    [Fact]
    public void AddSoundChanger_BuildsValidContainerAndResolvesAllViewModelsAndCoreServices()
    {
        using var dir = new TestDirectory();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:AudioPath"] = dir.SubDirectory("audio"),
                ["Storage:DatabasePath"] = dir.GetFilePath("di-smoke.db"),
                ["DataProtection:KeysPath"] = dir.SubDirectory("dp-keys"),
                ["Google:ClientId"] = "test-id",
                ["Google:ClientSecret"] = "test-secret"
            })
            .Build();

        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(dir.RootPath);
        env.EnvironmentName.Returns(Environments.Development);
        env.ContentRootFileProvider.Returns(new NullFileProvider());

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRouting();
        services.AddSoundChanger(config, env);

        // Provide Blazor circuit services normally registered by AddServerSideBlazor.
        services.Replace(ServiceDescriptor.Scoped<AuthenticationStateProvider>(_ =>
            FakeAuthStateProvider.ForPrincipal(TestUsers.Guest())));
        services.Replace(ServiceDescriptor.Scoped<NavigationManager>(_ => new FakeNavigationManager()));
        services.Replace(ServiceDescriptor.Scoped<IJSRuntime>(_ => new FakeJsRuntime()));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;

        Assert.NotNull(sp.GetRequiredService<IUserWorkspaceManager>());
        Assert.NotNull(sp.GetRequiredService<IUserWorkspace>());
        Assert.NotNull(sp.GetRequiredService<IAudioService>());
        Assert.NotNull(sp.GetRequiredService<IYoutubeDownloader>());
        Assert.NotNull(sp.GetRequiredService<IYoutubeMusicService>());
        Assert.NotNull(sp.GetRequiredService<IGoogleOAuthClient>());
        Assert.NotNull(sp.GetRequiredService<IGoogleAccessTokenProvider>());
        Assert.NotNull(sp.GetRequiredService<IOAuthTokenStore>());
        Assert.NotNull(sp.GetRequiredService<IYoutubeTracksStore>());
        Assert.NotNull(sp.GetRequiredService<IUserStore>());
        Assert.NotNull(sp.GetRequiredService<YoutubeOAuthFlowService>());
        Assert.NotNull(sp.GetRequiredService<ActionRateLimiter>());
        Assert.NotNull(sp.GetRequiredService<AudioUploadService>());
        Assert.NotNull(sp.GetRequiredService<CutterService>());
        Assert.NotNull(sp.GetRequiredService<IAudioCleaner>());

        // All ViewModels must resolve cleanly.
        Assert.NotNull(sp.GetRequiredService<LayoutViewModel>());
        Assert.NotNull(sp.GetRequiredService<StudioViewModel>());
        Assert.NotNull(sp.GetRequiredService<CutterViewModel>());
        Assert.NotNull(sp.GetRequiredService<StudioPlayerDockViewModel>());
        using var ytVm = sp.GetRequiredService<YoutubeMusicViewModel>();
        Assert.NotNull(ytVm);
    }
}
