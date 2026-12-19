using Microsoft.Extensions.Options;
using SoundChanger.Core.Options;
using SoundChangerBlazorServer.Endpoints;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Services.Interfaces;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.DependencyInjection;

public static class WebApplicationExtensions
{
    public static async Task InitializeSoundChangerAsync(this WebApplication app)
    {
        JsRuntimeExtensions.ConfigureLoggerFactory(app.Services.GetRequiredService<ILoggerFactory>());

        var audioCleaner = app.Services.GetRequiredService<IAudioCleaner>();
        await audioCleaner.CleanOnStartupAsync();

        var dpDiagnostics = app.Services.GetRequiredService<DataProtectionDiagnostics>();
        if (dpDiagnostics.KeysUnencrypted && !app.Environment.IsDevelopment())
        {
            app.Logger.LogWarning(
                "Data Protection keys are stored unencrypted on disk. Configure DataProtection:CertificatePath and DataProtection:CertificatePassword for non-Development deployments.");
        }

        ExternalToolsStartupCheck.LogMissingTools(
            app.Services.GetRequiredService<ExternalToolsOptions>(),
            app.Logger);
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
        app.UseStaticFiles();
        app.UseRouting();
        app.UseAuthentication();
        app.UseMiddleware<WorkspaceIdentityMiddleware>();
        app.UseAuthorization();
        app.UseAntiforgery();

        return app;
    }

    public static WebApplication MapSoundChangerEndpoints(this WebApplication app)
    {
        var accessOptions = app.Services.GetRequiredService<IOptions<AccessOptions>>().Value;

        app.MapHealthEndpoints();
        app.MapAuthEndpoints();
        app.MapYoutubeOAuthEndpoints(accessOptions.RequireSignIn);
        app.MapMediaEndpoints(accessOptions.RequireSignIn);
        app.MapRazorPages();

        var blazorHub = app.MapBlazorHub();
        var fallback = app.MapFallbackToPage("/_Host");

        if (accessOptions.RequireSignIn)
        {
            blazorHub.RequireAuthorization(AuthConstants.AppAccessPolicyName);
            fallback.RequireAuthorization(AuthConstants.AppAccessPolicyName);
        }

        return app;
    }
}
