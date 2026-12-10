using System.Globalization;
using Microsoft.Extensions.Options;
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

    public LayoutViewModel(
        IAudioService audioService,
        IUserContext userContext,
        IOptions<GoogleOAuthSettings> googleSettings,
        CircuitAntiforgeryToken antiforgeryToken)
    {
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        ArgumentNullException.ThrowIfNull(googleSettings);
        _antiforgeryToken = antiforgeryToken ?? throw new ArgumentNullException(nameof(antiforgeryToken));

        IsGoogleAuthConfigured = !string.IsNullOrWhiteSpace(googleSettings.Value.ClientId)
            && !string.IsNullOrWhiteSpace(googleSettings.Value.ClientSecret);
    }

    public string TotalSizeText =>
        $"{_audioService.GetAllSize().ToString("F2", CultureInfo.InvariantCulture)} MB";

    public bool IsAuthenticated => _userContext.Current.IsAuthenticated;

    public string? DisplayName => _userContext.Current.DisplayName;

    public string? Email => _userContext.Current.Email;

    public string? AvatarUrl => _userContext.Current.AvatarUrl;

    public bool CookiesUnavailable => _userContext.Current.CookiesUnavailable;

    public bool IsGoogleAuthConfigured { get; }

    public string? AntiforgeryRequestToken => _antiforgeryToken.RequestToken;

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
