using SoundChanger.Tests.Testing.Attributes;
using System.Diagnostics;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Utils;
using SoundChanger.Tests.Testing.Audio;

namespace SoundChanger.Tests.Core;

public class CoverArtExtractorTests
{
    [Fact]
    public void BuildStartInfo_HasWhitelistsAndPixelMemoryLimits()
    {
        var args = string.Join(' ', CoverArtExtractor.BuildStartInfo("test file", 3).ArgumentList);
        Assert.Contains("-max_alloc 67108864", args);
        Assert.Contains("-max_streams 8", args);
        Assert.Contains("-max_pixels 16777216 -threads 1", args);
        Assert.Contains(MediaProbe.SafeInputArgs + ",mjpeg,png,bmp,gif,webp", args);
        Assert.Contains("-map 0:3 -an -sn -dn -frames:v 1", args);
        Assert.Equal($"-hide_banner -nostdin -v error {MediaProbe.SafeInputArgs} -i test -vn -sn -dn -map 0:a:0",
            string.Join(' ', FfmpegProcessHelper.CreateHardenedInputStartInfo("test").ArgumentList));

        var imageArgs = string.Join(' ', CoverArtExtractor.BuildImageStartInfo("thumb.img", "jpeg_pipe").ArgumentList);
        Assert.Contains("-max_alloc 67108864", imageArgs);
        Assert.Contains("-max_streams 8", imageArgs);
        Assert.Contains("-protocol_whitelist file", imageArgs);
        Assert.Contains("-format_whitelist jpeg_pipe", imageArgs);
        Assert.Contains("-f jpeg_pipe -i thumb.img", imageArgs);
        Assert.DoesNotContain("image2", imageArgs);
        Assert.Contains($"-codec_whitelist {MediaProbe.CoverArtCodecs}", imageArgs);
        Assert.Contains("-max_pixels 16777216 -threads 1", imageArgs);
        Assert.Contains("-map 0:v:0 -an -sn -dn -frames:v 1", imageArgs);

        Assert.Equal("jpeg_pipe", CoverArtExtractor.DetectStandaloneImageFormat([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Equal("png_pipe", CoverArtExtractor.DetectStandaloneImageFormat([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]));
        Assert.Equal("webp_pipe", CoverArtExtractor.DetectStandaloneImageFormat("RIFF\0\0\0\0WEBP"u8));
        Assert.Equal("bmp_pipe", CoverArtExtractor.DetectStandaloneImageFormat("BM"u8));
        Assert.Equal("gif", CoverArtExtractor.DetectStandaloneImageFormat("GIF89a"u8));
        Assert.Null(CoverArtExtractor.DetectStandaloneImageFormat("<html>not an image</html>"u8));
    }

    [Fact]
    public void AudioMetadataFile_EscapesSpecialCharsAndPreventsNewlineOrBackslashInjection()
    {
        Assert.Null(AudioMetadataFile.BuildContent(null, null));
        Assert.Null(AudioMetadataFile.BuildContent(new AudioMetadata("   ", "\r\n"), null));
        Assert.Null(AudioMetadataFile.BuildContent(new AudioMetadata(@"\\\", null), null));

        var content = AudioMetadataFile.BuildContent(
            new AudioMetadata("Song = 1; #2\n[CHAPTER]\r\ntitle=hack\\", @"Artist \ Name\\"),
            opusCover: new CoverArt([0xFF, 0xD8, 0xFF, 0xD9]));

        Assert.NotNull(content);
        Assert.StartsWith(";FFMETADATA1\n", content, StringComparison.Ordinal);
        Assert.Contains(@"title=Song \= 1\; \#2 [CHAPTER] title\=hack" + "\n", content, StringComparison.Ordinal);
        Assert.Contains(@"artist=Artist \\ Name" + "\n", content, StringComparison.Ordinal);
        Assert.Contains("METADATA_BLOCK_PICTURE=", content, StringComparison.Ordinal);
        Assert.DoesNotContain("\n[CHAPTER]", content, StringComparison.Ordinal);
    }

    [Fact]
    public void AudioMetadataFile_DisposeDeletesTempFile()
    {
        string? path;
        using (var file = AudioMetadataFile.TryCreate(new AudioMetadata("Title", "Artist")))
        {
            Assert.NotNull(file);
            path = file.Path;
            Assert.True(File.Exists(path));
        }

        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task TryExtractAsync_CallerCancelled_Throws()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CoverArtExtractor.TryExtractAsync("unused", 1, new CancellationToken(true)));
    }

    [FfmpegTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WaitForCleanupAsync_ReturnsWhenProcessOrStderrStalls(bool processStalls)
    {
        var ct = TestContext.Current.CancellationToken;
        var guard = TimeSpan.FromSeconds(5);
        using var process = Process.Start(new ProcessStartInfo("ffmpeg", "-v quiet -f s16le -i pipe:0 -f null -")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true
        });
        Assert.NotNull(process);
        var openPipe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (!processStalls)
            {
                process.StandardInput.Close();
                await process.WaitForExitAsync(ct).WaitAsync(guard, ct);
            }

            var stderr = processStalls ? Task.CompletedTask : openPipe.Task;
            await CoverArtExtractor.WaitForCleanupAsync(process, stderr, TimeSpan.FromMilliseconds(100))
                .WaitAsync(guard, ct);

            Assert.Equal(processStalls, !process.HasExited);
        }
        finally
        {
            openPipe.TrySetResult();
            ProcessTree.TryKill(process);
            await process.WaitForExitAsync(ct).WaitAsync(guard, ct);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Mp3CoverFile_DisposeDeletesTempFileEvenOnCancellation(bool cancel)
    {
        string? path = null;
        try
        {
            using var file = Mp3CoverFile.TryCreate(new CoverArt([1, 2, 3]));
            Assert.NotNull(file);
            path = file.Path;
            Assert.True(File.Exists(path));
            new CancellationToken(cancel).ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancel) { }
        Assert.False(File.Exists(path));
    }
}
