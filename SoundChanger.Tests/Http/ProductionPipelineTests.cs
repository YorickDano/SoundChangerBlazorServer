using System.Net;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NSubstitute;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Hosting;

namespace SoundChanger.Tests.Http;

public class ProductionPipelineTests
{
    [Fact]
    public async Task ProductionPipeline_EmitsHsts()
    {
        await using var factory = new SoundChangerWebAppFactory(o =>
        {
            o.Configuration["AllowedHosts"] = "app.example.test";
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://app.example.test"),
            AllowAutoRedirect = false
        });

        using var response = await client.GetAsync("/", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.Contains("Strict-Transport-Security"));
    }

    [Fact]
    public async Task ErrorPage_IsAnonymousWithCspAndNoDetails()
    {
        await using var factory = new SoundChangerWebAppFactory(o =>
        {
            o.UseTestHeaderAuth = false;
            o.Configuration["Access:RequireSignIn"] = "true";
        });
        using var client = factory.CreateNoRedirectClient(handleCookies: false);

        using var response = await client.GetAsync("/Error", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.Contains("Content-Security-Policy"));
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("Exception", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("StackTrace", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnhandledException_ReturnsErrorPageWithCsp()
    {
        var manager = Substitute.For<IUserWorkspaceManager>();
        manager.ResolveFilePath(Arg.Any<string>(), Arg.Any<string>())
            .Returns(_ => throw new InvalidOperationException("secret-path-marker"));

        await using var factory = new SoundChangerWebAppFactory(o =>
        {
            o.ConfigureTestServices = services =>
                services.Replace(ServiceDescriptor.Singleton(manager));
        });
        using var client = factory.CreateNoRedirectClient();
        var ct = TestContext.Current.CancellationToken;

        using var home = await client.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);

        using var response = await client.GetAsync("/media/a.wav", ct);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.True(response.Headers.Contains("Content-Security-Policy"));
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("Something went off-key", body, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-path-marker", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DetailedErrors_IsOffInProduction()
    {
        await using var factory = new SoundChangerWebAppFactory();

        var circuitOptions = factory.Services.GetRequiredService<IOptions<CircuitOptions>>().Value;

        Assert.False(circuitOptions.DetailedErrors);
    }
}
