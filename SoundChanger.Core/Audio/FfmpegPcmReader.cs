using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using NAudio.Wave;
using SoundChanger.Core.Services;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Streams decoded 32-bit IEEE float PCM directly from an FFmpeg child process over stdout
/// (<c>ffmpeg ... -f f32le pipe:1</c>) with zero temporary WAV files on disk.
/// Enforces protocol/format/codec whitelists, <c>-vn -sn -dn -map 0:a:0</c>, channel/sample-rate
/// caps (<c>-ac &lt;= 2</c>, <c>-ar &lt;= 48000</c>), unconditional <c>-t</c> and <c>-fs</c>
/// limits, frame-aligned reads, async stderr draining, duration deviation checks, and
/// process-tree termination on cancel/dispose.
/// </summary>
internal sealed class FfmpegPcmReader : ISampleProvider, IDisposable
{
    private const int BytesPerFloat = sizeof(float);
    private const int ReadChunkBytes = 32 * 1024;
    private const int ProcessExitWaitMs = 5_000;
    private const long PipeFsHeadroomBytes = 64 * 1024;

    private readonly string _sourcePath;
    private readonly Process _process;
    private readonly Stream _stdout;
    private readonly Task<string> _stderrTask;
    private readonly CancellationToken _cancellationToken;
    private readonly CancellationTokenRegistration _cancellationRegistration;
    private readonly TimeSpan? _expectedDecodedDuration;
    private readonly TimeSpan? _maxDuration;
    private readonly long? _maxAllowedFrames;
    private readonly int _frameBytes;
    private readonly byte[] _byteBuffer;
    private int _leftoverBytes;
    private long _decodedFrames;
    private bool _eof;
    private bool _disposed;

    private FfmpegPcmReader(
        string sourcePath,
        Process process,
        Task<string> stderrTask,
        WaveFormat waveFormat,
        TimeSpan totalTime,
        TimeSpan actualStartOffset,
        TimeSpan? expectedDecodedDuration,
        TimeSpan? maxDuration,
        CancellationToken cancellationToken)
    {
        _sourcePath = sourcePath;
        _process = process;
        _stdout = process.StandardOutput.BaseStream;
        _stderrTask = stderrTask;
        WaveFormat = waveFormat;
        TotalTime = totalTime;
        ActualStartOffset = actualStartOffset;
        _expectedDecodedDuration = expectedDecodedDuration;
        _maxDuration = maxDuration;
        _cancellationToken = cancellationToken;
        _frameBytes = waveFormat.Channels * BytesPerFloat;
        _byteBuffer = new byte[Math.Max(ReadChunkBytes, _frameBytes * 256)];

        if (maxDuration is { } limit && limit > TimeSpan.Zero)
        {
            var limitSeconds = limit.TotalSeconds + MediaProbe.MinDurationToleranceSeconds;
            _maxAllowedFrames = (long)Math.Ceiling(limitSeconds * waveFormat.SampleRate);
        }

        _cancellationRegistration = cancellationToken.Register(static state =>
        {
            FfmpegProcessHelper.TryKillProcessTree((Process)state!);
        }, _process);
    }

    public WaveFormat WaveFormat { get; }

    public TimeSpan TotalTime { get; }

    public TimeSpan ActualStartOffset { get; }

