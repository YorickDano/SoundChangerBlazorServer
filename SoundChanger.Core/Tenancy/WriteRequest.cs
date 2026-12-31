using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;

namespace SoundChanger.Core.Tenancy;

public sealed record WriteRequest(
    AudioFile Template,
    long EstimatedBytes,
    AudioJobKind? JobKind,
    Func<StagingArea, CancellationToken, Task<ProducedFile>> Produce)
{
    /// <summary>Existing file paths to pin via a zero-byte reservation for the entire write.</summary>
    public IReadOnlyList<string> PinnedInputs { get; init; } = [];

    /// <summary>Optional pre-populated staging directory (e.g., streamed browser uploads).</summary>
    public StagingArea? Staging { get; init; }

    /// <summary>Correlates a waiting transcode with its Studio upload within this workspace.</summary>
    internal Guid? UploadId { get; init; }

    /// <summary>Allows queued jobs that started before adoption sealing to complete.</summary>
    internal bool AllowSealedWorkspace { get; init; }

    /// <summary>Optional validation run after post-job probing (with CancellationToken.None) and before commit.</summary>
    internal Action<string, AudioMediaInfo?>? ValidateAfterProbe { get; init; }
}

public readonly record struct ProducedFile(
    string Path,
    AudioMediaInfo? Info,
    AudioFile? Template = null,
    string? RetainedSourcePath = null);

internal readonly record struct CommitItem(
    string SourcePath,
    AudioFile Template,
    AudioMediaInfo? Info,
    string? RetainedSourcePath = null);
