using FFMpegCore;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundChanger.Core.Utils;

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

    public static bool IsDirectFormat(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".wav" or ".aiff" or ".aif";

    public static AudioInput Open(string path, CancellationToken cancellationToken = default)
    {
        var directInput = OpenDirectOrNull(path, cancellationToken);
        return directInput ?? DecodeWithFFmpeg(path, cancellationToken);
    }

    public static async Task<AudioInput> OpenAsync(string path, CancellationToken cancellationToken = default)
    {
        var directInput = OpenDirectOrNull(path, cancellationToken);
        return directInput ?? await DecodeWithFFmpegAsync(path, cancellationToken).ConfigureAwait(false);
    }

    private static AudioInput? OpenDirectOrNull(string path, CancellationToken cancellationToken)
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
            return wavInput;
        }

        if (extension is ".aiff" or ".aif" && TryOpenDirect(() => new AiffFileReader(path), out var aiffInput))
        {
            return aiffInput;
        }

        return null;
    }

    public int Read(Span<float> buffer) => _samples.Read(buffer);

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
            StorageFileHelper.TryDeleteFile(_temporaryPath);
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

        try
        {
            var decoded = BuildDecodeArguments(path, temporaryPath, cancellationToken).ProcessSynchronously();
            return OpenDecodedTempWav(path, temporaryPath, decoded.Success, cancellationToken);
        }
        catch
        {
            StorageFileHelper.TryDeleteFile(temporaryPath);
            throw;
        }
    }

    private static async Task<AudioInput> DecodeWithFFmpegAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var temporaryPath = CreateTemporaryWavPath();

        try
        {
            var decoded = await BuildDecodeArguments(path, temporaryPath, cancellationToken)
                .ProcessAsynchronously()
                .ConfigureAwait(false);
            return OpenDecodedTempWav(path, temporaryPath, decoded.Success, cancellationToken);
        }
        catch
        {
            StorageFileHelper.TryDeleteFile(temporaryPath);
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
            .FromFileInput(inputPath, options => MediaInspector.ApplySafeInputArguments(options))
            .OutputToFile(outputPath, overwrite: true, options => options
                .WithAudioCodec("pcm_f32le")
                .WithCustomArgument("-vn"))
            .CancellableThrough(cancellationToken);

    private static AudioInput OpenDecodedTempWav(
        string sourcePath,
        string temporaryPath,
        bool success,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!success)
        {
            throw new InvalidOperationException($"FFmpeg could not decode '{sourcePath}'.");
        }

        var decodedReader = new WaveFileReader(temporaryPath);
        try
        {
            if (!TryCreateSampleChannel(decodedReader, out var samples))
            {
                throw new InvalidOperationException($"Decoded WAV format for '{sourcePath}' is not supported.");
            }

            return new AudioInput(decodedReader, samples!, temporaryPath);
        }
        catch
        {
            decodedReader.Dispose();
            throw;
        }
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

    private sealed class StandardWaveFormatProvider(IWaveProvider source, WaveFormat standardFormat) : IWaveProvider
    {
        public WaveFormat WaveFormat => standardFormat;

        public int Read(Span<byte> buffer) => source.Read(buffer);
    }
}
