using SoundChanger.Core.Models;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Builders;

namespace SoundChanger.Tests.Testing.Fixtures;

internal static class UserWorkspaceTestExtensions
{
    public static AudioFile AddWaveTrack(
        this IUserWorkspace workspace,
        string name = "source.wav",
        double seconds = 1.5,
        string? videoId = null,
        string? title = null,
        bool populateDuration = false)
    {
        var path = AudioTestFiles.WriteWave(workspace.RootPath, name, seconds);
        var file = AudioFile.FromFilePath(path, workspace.RootPath) with
        {
            VideoId = videoId,
            Title = title ?? Path.GetFileNameWithoutExtension(path),
            Duration = populateDuration ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero
        };

        return workspace.AudioService.AddTrack(file);
    }

    public static AudioFile AddMp3StubTrack(
        this IUserWorkspace workspace,
        string name = "ready.mp3",
        int? sizeBytes = null,
        string? videoId = null)
    {
        var path = AudioTestFiles.WriteMp3Stub(workspace.RootPath, name, sizeBytes);
        var file = AudioFile.FromFilePath(path, workspace.RootPath) with
        {
            VideoId = videoId
        };

        return workspace.AudioService.AddTrack(file);
    }

    public static AudioFile AddMetadataTrack(
        this IUserWorkspace workspace,
        string fileNameWithoutExtension = "song",
        string extension = ".wav",
        long sizeBytes = 0,
        bool isProcessed = false,
        string? videoId = null)
    {
        var file = TestAudioData.Metadata(
            fileNameWithoutExtension: fileNameWithoutExtension,
            extension: extension,
            sizeBytes: sizeBytes,
            isProcessed: isProcessed,
            videoId: videoId);
        return workspace.AudioService.AddTrack(file);
    }
}
