using FFMpegCore;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Opens audio files for the NAudio.Core sample pipeline identically on every platform.
/// Standard uncompressed WAV and AIFF files (including WAVE_FORMAT_EXTENSIBLE PCM/IEEE float)
/// are read directly in-process; all compressed or non-standard formats (MP3, OGG, FLAC, M4A,
/// AIFC, ADPCM WAV, etc.) are decoded to a temporary 32-bit IEEE float WAV via FFmpeg and
/// cleaned up on disposal.
/// </summary>
public sealed class AudioInput : ISampleProvider, IDisposable
{
    private readonly WaveStream _stream;
    private readonly SampleChannel _samples;
    private readonly string? _temporaryPath;
    private bool _disposed;

    private AudioInput(WaveStream stream, SampleChannel samples, string? temporaryPath)
    {
        _stream = stream;
        _samples = samples;
        _temporaryPath = temporaryPath;
    }

    public WaveFormat WaveFormat => _samples.WaveFormat;

    public TimeSpan TotalTime => _stream.TotalTime;

    public static AudioInput Open(string path, CancellationToken cancellationToken = default)
    {
        if (TryOpenDirectPath(path, cancellationToken, out var directInput))
        {
            return directInput!;
        }

        return DecodeWithFFmpeg(path, cancellationToken);
    }

    public static async Task<AudioInput> OpenAsync(string path, CancellationToken cancellationToken = default)
    {
        if (TryOpenDirectPath(path, cancellationToken, out var directInput))
        {
            return directInput!;
        }

        return await DecodeWithFFmpegAsync(path, cancellationToken).ConfigureAwait(false);
    }

    private static bool TryOpenDirectPath(string path, CancellationToken cancellationToken, out AudioInput? input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Audio file '{path}' was not found.", path);
        }

        var extension = Path.GetExtension(path).ToLowerInvariant();

        if (extension == ".wav" && TryOpenDirect(() => new WaveFileReader(path), out var wavInput))
        {
            input = wavInput;
            return true;
        }

        if (extension is ".aiff" or ".aif" && TryOpenDirect(() => new AiffFileReader(path), out var aiffInput))
        {
            input = aiffInput;
            return true;
        }

