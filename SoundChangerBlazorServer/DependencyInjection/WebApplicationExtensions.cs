using Microsoft.Extensions.Options;
using SoundChanger.Core.Options;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.Options;
using SoundChangerBlazorServer.Endpoints;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.DependencyInjection;

public static class WebApplicationExtensions
{
    public static Task InitializeSoundChangerAsync(this WebApplication app)
    {
        var loggerFactory = app.Services.GetRequiredService<ILoggerFactory>();
        JsRuntimeExtensions.ConfigureLoggerFactory(loggerFactory);
        var coreLogger = loggerFactory.CreateLogger("SoundChanger.Core");
        CoreDiagnostics.Configure((message, ex) => coreLogger.LogWarning(ex, "{CoreMessage}", message));

        if (string.IsNullOrWhiteSpace(app.Services.GetRequiredService<IOptions<YoutubeApiOptions>>().Value.ApiKey))
        {
            app.Logger.LogWarning(
                "YoutubeApiSettings:ApiKey is not configured. YouTube search and channel recommendations will be unavailable.");
        }

        if (!string.IsNullOrWhiteSpace(app.Configuration["DataProtection:CertificatePath"]))
        {
            var directory = ServiceCollectionExtensions.ResolveDataProtectionKeysPath(app.Configuration, app.Environment);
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
            ExternalToolsStartupCheck.StartBackgroundCheck(
                app.Services.GetRequiredService<ExternalToolsOptions>(),
                app.Logger,
                app.Lifetime.ApplicationStopping));

        return Task.CompletedTask;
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
            app.UseExceptionHandler("/Error");
            app.UseHsts();
        }

        if (app.Configuration.GetValue("HttpsRedirection:Enabled", true))
        {
            app.UseHttpsRedirection();
        }

        app.UseMiddleware<SecurityHeadersMiddleware>();
        app.UseRouting();

        var configuredOrigins = app.Configuration.GetSection("WebSockets:AllowedOrigins").Get<string[]>() ?? [];
        var normalizedOrigins = configuredOrigins
            .Select(NormalizeOrigin)
            .Where(static origin => origin is not null)
            .Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Call UseWebSockets before inspecting context.WebSockets.IsWebSocketRequest
        // (WebSocketMiddleware attaches IHttpWebSocketFeature) and leave AllowedOrigins
        // empty so our guard handles both same-origin and configured origins uniformly.
        app.UseWebSockets();

        app.Use(async (context, next) =>
        {
            if (context.WebSockets.IsWebSocketRequest
                && !IsAllowedWebSocketOrigin(context.Request, normalizedOrigins))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await next().ConfigureAwait(false);
        });

        app.UseAuthentication();
        app.UseMiddleware<WorkspaceIdentityMiddleware>();
        app.UseAuthorization();
        app.UseAntiforgery();

        return app;
    }

    public static WebApplication MapSoundChangerEndpoints(this WebApplication app)
    {
        // Static assets are served from the build manifest (precompressed, content ETags, no-cache/immutable).
        // ShortCircuit keeps them out of auth, WorkspaceIdentityMiddleware (guest cookie) and FallbackPolicy,
        // matching the former UseStaticFiles position before UseRouting.
        app.MapStaticAssets().ShortCircuit();
        app.MapGet("/health", () => Results.Ok(new { status = "ok" }))
            .AllowAnonymous()
            .ShortCircuit();
        app.MapAuthEndpoints();
        app.MapYoutubeOAuthEndpoints();
        app.MapMediaEndpoints();
        app.MapRazorPages().WithStaticAssets();
        app.MapBlazorHub();
        app.MapFallbackToPage("/_Host");

        return app;
    }

    internal static string? NormalizeOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin)
            || !Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme is not ("http" or "https")))
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    internal static bool IsAllowedWebSocketOrigin(
        HttpRequest request,
        IReadOnlySet<string> configuredOrigins)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(configuredOrigins);

        var originHeader = request.Headers.Origin.ToString();
        var normalizedOrigin = NormalizeOrigin(originHeader);
        if (normalizedOrigin is null
            || !Uri.TryCreate(originHeader.Trim(), UriKind.Absolute, out var originUri))
        {
            return false;
        }

        if (configuredOrigins.Contains(normalizedOrigin))
        {
            return true;
        }

        var requestPort = request.Host.Port ?? (request.IsHttps ? 443 : 80);
        return string.Equals(originUri.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(originUri.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase)
            && originUri.Port == requestPort;
    }
}
