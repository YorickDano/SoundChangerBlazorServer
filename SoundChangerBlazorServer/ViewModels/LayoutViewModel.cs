using System.Globalization;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChangerBlazorServer.ViewModels;

public sealed class LayoutViewModel
{
    private readonly IAudioService _audioService;

    public LayoutViewModel(IAudioService audioService)
    {
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
    }

    public string TotalSizeText =>
        $"{_audioService.GetAllSize().ToString("F2", CultureInfo.InvariantCulture)} MB";
}
