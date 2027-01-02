using Microsoft.AspNetCore.Components;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.ViewModels;

public enum BrowserNotificationState
{
    Unknown,
    Unsupported,
    Disabled,
    Enabled,
    Denied
}

/// <summary>
/// State and commands for the adaptive header Jobs panel. Tracks unread failures,
/// popover open state, workspace job subscription, browser notification transitions,
/// YouTube download launch notices (with auto-dismiss timer), and result navigation.
/// </summary>
public sealed class JobsPanelViewModel : IDisposable
{
    public static readonly TimeSpan LaunchToastDuration = TimeSpan.FromMilliseconds(3800);

    public sealed record DownloadLaunchNotice(Guid JobId, string Title);

    public sealed record JobBrowserNotification(string Title, string Body, string Tag);

    private readonly NavigationManager _navigationManager;
    private readonly TimeProvider _timeProvider;
    private readonly ITimer _launchToastTimer;
    private readonly Dictionary<Guid, AudioJobStatus> _knownJobStatuses = [];
    private readonly HashSet<Guid> _unreadFailedJobIds = [];
    private readonly Queue<JobBrowserNotification> _pendingNotifications = [];

    private IUserWorkspace? _workspace;
    private Guid? _launchToastTimerJobId;
    private bool _disposed;

    public JobsPanelViewModel(NavigationManager navigationManager, TimeProvider? timeProvider = null)
    {
        _navigationManager = navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _launchToastTimer = _timeProvider.CreateTimer(
            HandleLaunchToastExpired,
            state: null,
            dueTime: Timeout.InfiniteTimeSpan,
            period: Timeout.InfiniteTimeSpan);
    }

    public event Action? StateChanged;

    public IReadOnlyList<AudioJobSnapshot> Jobs { get; private set; } = [];

    public bool IsOpen { get; private set; }

    public DownloadLaunchNotice? LaunchNotice { get; private set; }

    public int ActivityPulseGeneration { get; private set; }

    public BrowserNotificationState NotificationState { get; private set; } = BrowserNotificationState.Unknown;

    public bool NotificationsEnabled => NotificationState == BrowserNotificationState.Enabled;

    public bool IsNotificationsDenied => NotificationState == BrowserNotificationState.Denied;

    public bool ShowNotificationToggle =>
        NotificationState is BrowserNotificationState.Enabled
            or BrowserNotificationState.Disabled
            or BrowserNotificationState.Denied;

    public string NotificationTooltip => NotificationState switch
    {
        BrowserNotificationState.Enabled => "Browser alerts on — click to turn off",
        BrowserNotificationState.Denied => "Browser notifications blocked — allow in site settings, then click to retry",
        _ => "Notify me when background jobs finish"
    };

    public int ActiveCount => Jobs.Count(static j => j.IsActive);

    public bool HasTerminalJobs => Jobs.Any(static j => j.IsTerminal);

    public AudioJobSnapshot? PrimaryRunningJob =>
        Jobs.FirstOrDefault(static j => j.Status == AudioJobStatus.Running);

    /// <summary>
    /// True only when an unseen failure has not been superseded by a newer completed job
    /// or viewed by opening the Jobs panel.
    /// </summary>
    public bool HasUnreadFailure => _unreadFailedJobIds.Count > 0;

    public bool ShowPillFailureState => ActiveCount == 0 && HasUnreadFailure;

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
        _knownJobStatuses.Clear();
        _unreadFailedJobIds.Clear();
        _pendingNotifications.Clear();
        ClearLaunchNotice();

        if (_workspace is not null)
        {
            _workspace.Changed += HandleWorkspaceJobsChanged;
            Jobs = _workspace.GetJobs();

            // Replay existing terminal jobs in chronological completion order so a later-completed
            // job from another lane clears an earlier failure regardless of enqueue order.
            foreach (var job in OrderChronologically(Jobs))
            {
                _knownJobStatuses[job.Id] = job.Status;
                if (job.Status == AudioJobStatus.Completed)
                {
                    _unreadFailedJobIds.Clear();
                }
                else if (job.Status == AudioJobStatus.Failed)
                {
                    _unreadFailedJobIds.Add(job.Id);
                }
            }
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
        var currentIds = new HashSet<Guid>(Jobs.Count);
        var pulsed = false;

        foreach (var job in OrderChronologically(Jobs))
        {
            currentIds.Add(job.Id);
            var hadPrevious = _knownJobStatuses.TryGetValue(job.Id, out var previousStatus);

            if (!hadPrevious && job.IsActive)
            {
                if (!pulsed)
                {
                    ActivityPulseGeneration++;
                    pulsed = true;
                }

                if (job.Operation == AudioJobOperation.YoutubeDownload)
                {
                    SetLaunchNotice(new DownloadLaunchNotice(job.Id, job.Title));
                }
            }
            else if (!hadPrevious || previousStatus != job.Status)
            {
                if (job.Status == AudioJobStatus.Completed)
                {
                    _unreadFailedJobIds.Clear();
                    _pendingNotifications.Enqueue(CreateNotification(job));
                }
                else if (job.Status == AudioJobStatus.Failed)
                {
                    _unreadFailedJobIds.Add(job.Id);
                    _pendingNotifications.Enqueue(CreateNotification(job));
                }
            }

            _knownJobStatuses[job.Id] = job.Status;
        }

        _unreadFailedJobIds.RemoveWhere(id => !currentIds.Contains(id));

        if (_knownJobStatuses.Count > currentIds.Count)
        {
            foreach (var staleId in _knownJobStatuses.Keys.Where(id => !currentIds.Contains(id)).ToArray())
            {
                _knownJobStatuses.Remove(staleId);
            }
        }

        if (LaunchNotice is { } notice
            && !Jobs.Any(j => j.Id == notice.JobId && j.IsActive))
        {
            ClearLaunchNotice();
        }

        if (IsOpen)
        {
            MarkFailuresSeen();
            ClearLaunchNotice();
        }

        if (Jobs.Count == 0)
        {
            IsOpen = false;
        }
    }

