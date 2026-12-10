using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

public class GoogleSignInHandlerTests
{
    [Fact]
    public async Task HandleCreatingTicketAsync_UpsertsUser_AdoptsGuestWorkspace_AndDeletesGuestCookie()
    {
        using var temp = new TempDirectory();
        var ct = TestContext.Current.CancellationToken;
        using var db = new SqliteDatabase(temp.File("users.db"));
        var userStore = new SqliteUserStore(db);
        using var workspaceManager = new UserWorkspaceManager(
            new AudioStorageOptions { RootPath = temp.Path },
            new StubDownloader());

        var guestKey = WorkspaceKey.CreateGuest();
        var guestWs = workspaceManager.GetOrCreate(guestKey);
        Directory.CreateDirectory(guestWs.RootPath);
        var guestFile = Path.Combine(guestWs.RootPath, "track.mp3");
        await File.WriteAllTextAsync(guestFile, "guest-audio", ct);
        guestWs.AudioService.AddAudio(AudioFile.Init(guestFile, guestWs.RootPath));

        var services = new ServiceCollection()
            .Configure<AccessOptions>(_ => { })
            .AddSingleton<IUserStore>(userStore)
            .AddSingleton<IUserWorkspaceManager>(workspaceManager)
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext { RequestServices = services };
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "123456"),
            new Claim(ClaimTypes.Email, "alice@example.com"),
            new Claim(ClaimTypes.Name, "Alice")
        ], "Google");
        var properties = new AuthenticationProperties();
        properties.Items[GoogleSignInHandler.GuestWorkspaceItemKey] = guestKey;

        using var userDoc = JsonDocument.Parse("""{"sub":"123456","picture":"https://img.example/alice.png"}""");
        var context = CreateTicketContext(httpContext, identity, properties, userDoc.RootElement);

        await GoogleSignInHandler.HandleCreatingTicketAsync(context);

        Assert.Null(context.Result);
        Assert.Equal("google:123456", identity.FindFirst(ClaimTypes.NameIdentifier)?.Value);
        Assert.Equal("https://img.example/alice.png", identity.FindFirst(WorkspaceClaims.AvatarUrl)?.Value);

        var profile = await userStore.GetAsync("google:123456", ct);
        Assert.NotNull(profile);
        Assert.Equal("alice@example.com", profile.Email);

        var userWorkspaceKey = WorkspaceKey.ForUser("google:123456");
        var userWs = workspaceManager.GetOrCreate(userWorkspaceKey);
        Assert.Single(userWs.AudioService.GetList());
        Assert.False(Directory.Exists(guestWs.RootPath));
        Assert.Contains("sc_ws=", httpContext.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task HandleCreatingTicketAsync_DeletesGuestCookieEvenWithoutGuestWorkspaceItem()
    {
        using var temp = new TempDirectory();
        using var db = new SqliteDatabase(temp.File("users.db"));
        using var workspaceManager = new UserWorkspaceManager(
            new AudioStorageOptions { RootPath = temp.Path },
            new StubDownloader());

        var services = new ServiceCollection()
            .Configure<AccessOptions>(_ => { })
            .AddSingleton<IUserStore>(new SqliteUserStore(db))
            .AddSingleton<IUserWorkspaceManager>(workspaceManager)
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext { RequestServices = services };
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "999"),
            new Claim(ClaimTypes.Email, "bob@example.com")
        ], "Google");

        using var userDoc = JsonDocument.Parse("""{"sub":"999"}""");
        var context = CreateTicketContext(httpContext, identity, new AuthenticationProperties(), userDoc.RootElement);

        await GoogleSignInHandler.HandleCreatingTicketAsync(context);

        Assert.Contains("sc_ws=", httpContext.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task HandleCreatingTicketAsync_RejectsNonAllowlistedEmail()
    {
        using var temp = new TempDirectory();
        using var db = new SqliteDatabase(temp.File("users.db"));
        using var workspaceManager = new UserWorkspaceManager(
            new AudioStorageOptions { RootPath = temp.Path },
            new StubDownloader());

        var services = new ServiceCollection()
            .Configure<AccessOptions>(o => o.AllowedEmails = ["owner@example.com"])
            .AddSingleton<IUserStore>(new SqliteUserStore(db))
            .AddSingleton<IUserWorkspaceManager>(workspaceManager)
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext { RequestServices = services };
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "blocked-sub"),
            new Claim(ClaimTypes.Email, "intruder@example.com")
        ], "Google");

        using var userDoc = JsonDocument.Parse("""{"sub":"blocked-sub"}""");
        var context = CreateTicketContext(httpContext, identity, new AuthenticationProperties(), userDoc.RootElement);

        await GoogleSignInHandler.HandleCreatingTicketAsync(context);

        Assert.NotNull(context.Result?.Failure);
        Assert.True(httpContext.Items.ContainsKey(GoogleSignInHandler.DeniedReasonItemKey));
    }

    [Theory]
    [InlineData(false, "/?auth=failed")]
    [InlineData(true, "/auth/error?reason=failed")]
    public async Task HandleRemoteFailureAsync_AvoidsRedirectLoopWhenRequireSignInEnabled(
        bool requireSignIn,
        string expectedLocation)
    {
        var services = new ServiceCollection()
            .Configure<AccessOptions>(o => o.RequireSignIn = requireSignIn)
            .BuildServiceProvider();
        var httpContext = new DefaultHttpContext { RequestServices = services };
        var scheme = new AuthenticationScheme("Google", "Google", typeof(OAuthHandler<OAuthOptions>));
        var failureContext = new RemoteFailureContext(
            httpContext,
            scheme,
            new OAuthOptions(),
            new InvalidOperationException("OAuth error"));

        await GoogleSignInHandler.HandleRemoteFailureAsync(failureContext);

        Assert.True(failureContext.Result?.Handled == true);
        Assert.Equal(expectedLocation, httpContext.Response.Headers.Location.ToString());
    }

    private static OAuthCreatingTicketContext CreateTicketContext(
        HttpContext httpContext,
        ClaimsIdentity identity,
        AuthenticationProperties properties,
        JsonElement user)
    {
        var scheme = new AuthenticationScheme("Google", "Google", typeof(OAuthHandler<OAuthOptions>));
        var tokens = OAuthTokenResponse.Success(JsonDocument.Parse("""{"access_token":"tok"}"""));
        return new OAuthCreatingTicketContext(
            new ClaimsPrincipal(identity),
            properties,
            httpContext,
            scheme,
            new OAuthOptions(),
            new HttpClient(),
            tokens,
            user);
    }

    private sealed class StubDownloader : IYoutubeDownloader
    {
        public Task<(YoutubeVideo Video, string Path)> Download(
            string videoId, string outputDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult((new YoutubeVideo(), string.Empty));

        public Task<YoutubeVideo> GetVideo(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult(new YoutubeVideo { Id = id });

        public Task<IEnumerable<YoutubeVideo>> GetVideosAsync(
            string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IEnumerable<YoutubeVideo>>([]);

        public Task<YoutubePlaylist> GetPlaylistAsync(
            string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new YoutubePlaylist());
    }
}
