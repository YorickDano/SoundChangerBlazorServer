using Microsoft.AspNetCore.WebUtilities;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Options;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class GoogleAuthorizationUrlBuilderTests
{
    [Fact]
    public void ComputePkceCodeChallenge_MatchesRfc7636AppendixBTestVector()
    {
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        const string expectedChallenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

        var challenge = GoogleAuthorizationUrlBuilder.ComputePkceCodeChallenge(verifier);

        Assert.Equal(expectedChallenge, challenge);
    }

    [Fact]
    public void Build_IncludesEncodedOAuthAndPkceParameters()
    {
        var builder = new GoogleAuthorizationUrlBuilder(new GoogleOAuthOptions
        {
            AuthUrl = "https://accounts.example.com/auth?",
            ClientId = "client id",
            RedirectUri = "https://localhost/callback?x=1",
            Scope = "scope one scope two"
        });

        var url = builder.Build(
            state: "state value",
            codeChallenge: "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM",
            loginHint: "user@example.com",
            prompt: "consent");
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
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", query["code_challenge"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("user@example.com", query["login_hint"]);
    }

    [Fact]
    public void Build_OmitsPromptAndLoginHintWhenNull()
    {
        var builder = new GoogleAuthorizationUrlBuilder(new GoogleOAuthOptions
        {
            AuthUrl = "https://accounts.example.com/auth",
            ClientId = "client",
            RedirectUri = "https://localhost/callback",
            Scope = "scope"
        });

        var url = builder.Build("state", "challenge", loginHint: null, prompt: null);
        var query = QueryHelpers.ParseQuery(new Uri(url).Query);

        Assert.False(query.ContainsKey("prompt"));
        Assert.False(query.ContainsKey("login_hint"));
        Assert.Equal("S256", query["code_challenge_method"]);
    }

    [Fact]
    public void Build_UsesAmpersandWhenAuthUrlAlreadyHasQuery()
    {
        var builder = new GoogleAuthorizationUrlBuilder(new GoogleOAuthOptions
        {
            AuthUrl = "https://accounts.example.com/auth?tenant=test",
            ClientId = "client",
            RedirectUri = "https://localhost/callback",
            Scope = "scope"
        });

        var url = builder.Build("state", "challenge");

        Assert.Contains("?tenant=test&client_id=client", url);
    }

    [Fact]
    public void Build_RejectsMissingConfiguration()
    {
        var builder = new GoogleAuthorizationUrlBuilder(new GoogleOAuthOptions
        {
            AuthUrl = "https://accounts.example.com/auth",
            ClientId = "client",
            RedirectUri = "https://localhost/callback",
            Scope = string.Empty
        });

        Assert.Throws<InvalidOperationException>(() => builder.Build("state", "challenge"));
    }
}