    public static FfmpegPcmReader Start(
        string path,
        int probedSampleRateHz,
        int probedChannels,
        TimeSpan probedDuration,
        TimeSpan? startOffset = null,
        TimeSpan? maxDuration = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var effectiveChannels = FfmpegProcessHelper.ClampInternalChannels(probedChannels);
        var effectiveSampleRate = FfmpegProcessHelper.ClampInternalSampleRate(probedSampleRateHz) ?? 44_100;

        var clampedStartOffset = startOffset is { } offset && offset > TimeSpan.Zero
            ? offset
            : TimeSpan.Zero;

        TimeSpan? expectedDecoded = null;
        if (probedDuration > TimeSpan.Zero)
        {
            var remaining = probedDuration - clampedStartOffset;
            if (remaining > TimeSpan.Zero)
            {
                expectedDecoded = remaining;
            }
        }

        var tLimitSeconds = FfmpegProcessHelper.ComputeBoundedDurationCapSeconds(
            expectedDecoded,
            maxDuration,
            AudioProcessor.DefaultMaxOutputDuration);
        var fsLimitBytes = (long)Math.Ceiling(tLimitSeconds * effectiveSampleRate * effectiveChannels * BytesPerFloat)
            + PipeFsHeadroomBytes;

        var startInfo = FfmpegProcessHelper.CreateHardenedInputStartInfo(path, clampedStartOffset);
        startInfo.ArgumentList.Add("-t");
        startInfo.ArgumentList.Add(tLimitSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-fs");
        startInfo.ArgumentList.Add(fsLimitBytes.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-ac");
        startInfo.ArgumentList.Add(effectiveChannels.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-ar");
        startInfo.ArgumentList.Add(effectiveSampleRate.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("f32le");
        startInfo.ArgumentList.Add("pipe:1");

        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"Could not start FFmpeg to decode '{path}'.");
            }
        }
        catch
        {
            process.Dispose();
            throw;
        }

        var stderrTask = FfmpegProcessHelper.DrainBoundedAsync(process.StandardError);
        var waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(effectiveSampleRate, effectiveChannels);

        return new FfmpegPcmReader(
            path,
            process,
            stderrTask,
            waveFormat,
            probedDuration,
            clampedStartOffset,
            expectedDecoded,
            maxDuration,
            cancellationToken);
    }

    public int Read(Span<float> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _cancellationToken.ThrowIfCancellationRequested();

        if (_eof || buffer.Length < WaveFormat.Channels)
        {
            return 0;
        }

        var maxFramesToReturn = buffer.Length / WaveFormat.Channels;
        var maxTotalBytes = Math.Min(maxFramesToReturn * _frameBytes, _byteBuffer.Length);

        while (true)
        {
            var maxBytesToRead = maxTotalBytes - _leftoverBytes;
            int bytesRead;
            try
            {
                bytesRead = _stdout.Read(_byteBuffer, _leftoverBytes, maxBytesToRead);
            }
            catch (IOException) when (_cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(_cancellationToken);
            }

            if (bytesRead == 0)
            {
                _eof = true;
                CompleteAndValidateOnEof();
                return 0;
            }

            var totalBytes = _leftoverBytes + bytesRead;
            var completeFrames = totalBytes / _frameBytes;
            if (completeFrames == 0)
            {
                // Pipe chunk delivered less than a single frame; accumulate until a full frame arrives.
                _leftoverBytes = totalBytes;
                continue;
            }

            var consumedBytes = completeFrames * _frameBytes;
            var sampleCount = completeFrames * WaveFormat.Channels;
            CopyLittleEndianFloats(_byteBuffer.AsSpan(0, consumedBytes), buffer[..sampleCount]);

            var remainder = totalBytes - consumedBytes;
            if (remainder > 0)
            {
                Buffer.BlockCopy(_byteBuffer, consumedBytes, _byteBuffer, 0, remainder);
            }

            _leftoverBytes = remainder;
            _decodedFrames += completeFrames;

            EnforceStreamingBounds();
            return sampleCount;
        }
    }

    private void EnforceStreamingBounds()
    {
        if (_maxAllowedFrames is { } limitFrames && _decodedFrames > limitFrames)
        {
            FfmpegProcessHelper.TryKillProcessTree(_process);
            var actual = TimeSpan.FromSeconds((double)_decodedFrames / WaveFormat.SampleRate);
            throw AudioLimitExceededException.TrackTooLong(actual, _maxDuration!.Value);
        }

        if (_expectedDecodedDuration is { } expected)
        {
            var upperBoundSeconds = expected.TotalSeconds * (1.0 + MediaProbe.MaxDurationDeviationRatio)
                + MediaProbe.MinDurationToleranceSeconds;
            var actualSeconds = (double)_decodedFrames / WaveFormat.SampleRate;
            if (actualSeconds > upperBoundSeconds)
            {
                FfmpegProcessHelper.TryKillProcessTree(_process);
                throw UserFacingException.UnreadableAudio();
            }
        }
    }

    private void CompleteAndValidateOnEof()
    {
        _cancellationToken.ThrowIfCancellationRequested();

        if (!_process.WaitForExit(ProcessExitWaitMs))
        {
            FfmpegProcessHelper.TryKillProcessTree(_process);
            _process.WaitForExit(1_000);
        }

        _cancellationToken.ThrowIfCancellationRequested();

        var stderr = GetStderrExcerpt();
        if (_process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(stderr)
                    ? $"FFmpeg could not decode '{_sourcePath}' (exit code {_process.ExitCode})."
                    : $"FFmpeg could not decode '{_sourcePath}' (exit code {_process.ExitCode}): {stderr}");
        }

        if (_decodedFrames == 0)
        {
            throw UserFacingException.UnreadableAudio();
        }

        var decodedDuration = TimeSpan.FromSeconds((double)_decodedFrames / WaveFormat.SampleRate);

        if (_maxDuration is { } maxDur && decodedDuration > maxDur + TimeSpan.FromSeconds(MediaProbe.MinDurationToleranceSeconds))
        {
            throw AudioLimitExceededException.TrackTooLong(decodedDuration, maxDur);
        }

        if (_expectedDecodedDuration is { } expected
            && MediaProbe.IsDurationDeviationExceeded(decodedDuration, expected))
        {
            throw UserFacingException.UnreadableAudio();
        }
    }

    private string GetStderrExcerpt()
    {
        try
        {
            if (_stderrTask.Wait(1_000))
            {
                return _stderrTask.Result.Trim();
            }
        }
        catch
        {
            // Ignore stderr drain errors during error reporting.
        }

        return string.Empty;
    }

    private static void CopyLittleEndianFloats(ReadOnlySpan<byte> sourceBytes, Span<float> destination)
    {
        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.Cast<byte, float>(sourceBytes).CopyTo(destination);
            return;
        }

        for (var i = 0; i < destination.Length; i++)
        {
            destination[i] = BinaryPrimitives.ReadSingleLittleEndian(sourceBytes.Slice(i * BytesPerFloat, BytesPerFloat));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cancellationRegistration.Dispose();

        try
        {
            // Early disposal (e.g. KeepSelection stopped at endFrame, or consumer failed) kills ffmpeg cleanly.
            if (!_process.HasExited)
            {
                FfmpegProcessHelper.TryKillProcessTree(_process);
                _process.WaitForExit(1_000);
            }
        }
        catch
        {
            // Ignore teardown race.
        }

        try
        {
            _stderrTask.Wait(500);
        }
        catch
        {
            // Ignore stderr drain cancellation.
        }

        _process.Dispose();
    }
}
