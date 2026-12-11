using System.Globalization;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Security;

namespace SoundChangerBlazorServer.ViewModels;

public sealed class LayoutViewModel
{
    private readonly IAudioService _audioService;
    private readonly IUserContext _userContext;
    private readonly CircuitAntiforgeryToken _antiforgeryToken;
    private readonly IUserWorkspace? _workspace;

    public LayoutViewModel(
        IAudioService audioService,
        IUserContext userContext,
        IOptions<GoogleOAuthSettings> googleSettings,
        CircuitAntiforgeryToken antiforgeryToken,
        IUserWorkspace? workspace = null)
    {
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        ArgumentNullException.ThrowIfNull(googleSettings);
        _antiforgeryToken = antiforgeryToken ?? throw new ArgumentNullException(nameof(antiforgeryToken));
        _workspace = workspace;

        IsGoogleAuthConfigured = !string.IsNullOrWhiteSpace(googleSettings.Value.ClientId)
            && !string.IsNullOrWhiteSpace(googleSettings.Value.ClientSecret);
    }

    public string TotalSizeText =>
        _workspace is null
            ? $"{_audioService.GetAllSize().ToString("F2", CultureInfo.InvariantCulture)} MB"
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{ToMegabytes(_workspace.CachedUsedBytes):F1} / {ToMegabytes(_workspace.QuotaBytes):F0} MB");

    public bool IsJobQueued => _workspace?.JobState == AudioJobState.Queued;

    public int QueuedJobsInLane => _workspace?.QueuedJobsInLane ?? 0;

    public string QueueBannerText
    {
        get
        {
            var queued = QueuedJobsInLane;
            return queued > 1
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"The server is busy — your audio job is waiting in the queue ({queued} jobs queued) and will start automatically.")
                : "The server is busy — your audio job is waiting in the queue and will start automatically.";
        }
    }

    public bool IsAuthenticated => _userContext.Current.IsAuthenticated;

    public string? DisplayName => _userContext.Current.DisplayName;

    public string? Email => _userContext.Current.Email;

    public string? AvatarUrl => _userContext.Current.AvatarUrl;

    public bool CookiesUnavailable => _userContext.Current.CookiesUnavailable;

    public bool IsGoogleAuthConfigured { get; }

    public string? AntiforgeryRequestToken => _antiforgeryToken.RequestToken;

    private static double ToMegabytes(long bytes) => bytes / 1024.0 / 1024.0;

    public string UserInitials
    {
        get
        {
            var source = DisplayName ?? Email;
            if (string.IsNullOrWhiteSpace(source))
            {
                return "?";
            }

            var parts = source.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
            }

            return char.ToUpperInvariant(source.Trim()[0]).ToString();
        }
    }
}
