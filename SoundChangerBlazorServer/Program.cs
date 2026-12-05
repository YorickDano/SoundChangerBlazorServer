using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using SoundChangerBlazorServer.DependencyInjection;
using SoundChangerBlazorServer.Services.Interfaces;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorPages();
builder.Services.AddServerSideBlazor()
    .AddCircuitOptions(options =>
        options.DetailedErrors = builder.Configuration.GetValue<bool>("DetailedErrors"));

builder.Services.AddSoundChanger(
    builder.Configuration,
    builder.Environment,
    out var audioStoragePath);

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

var audioContentTypes = new FileExtensionContentTypeProvider();
audioContentTypes.Mappings.Clear();
audioContentTypes.Mappings[".mp3"] = "audio/mpeg";
audioContentTypes.Mappings[".wav"] = "audio/wav";

app.UseStaticFiles();
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(audioStoragePath),
    ContentTypeProvider = audioContentTypes,
    ServeUnknownFileTypes = false
});
app.UseRouting();
app.UseAntiforgery();

app.MapRazorPages();
app.MapBlazorHub();
app.MapFallbackToPage("/_Host");
app.Run();
