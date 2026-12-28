using System.Buffers.Binary;
using NAudio.Wave;
using SoundChanger.Core.Audio;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.AudioDsp)]
public class SampleProviderPipeSourceTests
{
    [Fact]
    public void GetStreamArguments_IsF32le()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        var pipeSource = new SampleProviderPipeSource(new ArraySampleProvider([], format));

        Assert.Equal("-f f32le -ar 48000 -ac 2", pipeSource.GetStreamArguments());
    }

    [Fact]
    public async Task WriteAsync_WritesLeFloats_ClampedToUnity()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(44_100, 1);
        float[] input = [1.5f, -2.0f, 0.25f, float.NaN, float.PositiveInfinity, float.NegativeInfinity, -1.0f, 1.0f, 0.0f];
        var pipeSource = new SampleProviderPipeSource(new ArraySampleProvider(input, format));

        await using var sink = new MemoryStream();
        await pipeSource.WriteAsync(sink, TestContext.Current.CancellationToken);

        var bytes = sink.ToArray();
        Assert.Equal(input.Length * sizeof(float), bytes.Length);

        var decoded = new float[input.Length];
        for (var i = 0; i < decoded.Length; i++)
        {
            decoded[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * sizeof(float), sizeof(float)));
        }

        Assert.Equal([1.0f, -1.0f, 0.25f, 0.0f, 1.0f, -1.0f, -1.0f, 1.0f, 0.0f], decoded);
        Assert.False(pipeSource.DownstreamClosedEarly);
    }

    [Fact]
    public async Task WriteAsync_BrokenPipeDuringWrite_SetsFlag()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(44_100, 2);
        var source = new ArraySampleProvider(new float[44_100 * 2], format);
        var pipeSource = new SampleProviderPipeSource(source);
        await using var brokenPipe = new BrokenPipeStream(failAfterWrites: 1);

        // Broken pipe without cancellation exits cleanly so FFMpegCore can report any child exit code,
        // while flagging early closure so callers reject silent exit-0 truncations.
        await pipeSource.WriteAsync(brokenPipe, TestContext.Current.CancellationToken);

        Assert.Equal(2, brokenPipe.WriteCalls);
        Assert.True(pipeSource.DownstreamClosedEarly);
    }

    [Fact]
    public async Task WriteAsync_BrokenPipeAtFlush_DoesNotSetFlag()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(44_100, 1);
        var source = new ArraySampleProvider([0.1f, 0.2f, 0.3f], format);
        var pipeSource = new SampleProviderPipeSource(source);
        await using var flushFailPipe = new BrokenPipeStream(failAfterWrites: int.MaxValue, failOnFlush: true);

        await pipeSource.WriteAsync(flushFailPipe, TestContext.Current.CancellationToken);

        Assert.Equal(1, flushFailPipe.WriteCalls);
        Assert.False(pipeSource.DownstreamClosedEarly);
    }

    [Fact]
    public async Task WriteAsync_SourceReadError_StillPropagates()
    {
        var pipeSource = new SampleProviderPipeSource(new FailingSampleProvider());
        await using var sink = new MemoryStream();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            pipeSource.WriteAsync(sink, TestContext.Current.CancellationToken));
    }

    private sealed class BrokenPipeStream(int failAfterWrites, bool failOnFlush = false) : Stream
    {
        public int WriteCalls { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get; set; }

        public override void Flush()
        {
            if (failOnFlush)
            {
                throw new IOException("Pipe closed at EOF.");
            }
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flush();
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteCalls++;
            if (WriteCalls > failAfterWrites)
            {
                throw new IOException("Pipe is broken.");
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingSampleProvider : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(44_100, 2);

        public int Read(Span<float> buffer) => throw new InvalidOperationException("Upstream decode failed.");
    }
}
