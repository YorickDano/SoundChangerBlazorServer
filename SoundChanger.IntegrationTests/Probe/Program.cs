using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;

// Invoked inside the hardened production container via:
//   dotnet exec --depsfile /app/SoundChangerBlazorServer.deps.json \
//               --runtimeconfig /app/SoundChangerBlazorServer.runtimeconfig.json \
//               HardenedPipelineProbe.dll <input.mp3> <output.mp3>
// Exercises the real SoundChanger.Core.Audio.AudioProcessor streaming pipeline
// (AudioInput -> FfmpegPcmReader -> SoundTouch -> Limiter -> OutputGuard -> SampleProviderPipeSource (f32le) -> libmp3lame)
// under read_only rootfs, tight /tmp tmpfs, and cap_drop ALL.
if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: HardenedPipelineProbe <inputPath> <outputPath>");
    return 2;
}

var inputPath = args[0];
var outputPath = args[1];

var settings = new AudioEffectsSettings
{
    Tempo = 1.0,
    Pitch = 1.0,
    BassGainDb = 3.0,
    Volume = 1.2,
    OutputFormat = AudioOutputFormat.Mp3,
    Mp3BitrateKbps = 128
};

var mediaInfo = await AudioProcessor.ApplyEffectsAsync(
    inputPath,
    outputPath,
    settings,
    null,
    CancellationToken.None).ConfigureAwait(false);

if (!File.Exists(outputPath) || new FileInfo(outputPath).Length <= 0)
{
    Console.Error.WriteLine($"Expected non-empty output file at '{outputPath}'.");
    return 3;
}

if (mediaInfo.Duration <= TimeSpan.Zero)
{
    Console.Error.WriteLine($"Expected positive rendered duration, got {mediaInfo.Duration}.");
    return 4;
}

Console.WriteLine($"OK duration={mediaInfo.Duration.TotalSeconds:F2}s bytes={new FileInfo(outputPath).Length}");
return 0;
