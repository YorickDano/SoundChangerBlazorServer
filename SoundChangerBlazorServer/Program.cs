using SoundChanger.Core.Options;
using SoundChangerBlazorServer.DependencyInjection;
using SoundChangerBlazorServer.Endpoints;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Services.Interfaces;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorPages();
builder.Services.AddServerSideBlazor()
    .AddCircuitOptions(options =>
        options.DetailedErrors = builder.Configuration.GetValue<bool>("DetailedErrors"));

builder.Services.AddSoundChanger(
    builder.Configuration,
    builder.Environment,
    out var dataProtectionKeysUnencrypted);

var app = builder.Build();

var reverseProxyOptions = app.Configuration
    .GetSection(ReverseProxyOptions.SectionName)
    .Get<ReverseProxyOptions>() ?? new ReverseProxyOptions();
var forwardedHeadersOptions = reverseProxyOptions.BuildForwardedHeadersOptions();

var accessOptions = app.Configuration
    .GetSection(AccessOptions.SectionName)
    .Get<AccessOptions>() ?? new AccessOptions();

var clearService = app.Services.GetRequiredService<IClearService>();
await clearService.ClearFiles();

if (dataProtectionKeysUnencrypted && app.Environment.IsProduction())
{
    app.Logger.LogWarning(
        "Data Protection keys are stored unencrypted on disk. Configure DataProtection:CertificatePath and DataProtection:CertificatePassword for production multi-user deployments.");
}

ExternalToolsStartupCheck.LogMissingTools(
    app.Services.GetRequiredService<ExternalToolsOptions>(),
    app.Logger);

if (forwardedHeadersOptions is not null)
{
    app.UseForwardedHeaders(forwardedHeadersOptions);
}

if (accessOptions.HasNetworkAllowlist)
{
    app.UseMiddleware<ClientNetworkFilterMiddleware>(accessOptions.AllowedNetworks);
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

app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseMiddleware<WorkspaceIdentityMiddleware>();
app.UseAuthorization();
app.UseAntiforgery();

app.MapAuthEndpoints();
app.MapYoutubeOAuthEndpoints(accessOptions.RequireSignIn);
app.MapMediaEndpoints(accessOptions.RequireSignIn);
app.MapRazorPages();

var blazorHub = app.MapBlazorHub();
var fallback = app.MapFallbackToPage("/_Host");

if (accessOptions.RequireSignIn)
{
    blazorHub.RequireAuthorization(WorkspaceClaims.AppAccessPolicyName);
    fallback.RequireAuthorization(WorkspaceClaims.AppAccessPolicyName);
}

app.Run();

public partial class Program;
