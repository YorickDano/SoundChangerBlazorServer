using IgniteUI.Blazor.Controls;
using Microsoft.AspNetCore.DataProtection;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.OAuth;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.YouTube;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Services.Interfaces;
using SoundChangerBlazorServer.Services.OAuth;
using SoundChangerBlazorServer.Utils;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<YoutubeApiSettings>(builder.Configuration.GetSection(nameof(YoutubeApiSettings)));
builder.Services.Configure<YoutubeDownloaderSettings>(builder.Configuration.GetSection(nameof(YoutubeDownloaderSettings)));
builder.Services.Configure<GoogleOAuthSettings>(builder.Configuration.GetSection("Google"));

builder.Services.AddRazorPages();
builder.Services.AddServerSideBlazor()
    .AddCircuitOptions(options =>
        options.DetailedErrors = builder.Configuration.GetValue<bool>("DetailedErrors"));

builder.Services.AddMemoryCache();
builder.Services.AddHttpClient();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new AudioStorageOptions
{
    RootPath = builder.Environment.WebRootPath
});

builder.Services.AddSingleton<OAuthStateService>();
builder.Services.AddSingleton<ITokenStorageService, TokenStorageService>();
builder.Services.AddSingleton<IGoogleTokenService, GoogleTokenService>();
builder.Services.AddScoped<ITokenProvider, GoogleTokenProvider>();
builder.Services.AddSingleton<IYoutubeDownloader, YoutubeDownloader>();
builder.Services.AddSingleton<AudioService>();
builder.Services.AddSingleton<AudioUploadService>();
builder.Services.AddSingleton<AudioExtractorService>();
builder.Services.AddScoped<INextPageTokenService, YoutubeNextPageTokenService>();
builder.Services.AddSingleton<StateContainer>();
builder.Services.AddIgniteUIBlazor(typeof(IgbSliderModule));
builder.Services.AddSingleton<IClearService, ClearService>();
builder.Services.AddScoped<YoutubeMusicService>();
builder.Services.AddScoped<IOAuthService, GoogleOAuthService>();

if (OperatingSystem.IsWindows())
{
    AudioProcessor.ConfigureFFmpeg(builder.Environment.WebRootPath);
}

var configuredKeysPath = builder.Configuration["DataProtection:KeysPath"];
var keysDirectory = string.IsNullOrWhiteSpace(configuredKeysPath)
    ? Path.Combine(builder.Environment.ContentRootPath, "DataProtectionKeys")
    : Path.GetFullPath(configuredKeysPath, builder.Environment.ContentRootPath);

Directory.CreateDirectory(keysDirectory);

builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keysDirectory))
    .SetApplicationName("SoundChangerBlazorServer");

var app = builder.Build();

var clearService = app.Services.GetRequiredService<IClearService>();
await clearService.ClearFiles();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

if (builder.Configuration.GetValue("HttpsRedirection:Enabled", true))
{
    app.UseHttpsRedirection();
}

app.UseStaticFiles();
app.UseRouting();
app.UseAntiforgery();

app.MapRazorPages();
app.MapBlazorHub();
app.MapFallbackToPage("/_Host");
app.Run();
