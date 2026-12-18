using System.Buffers.Binary;
using System.Globalization;
using FFMpegCore.Pipes;
using NAudio.Wave;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Streams samples from an <see cref="ISampleProvider"/> directly into an FFmpeg stdin pipe
/// as 16-bit signed little-endian PCM (<c>-f s16le</c>) using reusable buffers, eliminating
/// intermediate temporary WAV files when encoding to MP3.
/// </summary>
internal sealed class SampleProviderPipeSource : IPipeSource
{
    private const int DefaultSampleBufferLength = 8192;

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _sampleRate;
    private readonly float[] _floatBuffer;
    private readonly byte[] _pcmBuffer;

    public SampleProviderPipeSource(ISampleProvider source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _channels = source.WaveFormat.Channels;
        _sampleRate = source.WaveFormat.SampleRate;

        if (_channels <= 0 || _sampleRate <= 0)
        {
            throw new ArgumentException("Audio source must have a valid positive sample rate and channel count.", nameof(source));
        }

        // Keep sample buffer frame-aligned so providers that require channel-multiple buffers
        // (such as LimiterSampleProvider) never receive misaligned spans.
        var alignedSamples = Math.Max(_channels, (DefaultSampleBufferLength / _channels) * _channels);
        _floatBuffer = new float[alignedSamples];
        _pcmBuffer = new byte[alignedSamples * sizeof(short)];
    }

    public string GetStreamArguments() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"-f s16le -ar {_sampleRate} -ac {_channels}");

    public async Task WriteAsync(Stream outputStream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outputStream);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var read = _source.Read(_floatBuffer.AsSpan());
            if (read <= 0)
            {
                break;
            }

            var pcmBytes = ConvertFloatToPcm16(_floatBuffer.AsSpan(0, read), _pcmBuffer.AsSpan());
            try
            {
                await outputStream.WriteAsync(_pcmBuffer.AsMemory(0, pcmBytes), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (IOException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (IOException)
            {
                // Downstream FFmpeg closed the pipe early (e.g. hit -t/-fs or exited with an error).
                // Stop writing cleanly so FFMpegCore can collect and surface the real exit code / stderr.
                return;
            }
        }

        try
        {
            await outputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (IOException)
        {
            // Downstream closed the pipe right at EOF.
        }
    }

    private static int ConvertFloatToPcm16(ReadOnlySpan<float> samples, Span<byte> destination)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            var clamped = Math.Clamp(samples[i], -1f, 1f);
            var quantized = (short)Math.Clamp((int)MathF.Round(clamped * 32767f), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(i * sizeof(short), sizeof(short)), quantized);
        }

        return samples.Length * sizeof(short);
    }
}
