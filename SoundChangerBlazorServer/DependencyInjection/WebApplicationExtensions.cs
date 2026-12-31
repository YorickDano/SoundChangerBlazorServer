using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Options;
using SoundChanger.Infrastructure.Options;
using SoundChangerBlazorServer.Endpoints;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.DependencyInjection;

public static class WebApplicationExtensions
{
    public static void ConfigureSoundChangerDiagnostics(this WebApplication app)
    {
        var loggerFactory = app.Services.GetRequiredService<ILoggerFactory>();
        JsRuntimeExtensions.ConfigureLoggerFactory(loggerFactory);

        if (string.IsNullOrWhiteSpace(app.Services.GetRequiredService<IOptions<YoutubeApiOptions>>().Value.ApiKey))
        {
            app.Logger.LogWarning(
                "YoutubeApiSettings:ApiKey is not configured. YouTube search and channel recommendations will be unavailable.");
        }

        if (!string.IsNullOrWhiteSpace(app.Configuration["ExternalTools:YtDlpPath"])
            || !string.IsNullOrWhiteSpace(app.Configuration["ExternalTools:FFmpegPath"]))
        {
            app.Logger.LogWarning(
                "ExternalTools:YtDlpPath and ExternalTools:FFmpegPath are no longer supported; put the tools in ExternalTools:BinaryFolder or on PATH.");
        }

        var dataProtection = app.Services.GetRequiredService<IOptions<DataProtectionSettings>>().Value;
        if (!string.IsNullOrWhiteSpace(dataProtection.CertificatePath))
        {
            var directory = ServiceCollectionExtensions.ResolveDataProtectionKeysPath(dataProtection, app.Environment);
            var unencrypted = CountUnencryptedDataProtectionKeys(directory, app.Logger);
            if (unencrypted > 0)
            {
                app.Logger.LogWarning(
                    "{Count} Data Protection keys are stored unencrypted although a certificate is configured. Follow the key reset procedure in README.",
                    unencrypted);
            }
        }
        else if (!app.Environment.IsDevelopment())
        {
            app.Logger.LogWarning(
                "Data Protection keys are stored unencrypted on disk. Configure DataProtection:CertificatePath and DataProtection:CertificatePassword for non-Development deployments.");
        }

        var googleConfigured = app.Services.GetRequiredService<IOptions<GoogleOAuthOptions>>().Value.IsSignInConfigured;
        if (!app.Environment.IsDevelopment()
            && googleConfigured
            && ReverseProxyOptions.ParseAllowedHosts(app.Configuration["AllowedHosts"]).Count == 0)
        {
            app.Logger.LogWarning(
                "AllowedHosts is '*' or empty while Google OAuth is configured. OAuth redirect_uri is derived from the request Host; set AllowedHosts to the public host name(s).");
        }

        if (!app.Environment.IsDevelopment()
            && googleConfigured
            && app.Services.GetRequiredService<IOptions<AccessOptions>>().Value.AllowedEmails.All(string.IsNullOrWhiteSpace))
        {
            app.Logger.LogWarning(
                "Access:AllowedEmails is empty. Any Google account can sign in and use up to {UserQuotaMb} MB of storage. Set Access:AllowedEmails for private instances.",
                app.Services.GetRequiredService<AudioLimitsOptions>().UserQuotaMegabytes);
        }

        if (app.Environment.IsProduction()
            && !app.Services.GetRequiredService<IOptions<ReverseProxyOptions>>().Value.Enabled
            && !app.Configuration.GetValue("HttpsRedirection:Enabled", true))
        {
            app.Logger.LogWarning(
                "Plain-HTTP Production without ReverseProxy:Enabled. Behind a proxy every client shares the proxy address and per-IP guest limits apply to all guests together.");
        }

        app.Lifetime.ApplicationStarted.Register(() =>
            app.Services.GetRequiredService<ExternalToolsStatus>()
                .TriggerRefreshIfStale(app.Lifetime.ApplicationStopping));
    }

    internal static int CountUnencryptedDataProtectionKeys(string directory, ILogger logger)
    {
        // This diagnostic must not turn a transient read failure into a startup failure.
        var count = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "key-*.xml"))
            {
                try
                {
                    if (!File.ReadLines(path).Any(line => line.Contains("<encryptedSecret", StringComparison.Ordinal)))
                    {
                        count++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("Could not inspect a Data Protection key for encryption. Check key file permissions.");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not enumerate Data Protection keys. Check the key directory and its permissions.");
        }

        return count;
    }

    public static WebApplication UseSoundChangerPipeline(this WebApplication app)
    {
        app.UseMiddleware<SecurityHeadersMiddleware>();

        var reverseProxyOptions = app.Services.GetRequiredService<IOptions<ReverseProxyOptions>>().Value;
        var forwardedHeadersOptions = reverseProxyOptions.BuildForwardedHeadersOptions(
            app.Configuration["AllowedHosts"]);
        if (forwardedHeadersOptions is not null)
        {
            app.UseForwardedHeaders(forwardedHeadersOptions);
        }

        var accessOptions = app.Services.GetRequiredService<IOptions<AccessOptions>>().Value;
        if (accessOptions.HasNetworkAllowlist)
        {
            app.UseMiddleware<ClientNetworkFilterMiddleware>();
        }

        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Error", createScopeForErrors: true);
            app.UseHsts();
        }

        if (app.Configuration.GetValue("HttpsRedirection:Enabled", true))
        {
            app.UseHttpsRedirection();
        }

        app.UseRouting();

        // UseWebSockets attaches the feature needed to recognize upgrade requests.
        app.UseWebSockets();
        app.UseMiddleware<WebSocketOriginMiddleware>();

        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<WorkspaceIdentityMiddleware>();
        app.UseAntiforgery();

        return app;
    }

    public static WebApplication MapSoundChangerEndpoints(this WebApplication app)
    {
        // Static assets are served from the build manifest (precompressed, content ETags, no-cache/immutable).
        // ShortCircuit keeps them out of auth, WorkspaceIdentityMiddleware (guest cookie) and FallbackPolicy,
        // matching the former UseStaticFiles position before UseRouting.
        app.MapStaticAssets().ShortCircuit();
        app.MapHealthChecks("/health", new HealthCheckOptions
        {
            ResultStatusCodes =
            {
                [HealthStatus.Healthy] = StatusCodes.Status200OK,
                [HealthStatus.Degraded] = StatusCodes.Status200OK,
                [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable
            },
            ResponseWriter = static (context, report) =>
            {
                var status = report.Status == HealthStatus.Healthy ? "ok" : "degraded";
                return context.Response.WriteAsJsonAsync(new { status }, context.RequestAborted);
            }
        }).AllowAnonymous().ShortCircuit();
        app.MapAuthEndpoints();
        app.MapYoutubeOAuthEndpoints();
        app.MapMediaEndpoints();
        app.MapRazorComponents<App>()
            .AddInteractiveServerRenderMode(options =>
                // SecurityHeadersMiddleware already sends frame-ancestors 'none' and X-Frame-Options: DENY.
                options.ContentSecurityFrameAncestorsPolicy = null)
            .WithStaticAssets();

        return app;
    }
}