    public void SetNotificationState(string? rawState)
    {
        NotificationState = rawState switch
        {
            "enabled" => BrowserNotificationState.Enabled,
            "disabled" => BrowserNotificationState.Disabled,
            "denied" => BrowserNotificationState.Denied,
            _ => BrowserNotificationState.Unsupported
        };
    }

    public IReadOnlyList<JobBrowserNotification> TakePendingNotifications()
    {
        if (_pendingNotifications.Count == 0)
        {
            return [];
        }

        var items = new List<JobBrowserNotification>(_pendingNotifications.Count);
        while (_pendingNotifications.Count > 0)
        {
            items.Add(_pendingNotifications.Dequeue());
        }

        return items;
    }

    public void DismissLaunchNotice() => ClearLaunchNotice();

    public void Toggle()
    {
        IsOpen = !IsOpen;
        if (IsOpen)
        {
            MarkFailuresSeen();
            ClearLaunchNotice();
        }
    }

    public void Open()
    {
        IsOpen = true;
        MarkFailuresSeen();
        ClearLaunchNotice();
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

    private static List<AudioJobSnapshot> OrderChronologically(IReadOnlyList<AudioJobSnapshot> jobs)
    {
        // Active jobs first (preserve order), terminal jobs ordered by completion timestamp
        // ascending with reverse snapshot index (enqueue order) as tie-breaker for same-tick clocks.
        var indexed = new List<(AudioJobSnapshot Job, int ReverseIndex)>(jobs.Count);
        for (var i = 0; i < jobs.Count; i++)
        {
            indexed.Add((jobs[i], jobs.Count - 1 - i));
        }

        indexed.Sort(static (a, b) =>
        {
            var aTerminal = a.Job.IsTerminal ? 1 : 0;
            var bTerminal = b.Job.IsTerminal ? 1 : 0;
            if (aTerminal != bTerminal)
            {
                return aTerminal.CompareTo(bTerminal);
            }

            if (aTerminal == 1)
            {
                var aTime = a.Job.FinishedUtc ?? a.Job.CreatedUtc;
                var bTime = b.Job.FinishedUtc ?? b.Job.CreatedUtc;
                var cmp = aTime.CompareTo(bTime);
                if (cmp != 0)
                {
                    return cmp;
                }
            }

            return a.ReverseIndex.CompareTo(b.ReverseIndex);
        });

        var ordered = new List<AudioJobSnapshot>(indexed.Count);
        foreach (var (job, _) in indexed)
        {
            ordered.Add(job);
        }

        return ordered;
    }

    private void SetLaunchNotice(DownloadLaunchNotice notice)
    {
        LaunchNotice = notice;
        if (_launchToastTimerJobId != notice.JobId)
        {
            _launchToastTimerJobId = notice.JobId;
            _launchToastTimer.Change(LaunchToastDuration, Timeout.InfiniteTimeSpan);
        }
    }

    private void ClearLaunchNotice()
    {
        LaunchNotice = null;
        if (_launchToastTimerJobId is not null)
        {
            _launchToastTimerJobId = null;
            _launchToastTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private void HandleLaunchToastExpired(object? state)
    {
        if (_disposed || LaunchNotice is null)
        {
            return;
        }

        ClearLaunchNotice();
        StateChanged?.Invoke();
    }

    private void HandleWorkspaceJobsChanged()
    {
        if (_disposed)
        {
            return;
        }

        StateChanged?.Invoke();
    }

    private static JobBrowserNotification CreateNotification(AudioJobSnapshot job)
    {
        if (job.Status == AudioJobStatus.Failed)
        {
            var reason = string.IsNullOrWhiteSpace(job.ErrorMessage)
                ? "Open Jobs for details."
                : job.ErrorMessage;
            return new JobBrowserNotification("Job failed", $"{job.Title} — {reason}", $"sc-job-{job.Id:N}");
        }

        var title = job.Operation switch
        {
            AudioJobOperation.YoutubeDownload => "Track ready in Studio",
            AudioJobOperation.ApplyEffects => "Export complete",
            AudioJobOperation.Cut => "Cut complete",
            AudioJobOperation.ConvertToMp3 => "MP3 ready",
            _ => "Job complete"
        };

        return new JobBrowserNotification(title, job.Title, $"sc-job-{job.Id:N}");
    }

    private void MarkFailuresSeen() => _unreadFailedJobIds.Clear();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _launchToastTimer.Dispose();
        if (_workspace is not null)
        {
            _workspace.Changed -= HandleWorkspaceJobsChanged;
            _workspace = null;
        }
    }
}
