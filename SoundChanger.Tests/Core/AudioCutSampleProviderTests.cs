using NAudio.Wave;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.AudioDsp)]
public class AudioCutSampleProviderTests
{
    private static readonly WaveFormat Mono1000Hz = WaveFormat.CreateIeeeFloatWaveFormat(1000, 1);
    private static readonly WaveFormat Stereo1000Hz = WaveFormat.CreateIeeeFloatWaveFormat(1000, 2);

    [Fact]
    public void KeepSelection_ExtractsExactSampleRange()
    {
        var samples = new float[4000];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (i / 1000 + 1) * 0.1f;
        }

        var provider = new AudioCutSampleProvider(
            new ArraySampleProvider(samples, Mono1000Hz),
            TimeSpan.FromSeconds(4),
            new AudioCutSettings
            {
                StartSeconds = 1.0,
                EndSeconds = 2.5,
                Mode = AudioCutMode.KeepSelection
            });

        var output = ReadAll(provider, chunkSize: 137);

        Assert.Equal(1500, output.Length);
        Assert.All(output[..1000], s => Assert.Equal(0.2f, s, precision: 5));
        Assert.All(output[1000..], s => Assert.Equal(0.3f, s, precision: 5));
    }

    [Fact]
    public void KeepSelection_AppliesSmoothFadeInAndFadeOut()
    {
        var samples = Enumerable.Repeat(1.0f, 2000).ToArray();

        var provider = new AudioCutSampleProvider(
            new ArraySampleProvider(samples, Mono1000Hz),
            TimeSpan.FromSeconds(2),
            new AudioCutSettings
            {
                StartSeconds = 0.0,
                EndSeconds = 2.0,
                FadeInSeconds = 0.5,
                FadeOutSeconds = 0.5,
                Mode = AudioCutMode.KeepSelection
            });

        var output = ReadAll(provider, chunkSize: 256);

        Assert.Equal(2000, output.Length);
        Assert.InRange(output[0], 0.0f, 0.001f);
        Assert.InRange(output[250], 0.45f, 0.55f);
        Assert.InRange(output[1000], 0.999f, 1.001f);
        Assert.InRange(output[1750], 0.45f, 0.55f);
        Assert.InRange(output[^1], 0.0f, 0.001f);
    }

    [Fact]
    public void KeepSelection_ScalesOverlappingFadesWithoutArtifacts()
    {
        var samples = Enumerable.Repeat(0.8f, 1000).ToArray();

        var provider = new AudioCutSampleProvider(
            new ArraySampleProvider(samples, Mono1000Hz),
            TimeSpan.FromSeconds(1),
            new AudioCutSettings
            {
                StartSeconds = 0.0,
                EndSeconds = 1.0,
                FadeInSeconds = 2.0,
                FadeOutSeconds = 2.0,
                Mode = AudioCutMode.KeepSelection
            });

        var output = ReadAll(provider, chunkSize: 128);

        Assert.Equal(1000, output.Length);
        Assert.All(output, s => Assert.True(float.IsFinite(s)));
        Assert.InRange(output[0], 0.0f, 0.01f);
        Assert.InRange(output[500], 0.75f, 0.81f);
        Assert.InRange(output[^1], 0.0f, 0.01f);
    }

    [Fact]
    public void RemoveSelection_DeletesMiddleSegmentAndStitchesEnds()
    {
        var samples = new float[4000 * 2];
        for (var f = 0; f < 4000; f++)
        {
            var val = f < 1000 ? 0.2f : f < 3000 ? 0.9f : 0.5f;
            samples[f * 2] = val;
            samples[f * 2 + 1] = -val;
        }

        var provider = new AudioCutSampleProvider(
            new ArraySampleProvider(samples, Stereo1000Hz),
            TimeSpan.FromSeconds(4),
            new AudioCutSettings
            {
                StartSeconds = 1.0,
                EndSeconds = 3.0,
                Mode = AudioCutMode.RemoveSelection
            });

        var output = ReadAll(provider, chunkSize: 300);

        Assert.Equal(2000 * 2, output.Length);
        Assert.Equal(0.2f, output[0], precision: 5);
        Assert.Equal(-0.2f, output[1], precision: 5);
        Assert.Equal(0.2f, output[1998], precision: 5);
        Assert.Equal(0.5f, output[2000], precision: 5);
        Assert.Equal(-0.5f, output[2001], precision: 5);
    }

    [Fact]
    public void RemoveSelection_WithCrossfade_BlendsSpliceSmoothly()
    {
        var samples = new float[3000];
        Array.Fill(samples, 1.0f, 0, 1000);
        Array.Fill(samples, 0.0f, 1000, 1000);
        Array.Fill(samples, -1.0f, 2000, 1000);

        var provider = new AudioCutSampleProvider(
            new ArraySampleProvider(samples, Mono1000Hz),
            TimeSpan.FromSeconds(3),
            new AudioCutSettings
            {
                StartSeconds = 1.0,
                EndSeconds = 2.0,
                CrossfadeSeconds = 0.2,
                Mode = AudioCutMode.RemoveSelection
            });

        var output = ReadAll(provider, chunkSize: 111);

        Assert.Equal(1800, output.Length);
        Assert.Equal(1.0f, output[799], precision: 5);
        Assert.InRange(output[900], -0.05f, 0.05f);
        Assert.Equal(-1.0f, output[1000], precision: 5);
    }

    [Fact]
    public void RemoveSelection_CanRemoveFromStartOrToEnd()
    {
        var samples = new float[2000];
        Array.Fill(samples, 0.3f, 0, 1000);
        Array.Fill(samples, 0.7f, 1000, 1000);

        var trimHead = new AudioCutSampleProvider(
            new ArraySampleProvider(samples, Mono1000Hz),
            TimeSpan.FromSeconds(2),
            new AudioCutSettings { StartSeconds = 0.0, EndSeconds = 1.0, Mode = AudioCutMode.RemoveSelection });

        var headResult = ReadAll(trimHead);
        Assert.Equal(1000, headResult.Length);
        Assert.All(headResult, s => Assert.Equal(0.7f, s, precision: 5));

        var trimTail = new AudioCutSampleProvider(
            new ArraySampleProvider(samples, Mono1000Hz),
            TimeSpan.FromSeconds(2),
            new AudioCutSettings { StartSeconds = 1.0, EndSeconds = 2.0, Mode = AudioCutMode.RemoveSelection });

        var tailResult = ReadAll(trimTail);
        Assert.Equal(1000, tailResult.Length);
        Assert.All(tailResult, s => Assert.Equal(0.3f, s, precision: 5));
    }

    [Fact]
    public void RemoveSelection_RejectsRemovingEntireTrack()
    {
        var samples = new float[1000];

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new AudioCutSampleProvider(
                new ArraySampleProvider(samples, Mono1000Hz),
                TimeSpan.FromSeconds(1),
                new AudioCutSettings
                {
                    StartSeconds = 0.0,
                    EndSeconds = 1.0,
                    Mode = AudioCutMode.RemoveSelection
                }));
    }

    [Fact]
    public void SkipAndRead_WithOddChunkSource_PreservesStereoChannelAlignment()
    {
        // Stereo 1000 Hz, 3 seconds: left = +0.4, right = -0.4.
        var samples = new float[3000 * 2];
        for (var f = 0; f < 3000; f++)
        {
            samples[f * 2] = 0.4f;
            samples[f * 2 + 1] = -0.4f;
        }

        var oddChunkSource = new MaxChunkSampleProvider(samples, Stereo1000Hz, maxSamplesPerRead: 7);
        var provider = new AudioCutSampleProvider(
            oddChunkSource,
            TimeSpan.FromSeconds(3),
            new AudioCutSettings
            {
                StartSeconds = 1.0,
                EndSeconds = 2.0,
                Mode = AudioCutMode.KeepSelection
            });

        var output = ReadAll(provider, chunkSize: 64);

        Assert.Equal(1000 * 2, output.Length);
        for (var f = 0; f < 1000; f++)
        {
            Assert.Equal(0.4f, output[f * 2], precision: 5);
            Assert.Equal(-0.4f, output[f * 2 + 1], precision: 5);
        }
    }

    [Fact]
    public void RemoveSelection_WithCrossfade_HandlesShortPartBGracefully()
    {
        // Metadata claims 3.0s, but actual stream ends after 2.05s (Part B has only 0.05s vs 0.2s crossfade).
        var samples = new float[2050];
        Array.Fill(samples, 1.0f, 0, 1000);
        Array.Fill(samples, 0.0f, 1000, 1000);
        Array.Fill(samples, 0.5f, 2000, 50);

        var provider = new AudioCutSampleProvider(
            new ArraySampleProvider(samples, Mono1000Hz),
            TimeSpan.FromSeconds(3),
            new AudioCutSettings
            {
                StartSeconds = 1.0,
                EndSeconds = 2.0,
                CrossfadeSeconds = 0.2,
                Mode = AudioCutMode.RemoveSelection
            });

        var output = ReadAll(provider, chunkSize: 128);

        Assert.Equal(1000, output.Length);
        Assert.All(output, s => Assert.True(float.IsFinite(s)));
        Assert.Equal(1.0f, output[799], precision: 5);
        Assert.InRange(output[^1], 0.0f, 0.02f); // Decays cleanly to silence rather than abrupt pop
    }

    [Fact]
    public void RemoveWithCrossfade_SamplesOutsideSplice_AreUnchanged()
    {
        const int sampleRate = 48_000;
        const int totalFrames = sampleRate * 3;
        var samples = new float[totalFrames * 2];
        for (var f = 0; f < totalFrames; f++)
        {
            var s = 0.96f * MathF.Sin(2f * MathF.PI * 440f * f / sampleRate);
            samples[f * 2] = s;
            samples[f * 2 + 1] = -s;
        }

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
        var provider = new AudioCutSampleProvider(
            new ArraySampleProvider(samples, format),
            TimeSpan.FromSeconds(3),
            new AudioCutSettings
            {
                StartSeconds = 1.0,
                EndSeconds = 2.0,
                CrossfadeSeconds = 0.25,
                Mode = AudioCutMode.RemoveSelection
            });

        var output = ReadAll(provider, chunkSize: 1024);

        var cfFrames = (int)Math.Round(0.25 * sampleRate);
        var startFrame = sampleRate;
        var endFrame = sampleRate * 2;
        var spliceStartFrame = startFrame - cfFrames;
        var expectedOutputFrames = totalFrames - (endFrame - startFrame) - cfFrames;
        Assert.Equal(expectedOutputFrames * 2, output.Length);

        // Before splice: [0, start - cf) matches source [0, start - cf) bit-for-bit.
        for (var f = 0; f < spliceStartFrame; f++)
        {
            Assert.Equal(samples[f * 2], output[f * 2]);
            Assert.Equal(samples[f * 2 + 1], output[f * 2 + 1]);
        }

        // After splice: [start, expectedOutputFrames) matches source [end + cf, totalFrames) bit-for-bit.
        var afterSpliceFrames = expectedOutputFrames - startFrame;
        for (var f = 0; f < afterSpliceFrames; f++)
        {
            var outIdx = (startFrame + f) * 2;
            var srcIdx = (endFrame + cfFrames + f) * 2;
            Assert.Equal(samples[srcIdx], output[outIdx]);
            Assert.Equal(samples[srcIdx + 1], output[outIdx + 1]);
        }
    }

    [Fact]
    public void RemoveWithCrossfade_CorrelatedFullScale_PeakAtMostUnity()
    {
        const int sampleRate = 48_000;
        const int totalFrames = sampleRate * 3;
        var samples = new float[totalFrames];
        for (var f = 0; f < totalFrames; f++)
        {
            samples[f] = 0.98f * MathF.Sin(2f * MathF.PI * 440f * f / sampleRate);
        }

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
        var provider = new AudioCutSampleProvider(
            new ArraySampleProvider(samples, format),
            TimeSpan.FromSeconds(3),
            new AudioCutSettings
            {
                StartSeconds = 1.0,
                EndSeconds = 2.0,
                CrossfadeSeconds = 0.25,
                Mode = AudioCutMode.RemoveSelection
            });

        var output = ReadAll(provider, chunkSize: 1024);

        Assert.All(output, sample => Assert.InRange(sample, -1.0f, 1.0f));

        // Verify no flat-top runs of >= 3 equal magnitude samples >= 0.999 inside the splice zone.
        var spliceStart = sampleRate - (int)Math.Round(0.25 * sampleRate);
        var spliceLength = (int)Math.Round(0.25 * sampleRate);
        AudioAssertions.AssertNoFlatTopRuns(output.AsSpan(spliceStart, spliceLength));
    }

    [Fact]
    public void Remove_SourceLonger_WithFadeOut_StopsAtPlannedLength()
    {
        // Probed duration claims 10.0 s, actual decoded stream is 1.04x longer (10.4 s).
        var actualSamples = Enumerable.Repeat(0.8f, 10_400).ToArray();
        var provider = new AudioCutSampleProvider(
            new ArraySampleProvider(actualSamples, Mono1000Hz),
            TimeSpan.FromSeconds(10.0),
            new AudioCutSettings
            {
                StartSeconds = 2.0,
                EndSeconds = 4.0,
                FadeOutSeconds = 1.0,
                Mode = AudioCutMode.RemoveSelection
            });

        var output = ReadAll(provider, chunkSize: 137);

        // Planned output: 10.0 - 2.0 = 8.0 s = 8000 frames (no 400-frame silence tail).
        Assert.Equal(8_000, output.Length);
        Assert.InRange(output[^1], 0.0f, 0.001f);
        // No run of trailing zeros past the final faded sample (only the final sample reaches 0).
        Assert.True(output[^2] > 0f, $"Expected non-zero fade sample immediately before final frame, got {output[^2]}.");
    }

    [Fact]
    public void Remove_SourceLonger_NoFadeOut_StreamsToEof()
    {
        // Probed duration claims 10.0 s, actual decoded stream is 1.04x longer (10.4 s).
        var actualSamples = Enumerable.Repeat(0.8f, 10_400).ToArray();
        var provider = new AudioCutSampleProvider(
            new ArraySampleProvider(actualSamples, Mono1000Hz),
            TimeSpan.FromSeconds(10.0),
            new AudioCutSettings
            {
                StartSeconds = 2.0,
                EndSeconds = 4.0,
                FadeOutSeconds = 0.0,
                Mode = AudioCutMode.RemoveSelection
            });

        var output = ReadAll(provider, chunkSize: 137);

        // Without fade-out, streams the full actual tail: 10.4 - 2.0 = 8.4 s = 8400 frames.
        Assert.Equal(8_400, output.Length);
        Assert.Equal(0.8f, output[^1], precision: 5);
    }

    private static float[] ReadAll(ISampleProvider provider, int chunkSize = 256)
    {
        var result = new List<float>();
        var buffer = new float[chunkSize];

        while (true)
        {
            var read = provider.Read(buffer);
            if (read <= 0)
            {
                break;
            }

            for (var i = 0; i < read; i++)
            {
                result.Add(buffer[i]);
            }
        }

        return [.. result];
    }

    private sealed class MaxChunkSampleProvider(float[] samples, WaveFormat format, int maxSamplesPerRead) : ISampleProvider
    {
        private int _position;

        public WaveFormat WaveFormat => format;

        public int Read(Span<float> buffer)
        {
            var available = Math.Min(Math.Min(buffer.Length, maxSamplesPerRead), samples.Length - _position);
            samples.AsSpan(_position, available).CopyTo(buffer);
            _position += available;
            return available;
        }
    }
}
