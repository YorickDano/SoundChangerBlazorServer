using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;

namespace SoundChangerBlazorServer.Models;

public class PageData
{
    public IEnumerable<AudioFile>? _audioFiles;
    public AudioFile _audioFile = new();
    public IEnumerable<YoutubeVideo>? Videos;
    public AudioFileChangeSettings _settings = new();
    public bool Loading;
    public bool ViewPreviousFiles;
    public bool IsAlertMessage;
    public bool VideosHide = true;
    public string? AlertMessage;
    public string? YoutubeSearch;
    public string YoutubeSearchType = "video";
    public int MixSeconds;
}