        input = null;
        return false;
    }

    public int Read(Span<float> buffer) => _samples.Read(buffer);

    public int Read(float[] buffer, int offset, int count) =>
        _samples.Read(buffer.AsSpan(offset, count));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stream.Dispose();

        if (_temporaryPath is not null)
        {
            TryDelete(_temporaryPath);
        }
    }

    private static bool TryOpenDirect(Func<WaveStream> openStream, out AudioInput? input)
    {
        WaveStream? stream = null;
        try
        {
            stream = openStream();
            if (!TryCreateSampleChannel(stream, out var samples))
            {
                stream.Dispose();
                input = null;
                return false;
            }

            input = new AudioInput(stream, samples!, temporaryPath: null);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or NotSupportedException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            // Non-standard, renamed, or compressed WAV/AIFF (e.g. ADPCM, mu-law, AIFC, non-RIFF) falls back to FFmpeg.
            stream?.Dispose();
            input = null;
            return false;
        }
        catch
        {
            stream?.Dispose();
            throw;
        }
    }

    private static AudioInput DecodeWithFFmpeg(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var temporaryPath = CreateTemporaryWavPath();

        WaveFileReader? decodedReader = null;
        try
        {
            var decoded = BuildDecodeArguments(path, temporaryPath, cancellationToken).ProcessSynchronously();
            return OpenDecodedTempWave(path, temporaryPath, decoded.Success, cancellationToken, out decodedReader);
        }
        catch
        {
            decodedReader?.Dispose();
            TryDelete(temporaryPath);
            throw;
        }
    }

    private static async Task<AudioInput> DecodeWithFFmpegAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var temporaryPath = CreateTemporaryWavPath();

        WaveFileReader? decodedReader = null;
        try
        {
            var decoded = await BuildDecodeArguments(path, temporaryPath, cancellationToken)
                .ProcessAsynchronously()
                .ConfigureAwait(false);
            return OpenDecodedTempWave(path, temporaryPath, decoded.Success, cancellationToken, out decodedReader);
        }
        catch
        {
            decodedReader?.Dispose();
            TryDelete(temporaryPath);
            throw;
        }
    }

    private static string CreateTemporaryWavPath() =>
        Path.Combine(Path.GetTempPath(), $"soundchanger-input-{Guid.NewGuid():N}.wav");

    private static FFMpegArgumentProcessor BuildDecodeArguments(
        string inputPath,
        string outputPath,
        CancellationToken cancellationToken) =>
        // Decode to 32-bit IEEE float WAV so compressed inputs (e.g. MP3) retain
        // full floating-point headroom into SoundTouch and EQ without premature clipping.
        FFMpegArguments
            .FromFileInput(inputPath)
            .OutputToFile(outputPath, overwrite: true, options => options
                .WithAudioCodec("pcm_f32le")
                .WithCustomArgument("-vn"))
            .CancellableThrough(cancellationToken);

    private static AudioInput OpenDecodedTempWave(
        string sourcePath,
        string temporaryPath,
        bool success,
        CancellationToken cancellationToken,
        out WaveFileReader? decodedReader)
    {
        decodedReader = null;
        cancellationToken.ThrowIfCancellationRequested();

        if (!success)
        {
            throw new InvalidOperationException($"FFmpeg could not decode '{sourcePath}'.");
        }

        decodedReader = new WaveFileReader(temporaryPath);
        if (!TryCreateSampleChannel(decodedReader, out var samples))
        {
            throw new InvalidOperationException($"Decoded WAV format for '{sourcePath}' is not supported.");
        }

        return new AudioInput(decodedReader, samples!, temporaryPath);
    }

    private static bool TryCreateSampleChannel(WaveStream stream, out SampleChannel? samples)
    {
        if (!TryGetDirectStandardFormat(stream.WaveFormat, out var standardFormat))
        {
            samples = null;
            return false;
        }

        // FFmpeg and modern DAWs emit WAVE_FORMAT_EXTENSIBLE for >2 channels or >48 kHz;
        // unwrap to its standard PCM/IEEE float WaveFormat so SampleChannel accepts it directly.
        IWaveProvider waveSource = ReferenceEquals(standardFormat, stream.WaveFormat)
            ? stream
            : new StandardWaveFormatProvider(stream, standardFormat!);

        samples = new SampleChannel(waveSource, forceStereo: false);
        return true;
    }

    private static bool TryGetDirectStandardFormat(WaveFormat format, out WaveFormat? standardFormat)
    {
        standardFormat = null;
        if (format.Channels <= 0 || format.SampleRate <= 0)
        {
            return false;
        }

        switch (format.Encoding)
        {
            case WaveFormatEncoding.Pcm when format.BitsPerSample is 8 or 16 or 24 or 32:
            case WaveFormatEncoding.IeeeFloat when format.BitsPerSample == 32:
                standardFormat = format;
                return true;

            case WaveFormatEncoding.Extensible:
                if (!TryGetExtensibleSubFormat(format, out var subFormat))
                {
                    return false;
                }

                if (subFormat == AudioMediaSubtypes.MEDIASUBTYPE_PCM && format.BitsPerSample is 8 or 16 or 24 or 32)
                {
                    standardFormat = new WaveFormat(format.SampleRate, format.BitsPerSample, format.Channels);
                    return true;
                }

                if (subFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT && format.BitsPerSample == 32)
                {
                    standardFormat = WaveFormat.CreateIeeeFloatWaveFormat(format.SampleRate, format.Channels);
                    return true;
                }

                return false;

            default:
                return false;
        }
    }

    private static bool TryGetExtensibleSubFormat(WaveFormat format, out Guid subFormat)
    {
        if (format is WaveFormatExtensible extensible)
        {
            subFormat = extensible.SubFormat;
            return true;
        }

        // WaveFileReader deserializes WAVE_FORMAT_EXTENSIBLE headers into WaveFormatExtraData:
        // bytes 0..1 = wValidBitsPerSample, 2..5 = dwChannelMask, 6..21 = SubFormat GUID.
        if (format is WaveFormatExtraData { ExtraData.Length: >= 22 } extraData)
        {
            subFormat = new Guid(extraData.ExtraData.AsSpan(6, 16));
            return true;
        }

        subFormat = Guid.Empty;
        return false;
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

    private sealed class StandardWaveFormatProvider(IWaveProvider source, WaveFormat standardFormat) : IWaveProvider
    {
        public WaveFormat WaveFormat => standardFormat;

        public int Read(Span<byte> buffer) => source.Read(buffer);
    }
}
