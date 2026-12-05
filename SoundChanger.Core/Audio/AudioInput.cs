using FFMpegCore;
using NAudio.Wave;
using System.Runtime.InteropServices;

namespace SoundChanger.Core.Audio
{
    /// <summary>
    /// Opens audio files for the NAudio pipeline on every supported platform.
    /// NAudio can read WAV and AIFF itself, but its MP3 decoder relies on Windows
    /// Media Foundation. On other platforms the file is first decoded to a
    /// temporary WAV with FFmpeg, so the rest of the pipeline stays unchanged.
    /// </summary>
    public sealed class AudioInput : ISampleProvider, IWaveProvider, IDisposable
    {
        private readonly AudioFileReader _reader;
        private readonly string? _temporaryPath;
        private bool _disposed;

        private AudioInput(AudioFileReader reader, string? temporaryPath)
        {
            _reader = reader;
            _temporaryPath = temporaryPath;
        }

        public WaveFormat WaveFormat => _reader.WaveFormat;

        public TimeSpan TotalTime => _reader.TotalTime;

        public static AudioInput Open(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);

            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Audio file '{path}' was not found.", path);
            }

            var extension = Path.GetExtension(path).ToLowerInvariant();
            var canReadDirectly = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                                  || extension is ".wav" or ".aiff";

            if (canReadDirectly)
            {
                return new AudioInput(new AudioFileReader(path), temporaryPath: null);
            }

            var temporaryPath = Path.Combine(Path.GetTempPath(),
                                             $"soundchanger-input-{Guid.NewGuid():N}.wav");

            try
            {
                // MP3 (and any other compressed format) is decoded by FFmpeg on
                // Linux/macOS because NAudio has no cross-platform MP3 decoder.
                var decoded = FFMpegArguments
                    .FromFileInput(path)
                    .OutputToFile(temporaryPath, overwrite: true, options => options
                        .WithAudioCodec("pcm_s16le")
                        .WithCustomArgument("-vn"))
                    .ProcessSynchronously();

                if (!decoded.Success)
                {
                    throw new InvalidOperationException($"FFmpeg could not decode '{path}'.");
                }

                return new AudioInput(new AudioFileReader(temporaryPath), temporaryPath);
            }
            catch
            {
                TryDelete(temporaryPath);
                throw;
            }
        }

        public int Read(Span<float> buffer) => _reader.Read(buffer);

        public int Read(Span<byte> buffer) => _reader.Read(buffer);

        public int Read(float[] buffer, int offset, int count)
            => _reader.Read(buffer.AsSpan(offset, count));

        public int Read(byte[] buffer, int offset, int count)
            => _reader.Read(buffer.AsSpan(offset, count));

        public Task<int> ReadAsync(byte[] buffer, int offset, int count,
                                   CancellationToken cancellationToken = default)
            => _reader.ReadAsync(buffer, offset, count, cancellationToken);

        public ValueTask<int> ReadAsync(Memory<byte> buffer,
                                        CancellationToken cancellationToken = default)
            => _reader.ReadAsync(buffer, cancellationToken);

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _reader.Dispose();

            if (_temporaryPath != null)
            {
                TryDelete(_temporaryPath);
            }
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
