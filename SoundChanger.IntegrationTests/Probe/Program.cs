using System.Reflection;

// Invoked inside the hardened production container via:
//   dotnet exec --depsfile /app/SoundChangerBlazorServer.deps.json \
//               --runtimeconfig /app/SoundChangerBlazorServer.runtimeconfig.json \
//               HardenedPipelineProbe.dll <input.mp3> <output.mp3> [coreAssemblyPath]
// Exercises the real SoundChanger.Core.Audio.AudioProcessor streaming pipeline
// (AudioInput -> FfmpegPcmReader -> SoundTouch -> Limiter -> OutputGuard -> SampleProviderPipeSource (f32le) -> libmp3lame)
// under read_only rootfs, tight /tmp tmpfs, and cap_drop ALL.
if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: HardenedPipelineProbe <inputPath> <outputPath> [coreAssemblyPath]");
    return 2;
}

var inputPath = args[0];
var outputPath = args[1];
var coreAssemblyPath = args.Length >= 3 ? args[2] : "/app/SoundChanger.Core.dll";

var coreAssembly = Assembly.LoadFrom(coreAssemblyPath);
var processorType = coreAssembly.GetType("SoundChanger.Core.Audio.AudioProcessor", throwOnError: true)!;
var settingsType = coreAssembly.GetType("SoundChanger.Core.Models.AudioEffectsSettings", throwOnError: true)!;
var formatType = coreAssembly.GetType("SoundChanger.Core.Models.AudioOutputFormat", throwOnError: true)!;

var settings = Activator.CreateInstance(settingsType)!;
settingsType.GetProperty("Tempo")!.SetValue(settings, 1.0);
settingsType.GetProperty("Pitch")!.SetValue(settings, 1.0);
settingsType.GetProperty("BassGainDb")!.SetValue(settings, 3.0);
settingsType.GetProperty("Volume")!.SetValue(settings, 1.2);
settingsType.GetProperty("OutputFormat")!.SetValue(settings, Enum.Parse(formatType, "Mp3"));
settingsType.GetProperty("Mp3BitrateKbps")!.SetValue(settings, 128);

var applyMethod = processorType.GetMethod("ApplyEffectsAsync", BindingFlags.Public | BindingFlags.Static)!;
var task = (Task)applyMethod.Invoke(null, [inputPath, outputPath, settings, null, CancellationToken.None])!;
await task.ConfigureAwait(false);

var resultProp = task.GetType().GetProperty("Result")!;
var mediaInfo = resultProp.GetValue(task)!;
var duration = (TimeSpan)mediaInfo.GetType().GetProperty("Duration")!.GetValue(mediaInfo)!;

if (!File.Exists(outputPath) || new FileInfo(outputPath).Length <= 0)
{
    Console.Error.WriteLine($"Expected non-empty output file at '{outputPath}'.");
    return 3;
}

if (duration <= TimeSpan.Zero)
{
    Console.Error.WriteLine($"Expected positive rendered duration, got {duration}.");
    return 4;
}

var leftoverTempWavs = Directory.GetFiles(Path.GetTempPath(), "soundchanger-*.wav");
if (leftoverTempWavs.Length > 0)
{
    Console.Error.WriteLine($"Unexpected temp WAV files found: {string.Join(", ", leftoverTempWavs)}");
    return 5;
}

Console.WriteLine($"OK duration={duration.TotalSeconds:F2}s bytes={new FileInfo(outputPath).Length} tempWavs=0");
return 0;
