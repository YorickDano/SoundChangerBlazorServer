using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using SoundChanger.Core.Models;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Utils;

namespace SoundChanger.Tests.Http;

public class StudioNavigationTests
{
    [Fact]
    public async Task StorageChip_ExcludesDownloadUntilRegistration()
    {
        await using var harness = AppServices("/");
        var ct = TestContext.Current.CancellationToken;
        var workspace = (UserWorkspace)harness.Workspace;
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Downloader.OnDownload = async (id, dir, token) =>
        {
            var path = AudioTestFiles.WriteWave(dir, "pending.wav", seconds: 2);
            written.SetResult();
            await release.Task.WaitAsync(token);
            return (new YoutubeTrack { Id = id, Title = "Pending" }, path);
        };

        var renderer = harness.Get<HtmlRenderer>();
        var download = workspace.AudioService.LoadYoutubeVideoAsync("abcdefghijk", ct);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                await written.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                var app = await renderer.RenderComponentAsync<AppRoutes>();
                var empty = Format.WorkspaceStorage(0, workspace.QuotaBytes);
                Assert.Contains(empty, app.ToHtmlString());

                release.SetResult();
                var track = await download;
                Assert.NotNull(track);
                var updated = Format.WorkspaceStorage(track.SizeBytes, workspace.QuotaBytes);
                Assert.NotEqual(empty, updated);

                // MainLayout re-renders via a fire-and-forget InvokeAsync on Workspace.Changed,
                // which can still be queued behind the awaited download continuation under CI load.
                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (!app.ToHtmlString().Contains(updated, StringComparison.Ordinal) && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(10, ct);
                }

                Assert.Contains(updated, app.ToHtmlString());
            }
            finally
            {
                release.TrySetResult();
                await download;
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StudioLink_OnlyInitialPageLoadRequiresConfirmation(bool direct)
    {
        const string videoId = "abcdefghijk";
        const string track = "/" + videoId;
        await using var harness = AppServices(direct ? track : "/youtubemusic");
        harness.Downloader.WithDownloadResult(
            new YoutubeTrack { Id = videoId, Title = "Studio link" },
            AudioTestFiles.WriteWave(harness.Workspace.RootPath, "track.wav", seconds: 0.5));
        var renderer = harness.Get<HtmlRenderer>();
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var app = await renderer.RenderComponentAsync<AppRoutes>();
            if (!direct)
            {
                Assert.Contains("Listen now", app.ToHtmlString());
                Assert.DoesNotContain("/auth/youtube/connect", app.ToHtmlString());
                harness.Navigation.FollowLink(track);
            }

            Assert.Equal(direct, app.ToHtmlString().Contains("Load this YouTube track into the Studio?"));
        });

        if (!direct)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (((UserWorkspace)harness.Workspace).HasActiveJobs && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
        }

