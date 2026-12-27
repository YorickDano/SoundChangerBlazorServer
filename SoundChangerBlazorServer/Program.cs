using SoundChangerBlazorServer.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSoundChangerWeb(builder.Configuration, builder.Environment);

var app = builder.Build();

app.ConfigureSoundChangerDiagnostics();
app.UseSoundChangerPipeline();
app.MapSoundChangerEndpoints();

app.Run();

public partial class Program;
