using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Infrastructure.YouTube
{
    public class YoutubeNextPageTokenService : INextPageTokenService
    {
        public string? NextPageToken { get; set; }
    }
}
