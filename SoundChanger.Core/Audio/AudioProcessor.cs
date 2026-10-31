using FFMpegCore;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundChanger.Core.Models;
using System.Globalization;

namespace SoundChanger.Core.Audio
{
    /// <summary>
    /// Applies tempo/pitch/volume changes with SoundTouch and writes WAV or MP3 files.
    /// Tempo and pitch are independent: changing one does not affect the other.
    /// </summary>
    public static class AudioProcessor
    {
        public const double MinTempo = 0.1;
        public const double MaxTempo = 2.0;
        public const double MinQuality = 0.25;
        public const double MaxQuality = 1.0;
        public const int MinMp3Bitrate = 64;
        public const int MaxMp3Bitrate = 320;

        /// <summary>
        /// Points FFMpegCore at an application-local FFmpeg binary. On Linux the
        /// tool is normally installed on PATH, so this is only needed on Windows.
        /// </summary>
        public static void ConfigureFFmpeg(string? binaryFolder)
        {
            if (string.IsNullOrWhiteSpace(binaryFolder))
            {
                return;
            }

            GlobalFFOptions.Configure(new FFOptions
            {
                BinaryFolder = binaryFolder
            });
        }

        public static async Task ProcessAsync(string inputPath, string outputPath,
                                              AudioFileChangeSettings settings, int? mp3Bitrate = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
            ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

            var outputExtension = Path.GetExtension(outputPath).ToLowerInvariant();

            if (outputExtension is not ".wav" and not ".mp3")
            {
                throw new NotSupportedException($"Unsupported output format '{outputExtension}'.");
            }

            var writeMp3 = outputExtension == ".mp3";
            var wavPath = writeMp3
                ? Path.Combine(Path.GetTempPath(), $"soundchanger-{Guid.NewGuid():N}.wav")
                : outputPath;

            try
            {
                await Task.Run(() => WriteEffectsWav(inputPath, wavPath, settings))
                          .ConfigureAwait(false);

                if (writeMp3)
                {
                    await ConvertToMp3Async(wavPath, outputPath, mp3Bitrate ?? settings.Mp3Bitrate)
                        .ConfigureAwait(false);
                }
            }
            catch
            {
                TryDelete(outputPath);
                throw;
            }
            finally
            {
                if (writeMp3)
                {
                    TryDelete(wavPath);
                }
            }
        }

        public static async Task ConvertToMp3Async(string inputPath, string outputPath, int bitrate = 192)
        {
            var normalizedBitrate = Math.Clamp(bitrate, MinMp3Bitrate, MaxMp3Bitrate);

            try
            {
                var converted = await FFMpegArguments
                    .FromFileInput(inputPath)
                    .OutputToFile(outputPath, overwrite: true, options => options
                        .WithAudioCodec("libmp3lame")
                        .WithCustomArgument($"-vn -ac 2 -b:a {normalizedBitrate}k"))
                    .ProcessAsynchronously()
                    .ConfigureAwait(false);

                if (!converted)
                {
                    throw new InvalidOperationException($"FFmpeg could not convert '{inputPath}' to MP3.");
                }
            }
            catch
            {
                TryDelete(outputPath);
                throw;
            }
        }

        public static async Task CutAsync(string inputPath, string outputPath,
                                          double startSeconds, double endSeconds, int mp3Bitrate = 192)
        {
            if (startSeconds < 0 || endSeconds <= startSeconds)
            {
                throw new ArgumentOutOfRangeException(nameof(startSeconds), "The cut range is invalid.");
            }

            var outputExtension = Path.GetExtension(outputPath).ToLowerInvariant();
            var duration = endSeconds - startSeconds;

            var seek = startSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            var length = duration.ToString("0.###", CultureInfo.InvariantCulture);

            try
            {
                var cut = await FFMpegArguments
                    .FromFileInput(inputPath)
                    .OutputToFile(outputPath, overwrite: true, options =>
                    {
                        options.WithCustomArgument($"-ss {seek} -t {length} -vn");

                        if (outputExtension == ".mp3")
                        {
                            var bitrate = Math.Clamp(mp3Bitrate, MinMp3Bitrate, MaxMp3Bitrate);
                            options.WithAudioCodec("libmp3lame")
                                   .WithCustomArgument($"-ac 2 -b:a {bitrate}k");
                        }
                        else if (outputExtension == ".wav")
                        {
                            options.WithAudioCodec("pcm_s16le");
                        }
                        else
                        {
                            throw new NotSupportedException($"Unsupported output format '{outputExtension}'.");
                        }
                    })
                    .ProcessAsynchronously()
                    .ConfigureAwait(false);

                if (!cut)
                {
                    throw new InvalidOperationException($"FFmpeg could not cut '{inputPath}'.");
                }
            }
            catch
            {
                TryDelete(outputPath);
                throw;
            }
        }

        public static TimeSpan GetDuration(string path)
        {
            using var reader = AudioInput.Open(path);
            return reader.TotalTime;
        }

        private static void WriteEffectsWav(string inputPath, string outputPath,
                                            AudioFileChangeSettings settings)
        {
            using var reader = AudioInput.Open(inputPath);

            var sourceFormat = reader.WaveFormat;

            // SoundTouch requires 32-bit IEEE float input. AudioFileReader always provides it.
            ISampleProvider samples = new SoundTouchSampleProvider(reader)
            {
                Tempo = Math.Clamp(settings.Tempo, MinTempo, MaxTempo),
                Pitch = Math.Clamp(settings.Pitch, MinTempo, MaxTempo)
            };

            var volume = Math.Clamp(settings.Volume, 0, 10);
            if (Math.Abs(volume - 1.0) > 0.0001)
            {
                samples = new VolumeSampleProvider(samples) { Volume = (float)volume };
            }

            // Quality below 1.0 lowers the output sample rate.
            var quality = Math.Clamp(settings.Quality, MinQuality, MaxQuality);
            if (quality < 0.999)
            {
                var targetSampleRate = (int)Math.Round(sourceFormat.SampleRate * quality);
                if (targetSampleRate >= 8000 && targetSampleRate < sourceFormat.SampleRate)
                {
                    samples = new WdlResamplingSampleProvider(samples, targetSampleRate);
                }
            }

            // Prevent overflow when the volume is above 1.0 or SoundTouch overshoots.
            samples = new ClampingSampleProvider(samples);

            WaveFileWriter.CreateWaveFile16(outputPath, samples);
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // A leftover temporary file is not worth masking the original error.
            }
        }
    }
}
