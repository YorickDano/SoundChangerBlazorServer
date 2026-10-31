using Microsoft.AspNetCore.WebUtilities;
using SoundChanger.Core.OAuth;
using SoundChanger.Core.Options;

namespace SoundChanger.Tests.Core;

public class GoogleAuthorizationUrlBuilderTests
{
    [Fact]
    public void Build_IncludesEncodedOAuthParameters()
    {
        var builder = new GoogleAuthorizationUrlBuilder(new GoogleOAuthSettings
        {
            AuthUrl = "https://accounts.example.com/auth?",
            ClientId = "client id",
            RedirectUri = "https://localhost/callback?x=1",
            Scope = "scope one scope two"
        });

        var url = builder.Build("state value");
        var query = QueryHelpers.ParseQuery(new Uri(url).Query);

        Assert.StartsWith("https://accounts.example.com/auth?", url);
        Assert.Equal("client id", query["client_id"]);
        Assert.Equal("https://localhost/callback?x=1", query["redirect_uri"]);
        Assert.Equal("scope one scope two", query["scope"]);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("offline", query["access_type"]);
        Assert.Equal("consent", query["prompt"]);
        Assert.Equal("true", query["include_granted_scopes"]);
        Assert.Equal("state value", query["state"]);
    }

    [Fact]
    public void Build_UsesAmpersandWhenAuthUrlAlreadyHasQuery()
    {
        var builder = new GoogleAuthorizationUrlBuilder(new GoogleOAuthSettings
        {
            AuthUrl = "https://accounts.example.com/auth?tenant=test",
            ClientId = "client",
            RedirectUri = "https://localhost/callback",
            Scope = "scope"
        });

        var url = builder.Build("state");

        Assert.Contains("?tenant=test&client_id=client", url);
    }

    [Fact]
    public void Build_RejectsMissingConfiguration()
    {
        var builder = new GoogleAuthorizationUrlBuilder(new GoogleOAuthSettings
        {
            AuthUrl = "https://accounts.example.com/auth",
            ClientId = "client",
            RedirectUri = "https://localhost/callback"
        });

        Assert.Throws<InvalidOperationException>(() => builder.Build("state"));
    }
}
