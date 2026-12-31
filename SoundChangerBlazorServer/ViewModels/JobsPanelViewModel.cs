using Microsoft.AspNetCore.Components;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.ViewModels;

/// <summary>
/// State and commands for the adaptive header Jobs panel. Tracks unread failures,
/// popover open state, workspace job subscription, and result navigation.
/// </summary>
public sealed class JobsPanelViewModel(NavigationManager navigationManager) : IDisposable
{
    private readonly NavigationManager _navigationManager =
        navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));

    private IUserWorkspace? _workspace;
    private DateTimeOffset _seenFailuresUpTo = DateTimeOffset.MinValue;
    private bool _disposed;

    public event Action? StateChanged;

    public IReadOnlyList<AudioJobSnapshot> Jobs { get; private set; } = [];

    public bool IsOpen { get; private set; }

    public int ActiveCount => Jobs.Count(static j => j.IsActive);

    public bool HasTerminalJobs => Jobs.Any(static j => j.IsTerminal);

    public AudioJobSnapshot? PrimaryRunningJob =>
        Jobs.FirstOrDefault(static j => j.Status == AudioJobStatus.Running);

    public bool HasUnreadFailure =>
        Jobs.Any(j => j.Status == AudioJobStatus.Failed && (j.FinishedUtc ?? j.CreatedUtc) > _seenFailuresUpTo);

    public string PillDotClass
    {
        get
        {
            if (PrimaryRunningJob is not null) return "is-running";
            if (ActiveCount > 0) return "is-queued";
            if (HasUnreadFailure) return "is-failed";
            return "is-done";
        }
    }

    public string PillLabel
    {
        get
        {
            var active = ActiveCount;
            if (PrimaryRunningJob is { } running)
            {
                var pct = Format.JobPercent(running.Percent);
                var eta = Format.Eta(running.Eta);
                var opShort = Format.JobOperationShortLabel(running.Operation);
                if (active > 1)
                {
                    return !string.IsNullOrEmpty(pct) ? $"{active} jobs · {pct}" : $"{active} jobs";
                }

                if (!string.IsNullOrEmpty(pct) && !string.IsNullOrEmpty(eta))
                {
                    return $"{opShort} · {pct} · {eta}";
                }

                return !string.IsNullOrEmpty(pct) ? $"{opShort} · {pct}" : $"{opShort}…";
            }

            if (active > 0)
            {
                return active > 1 ? $"{active} queued" : "Queued";
            }

            return "Jobs";
        }
    }

    public string PillAriaLabel =>
        ActiveCount > 0
            ? $"{PillLabel}, Jobs panel, {ActiveCount} active"
            : $"Jobs panel, {Jobs.Count} recent";

    public void Attach(IUserWorkspace? workspace)
    {
        if (_disposed || ReferenceEquals(_workspace, workspace))
        {
            return;
        }

        if (_workspace is not null)
        {
            _workspace.Changed -= HandleWorkspaceJobsChanged;
        }

        _workspace = workspace;
        if (_workspace is not null)
        {
            _workspace.Changed += HandleWorkspaceJobsChanged;
            Jobs = _workspace.GetJobs();
        }
        else
        {
            Jobs = [];
            IsOpen = false;
        }
    }

    public void SyncFromWorkspace()
    {
        if (_disposed)
        {
            return;
        }

        Jobs = _workspace?.GetJobs() ?? [];
        if (IsOpen)
        {
            MarkFailuresSeen();
        }

        if (Jobs.Count == 0)
        {
            IsOpen = false;
        }
    }

    public void Toggle()
    {
        IsOpen = !IsOpen;
        if (IsOpen)
        {
            MarkFailuresSeen();
        }
    }

    public void Close() => IsOpen = false;

    public void HandleKey(string? key)
    {
        if (IsOpen && string.Equals(key, "Escape", StringComparison.Ordinal))
        {
            IsOpen = false;
        }
    }

    public void Cancel(Guid jobId) => _workspace?.CancelJob(jobId);

    public void Dismiss(Guid jobId)
    {
        _workspace?.DismissJob(jobId);
        SyncFromWorkspace();
    }

    public void ClearFinished()
    {
        _workspace?.ClearFinishedJobs();
        SyncFromWorkspace();
    }

    public void OpenResult(AudioJobSnapshot job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.ResultTrackId is not { } trackId || trackId <= 0)
        {
            return;
        }

        IsOpen = false;
        var target = job.Operation == AudioJobOperation.Cut
            ? Routes.CutterTrack(trackId)
            : Routes.StudioTrack(trackId);
        _navigationManager.NavigateTo(target, forceLoad: false);
    }

    public static string RowStatusClass(AudioJobSnapshot job) => job.Status switch
    {
        AudioJobStatus.Running => "is-running",
        AudioJobStatus.Queued => "is-queued",
        AudioJobStatus.Failed => "is-failed",
        AudioJobStatus.Cancelled => "is-cancelled",
        _ => "is-done"
    };

    public static string CompletedStatusText(AudioJobSnapshot job) => job.Operation switch
    {
        AudioJobOperation.YoutubeDownload => "Saved to Studio",
        AudioJobOperation.ApplyEffects => "Rendered in Studio",
        AudioJobOperation.Cut => "Saved to Cutter",
        AudioJobOperation.ConvertToMp3 => "MP3 ready",
        _ => "Done"
    };

    private void HandleWorkspaceJobsChanged()
    {
        if (_disposed)
        {
            return;
        }

        StateChanged?.Invoke();
    }

    private void MarkFailuresSeen()
    {
        foreach (var job in Jobs)
        {
            if (job.Status == AudioJobStatus.Failed)
            {
                var stamp = job.FinishedUtc ?? job.CreatedUtc;
                if (stamp > _seenFailuresUpTo)
                {
                    _seenFailuresUpTo = stamp;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_workspace is not null)
        {
            _workspace.Changed -= HandleWorkspaceJobsChanged;
            _workspace = null;
        }
    }
}
