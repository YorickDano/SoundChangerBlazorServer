using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundChanger.Core.Models;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Opens audio files for the NAudio.Core sample pipeline identically on every platform
/// without writing temporary WAV files to disk.
/// Standard uncompressed WAV and AIFF files (including WAVE_FORMAT_EXTENSIBLE PCM/IEEE float,
/// ≤ 2 channels, 8–48 kHz) are read directly in-process; all compressed, multichannel, hi-res,
/// or non-standard formats (MP3, OGG, FLAC, M4A, AIFC, ADPCM WAV, etc.) are streamed directly
/// from FFmpeg as 32-bit IEEE float PCM over stdout.
/// </summary>
public sealed class AudioInput : ISampleProvider, IDisposable
{
    private readonly ISampleProvider _samples;
    private readonly IDisposable _owner;
    private bool _disposed;

    private AudioInput(
        ISampleProvider samples,
        IDisposable owner,
        TimeSpan totalTime,
        TimeSpan actualStartOffset)
    {
        _samples = samples;
        _owner = owner;
        TotalTime = totalTime;
        ActualStartOffset = actualStartOffset;
    }

    public WaveFormat WaveFormat => _samples.WaveFormat;

    public TimeSpan TotalTime { get; }

    /// <summary>
    /// Exact offset within the source audio that was already skipped via direct stream seek
    /// or FFmpeg <c>-ss</c> when opening the input.
    /// </summary>
    public TimeSpan ActualStartOffset { get; }

    public static bool IsDirectFormat(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".wav" or ".aiff" or ".aif";

    public static async Task<AudioInput> OpenAsync(
        string path,
        CancellationToken cancellationToken = default) =>
        await OpenAsync(
            path,
            startOffset: null,
            maxDuration: null,
            knownMediaInfo: null,
            cancellationToken).ConfigureAwait(false);

    public static async Task<AudioInput> OpenAsync(
        string path,
        TimeSpan? startOffset,
        TimeSpan? maxDuration = null,
        AudioMediaInfo? knownMediaInfo = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Audio file '{path}' was not found.", path);
        }

        var directInput = OpenDirectOrNull(path, startOffset, cancellationToken);
        if (directInput is not null)
        {
            return directInput;
        }

        var probed = knownMediaInfo is { Duration.Ticks: > 0, SampleRateHz: > 0, Channels: > 0 }
            ? knownMediaInfo.Value
            : await MediaProbe.ProbeOrThrowAsync(path, cancellationToken).ConfigureAwait(false);

        var reader = FfmpegPcmReader.Start(
            path,
            probed.SampleRateHz,
            probed.Channels,
            probed.Duration,
            startOffset,
            maxDuration,
            cancellationToken);

        return new AudioInput(reader, reader, reader.TotalTime, reader.ActualStartOffset);
    }

