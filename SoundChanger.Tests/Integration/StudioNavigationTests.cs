using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using SoundChanger.Core.Models;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Integration;

[TestCategory(TestCategory.Integration)]
public class StudioNavigationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StudioLink_OnlyInitialPageLoadRequiresConfirmation(bool direct)
    {
        const string videoId = "abcdefghijk";
        const string track = "/" + videoId;
        await using var harness = AppServices(direct ? track : "/youtubemusic");
        harness.Downloader.WithDownloadResult(
            new YoutubeVideo { Id = videoId, Title = "Studio link" },
            AudioTestFiles.WriteWave(harness.Workspace.RootPath, "track.wav", seconds: 0.5));
        var renderer = harness.GetRequiredService<HtmlRenderer>();
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var app = await renderer.RenderComponentAsync<App>();
            if (!direct)
            {
                Assert.Contains("Listen now", app.ToHtmlString());
                Assert.DoesNotContain("/auth/youtube/connect", app.ToHtmlString());
                harness.Navigation.FollowLink(track);
            }

            Assert.Equal(direct, app.ToHtmlString().Contains("Load this YouTube track into the Studio?"));
            Assert.Equal(direct ? 0 : 1, harness.Downloader.DownloadCalls);
        });
    }

    [Fact]
    public async Task SessionEnded_RemovesAccountControlsAndRequestsFullReload()
    {
        var provider = FakeAuthStateProvider.ForPrincipal(TestUsers.Authenticated());
        await using var harness = AppServices("/youtubemusic", provider);
        var renderer = harness.GetRequiredService<HtmlRenderer>();
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(App.AntiforgeryToken)] = "test-token"
            });
            var app = await renderer.RenderComponentAsync<App>(parameters);
            var html = app.ToHtmlString();
            var connectForms = html.Split("<form method=\"post\" action=\"/auth/youtube/connect\">").Skip(1).ToArray();
            Assert.NotEmpty(connectForms);
            Assert.All(connectForms, form =>
                Assert.Contains("name=\"__RequestVerificationToken\" value=\"test-token\"", form.Split("</form>")[0]));

            provider.SetPrincipal(TestUsers.Guest());

            Assert.True(harness.Navigation.LastForceLoad);
            Assert.DoesNotContain("/auth/youtube/connect", app.ToHtmlString());
            Assert.DoesNotContain("/auth/logout", app.ToHtmlString());
        });
    }

    private static TestServiceContainer AppServices(string path, FakeAuthStateProvider? provider = null)
    {
        var harness = new TestServiceContainer();
        harness.Navigation.NavigateTo(path);
        return harness.ConfigureServices(services =>
        {
            services.AddRouting();
            services.AddSupplyValueFromQueryProvider();
            services.AddSingleton(Substitute.For<INavigationInterception>());
            services.AddSingleton(Substitute.For<IScrollToLocationHash>());
            services.AddSingleton<AuthenticationStateProvider>(
                provider ?? FakeAuthStateProvider.ForPrincipal(TestUsers.Guest(harness.Workspace.WorkspaceKey)));
            services.AddScoped<CircuitUserContext>();
            services.AddScoped<IUserContext>(sp => sp.GetRequiredService<CircuitUserContext>());
            services.AddScoped<CircuitAdmission>();
            services.AddScoped<CircuitNavigationState>();
            services.AddScoped<HtmlRenderer>();
        });
    }
}