        Assert.Equal(direct ? 0 : 1, harness.Downloader.DownloadCalls);
    }

    [Fact]
    public async Task SessionEnded_RemovesAccountControlsAndRequestsFullReload()
    {
        var provider = FakeAuthStateProvider.ForPrincipal(TestUsers.Authenticated());
        await using var harness = AppServices("/youtubemusic", provider);
        var renderer = harness.Get<HtmlRenderer>();
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(AppRoutes.AntiforgeryToken)] = "test-token"
            });
            var app = await renderer.RenderComponentAsync<AppRoutes>(parameters);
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

    [Fact]
    public async Task JobsPanel_HiddenWhenIdleAndVisibleWhenJobsExist()
    {
        await using var harness = AppServices("/");
        var track = harness.Workspace.AddWaveTrack("source.wav", seconds: 0.6);
        var renderer = harness.Get<HtmlRenderer>();

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var app = await renderer.RenderComponentAsync<AppRoutes>();
            Assert.DoesNotContain("jobs-pill", app.ToHtmlString());

            var handle = harness.JobQueue.EnqueueApplyEffects(
                (UserWorkspace)harness.Workspace,
                track,
                AudioEffectsSettings.Default with { OutputFormat = AudioOutputFormat.Wav });
            await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var updated = await renderer.RenderComponentAsync<AppRoutes>();
            Assert.Contains("jobs-pill", updated.ToHtmlString());
        });
    }

    [Fact]
    public async Task PlayerDock_PersistsAcrossNavigationAndCanBeClosedOffStudio()
    {
        await using var harness = AppServices("/");
        var track = harness.Workspace.AddWaveTrack("groove.wav", seconds: 1.0);
        var dock = harness.Get<PlayerDockState>();
        var renderer = harness.Get<HtmlRenderer>();

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var app = await renderer.RenderComponentAsync<AppRoutes>();
            var studioHtml = app.ToHtmlString();
            Assert.Contains("player-dock", studioHtml);
            Assert.Contains(track.Title, studioHtml);
            Assert.DoesNotContain("player-close-btn", studioHtml);

            // Navigate to YouTube Music: dock stays mounted with Close button and Studio link.
            harness.Navigation.FollowLink("/youtubemusic");
            var ytHtml = app.ToHtmlString();
            Assert.Contains("player-dock", ytHtml);
            Assert.Contains(track.Title, ytHtml);
            Assert.Contains("player-close-btn", ytHtml);

            // Closing the dock off-Studio hides it immediately.
            dock.DismissOffStudio();
            Assert.DoesNotContain("player-dock", app.ToHtmlString());

            // Returning to Studio brings the dock back without losing the track.
            harness.Navigation.FollowLink("/");
            var backHtml = app.ToHtmlString();
            Assert.Contains("player-dock", backHtml);
            Assert.DoesNotContain("player-close-btn", backHtml);
            Assert.Equal(track.Id, dock.Track?.Id);
        });
    }

    [Fact]
    public async Task Cutter_SwitchesTrackWhenTrackIdQueryChangesOnSamePage()
    {
        await using var harness = AppServices("/cutter");
        var first = harness.Workspace.AddWaveTrack("first-cut.wav", seconds: 1.0, populateDuration: true);
        var second = harness.Workspace.AddWaveTrack("second-cut.wav", seconds: 1.0, populateDuration: true);
        var renderer = harness.Get<HtmlRenderer>();

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var app = await renderer.RenderComponentAsync<AppRoutes>();
            Assert.Contains(second.Title, app.ToHtmlString());

            harness.Navigation.FollowLink($"/cutter?trackId={first.Id}");
            var updated = app.ToHtmlString();
            Assert.Contains($"<h2 class=\"section-title\">{first.Title}</h2>", updated);
        });
    }

    [Fact]
    public async Task Studio_ShowsHeroAndSourceGridWhenEmpty_HidesHeroAndCollapsesSourceWhenTrackLoaded()
    {
        await using var emptyHarness = AppServices("/");
        var emptyRenderer = emptyHarness.Get<HtmlRenderer>();
        await emptyRenderer.Dispatcher.InvokeAsync(async () =>
        {
            var app = await emptyRenderer.RenderComponentAsync<AppRoutes>();
            var html = app.ToHtmlString();
            Assert.Contains("Shape your sound", html);
            Assert.Contains("studio-file-input", html);
            Assert.DoesNotContain("source-bar-toggle", html);
        });

        await using var loadedHarness = AppServices("/");
        loadedHarness.Workspace.AddWaveTrack("loaded.wav", seconds: 1.0);
        var loadedRenderer = loadedHarness.Get<HtmlRenderer>();
        await loadedRenderer.Dispatcher.InvokeAsync(async () =>
        {
            var app = await loadedRenderer.RenderComponentAsync<AppRoutes>();
            var html = app.ToHtmlString();
            Assert.DoesNotContain("Shape your sound", html);
            Assert.Contains("source-bar-toggle", html);
            Assert.Contains("is-collapsed", html);
            Assert.DoesNotContain("studio-file-input", html);
            Assert.Contains("<h1 class=\"editor-label\">Studio</h1>", html);
            Assert.DoesNotContain("Dial in the sound", html);
        });
    }

    private static TestServiceContainer AppServices(string path, FakeAuthStateProvider? provider = null)
    {
        var harness = new TestServiceContainer();
        harness.Navigation.NavigateTo(path);
        var guestKey = harness.User.Current.WorkspaceKey;
        return harness.ConfigureServices(services =>
        {
            services.AddSupplyValueFromQueryProvider();
            services.AddSingleton(Substitute.For<INavigationInterception>());
            services.AddSingleton(Substitute.For<IScrollToLocationHash>());
            services.Replace(ServiceDescriptor.Scoped<AuthenticationStateProvider>(_ =>
                provider ?? FakeAuthStateProvider.ForPrincipal(TestUsers.Guest(guestKey))));
            services.Replace(ServiceDescriptor.Scoped<IUserContext>(sp => sp.GetRequiredService<CircuitUserContext>()));
            services.AddScoped<HtmlRenderer>();
        });
    }
}