    /// <summary>
    /// Reads uncompressed WAV/AIFF header metadata directly without decoding samples.
    /// Returns <see langword="false"/> for compressed, non-standard, or renamed files.
    /// </summary>
    internal static bool TryProbeDirect(string path, out AudioMediaInfo info)
    {
        info = default;
        var extension = Path.GetExtension(path).ToLowerInvariant();

        WaveStream? stream = null;
        try
        {
            stream = extension switch
            {
                ".wav" => new WaveFileReader(path),
                ".aiff" or ".aif" => new AiffFileReader(path),
                _ => null
            };

            if (stream is null || !TryGetDirectStandardFormat(stream.WaveFormat, out var standardFormat))
            {
                return false;
            }

            info = new AudioMediaInfo(
                stream.TotalTime,
                standardFormat!.SampleRate,
                standardFormat.Channels);
            return info.Duration > TimeSpan.Zero;
        }
        catch (Exception ex) when (ex is FormatException or NotSupportedException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    /// <summary>
    /// Opens an uncompressed WAV or AIFF file directly in-process with permissive sharing
    /// (<see cref="FileShare.ReadWrite"/> | <see cref="FileShare.Delete"/>) for peak extraction,
    /// returning <see langword="null"/> for compressed or non-standard files so callers fall back to FFmpeg.
    /// </summary>
    internal static AudioInput? OpenDirectForPeaksOrNull(
        string path,
        out long exactTotalFrames,
        CancellationToken cancellationToken = default) =>
        OpenDirectCore(
            path,
            startOffset: null,
            FileShare.ReadWrite | FileShare.Delete,
            out exactTotalFrames,
            cancellationToken);

    public int Read(Span<float> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _samples.Read(buffer);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _owner.Dispose();
    }

    private static AudioInput? OpenDirectOrNull(
        string path,
        TimeSpan? startOffset,
        CancellationToken cancellationToken) =>
        OpenDirectCore(
            path,
            startOffset,
            FileShare.Read,
            out _,
            cancellationToken);

    private static AudioInput? OpenDirectCore(
        string path,
        TimeSpan? startOffset,
        FileShare fileShare,
        out long exactTotalFrames,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        exactTotalFrames = 0;

        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".wav" or ".aiff" or ".aif"))
        {
            return null;
        }

        FileStream? fileStream = null;
        WaveStream? stream = null;
        try
        {
            fileStream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                fileShare);

            stream = extension == ".wav"
                ? new WaveFileReader(fileStream)
                : new AiffFileReader(fileStream);

            if (!TryCreateSampleChannel(stream, out var samples))
            {
                stream.Dispose();
                fileStream.Dispose();
                return null;
            }

            exactTotalFrames = stream.WaveFormat.BlockAlign > 0
                ? stream.Length / stream.WaveFormat.BlockAlign
                : 0;

            var actualOffset = TimeSpan.Zero;
            if (startOffset is { } requested && requested > TimeSpan.Zero && stream.CanSeek && stream.WaveFormat.BlockAlign > 0)
            {
                var targetFrames = (long)Math.Floor(requested.TotalSeconds * stream.WaveFormat.SampleRate);
                var targetByte = Math.Clamp(targetFrames * stream.WaveFormat.BlockAlign, 0, stream.Length);
                targetByte -= targetByte % stream.WaveFormat.BlockAlign;
                stream.Position = targetByte;
                var actualFrames = targetByte / stream.WaveFormat.BlockAlign;
                actualOffset = TimeSpan.FromSeconds((double)actualFrames / stream.WaveFormat.SampleRate);
            }

            var owner = new CompositeDisposable(stream, fileStream);
            return new AudioInput(samples!, owner, stream.TotalTime, actualOffset);
        }
        catch (Exception ex) when (ex is FormatException or NotSupportedException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            // Non-standard, renamed, or compressed WAV/AIFF (e.g. ADPCM, mu-law, AIFC, non-RIFF) falls back to FFmpeg.
            stream?.Dispose();
            fileStream?.Dispose();
            exactTotalFrames = 0;
            return null;
        }
        catch
        {
            stream?.Dispose();
            fileStream?.Dispose();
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

        // FFmpeg and modern DAWs emit WAVE_FORMAT_EXTENSIBLE for formats like 24-bit stereo;
        // unwrap to its standard PCM/IEEE float WaveFormat so SampleChannel accepts it directly
        // (>2 channels and rates outside 8–48 kHz are routed to FFmpeg in TryGetDirectStandardFormat).
        IWaveProvider waveSource = ReferenceEquals(standardFormat, stream.WaveFormat)
            ? stream
            : new StandardWaveFormatProvider(stream, standardFormat!);

        samples = new SampleChannel(waveSource, forceStereo: false);
        return true;
    }

    private static bool TryGetDirectStandardFormat(WaveFormat format, out WaveFormat? standardFormat)
    {
        standardFormat = null;
        // Direct in-process path only for the internal format; everything else goes through FFmpeg (-ac <= 2, -ar 8–48 kHz).
        if (format.Channels is <= 0 or > MediaProbe.MaxInternalChannels
            || format.SampleRate is < MediaProbe.MinInternalSampleRateHz or > MediaProbe.MaxInternalSampleRateHz)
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

    private sealed class CompositeDisposable(IDisposable first, IDisposable second) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                first.Dispose();
            }
            finally
            {
                second.Dispose();
            }
        }
    }
}
