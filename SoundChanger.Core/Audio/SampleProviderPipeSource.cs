using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using FFMpegCore.Pipes;
using NAudio.Wave;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Streams samples from an <see cref="ISampleProvider"/> directly into an FFmpeg stdin pipe
/// as clamped 32-bit IEEE float little-endian PCM (<c>-f f32le</c>) using reusable buffers,
/// eliminating intermediate temporary WAV files and avoiding redundant 16-bit quantization
/// before LAME encoding.
/// </summary>
internal sealed class SampleProviderPipeSource : IPipeSource
{
    private const int DefaultSampleBufferLength = 8192;

    private static readonly Vector<float> MinVector = new(-1f);
    private static readonly Vector<float> MaxVector = new(1f);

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
        _pcmBuffer = new byte[alignedSamples * sizeof(float)];
    }

    internal bool DownstreamClosedEarly { get; private set; }

    public string GetStreamArguments() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"-f f32le -ar {_sampleRate} -ac {_channels}");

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

            var pcmBytes = ClampAndWriteLittleEndianFloats(_floatBuffer, read, _pcmBuffer);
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
                // Record early close so callers can reject silent exit-0 truncations, while still
                // allowing FFMpegCore to collect and surface any non-zero exit code / stderr.
                DownstreamClosedEarly = true;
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

    private static int ClampAndWriteLittleEndianFloats(float[] samples, int count, byte[] destination)
    {
        var span = samples.AsSpan(0, count);
        var i = 0;

        if (Vector.IsHardwareAccelerated && count >= Vector<float>.Count)
        {
            var simdLength = count - (count % Vector<float>.Count);
            for (; i < simdLength; i += Vector<float>.Count)
            {
                var slice = span.Slice(i, Vector<float>.Count);
                var vec = new Vector<float>(slice);
                var clamped = Vector.Min(Vector.Max(vec, MinVector), MaxVector);
                // Replace NaN lanes with 0 so invalid float samples never reach LAME.
                var sanitized = Vector.ConditionalSelect(Vector.Equals(vec, vec), clamped, Vector<float>.Zero);
                sanitized.CopyTo(slice);
            }
        }

        for (; i < count; i++)
        {
            var v = span[i];
            span[i] = float.IsNaN(v) ? 0f : Math.Clamp(v, -1f, 1f);
        }

        var byteCount = count * sizeof(float);
        if (BitConverter.IsLittleEndian)
        {
            Buffer.BlockCopy(samples, 0, destination, 0, byteCount);
            return byteCount;
        }

        for (var j = 0; j < count; j++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(destination.AsSpan(j * sizeof(float), sizeof(float)), span[j]);
        }

        return byteCount;
    }
}
