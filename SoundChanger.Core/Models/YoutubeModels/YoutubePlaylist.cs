namespace SoundChanger.Core.Models.YoutubeModels
{
    public class YoutubePlaylist
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string ImgUrl { get; set; } = string.Empty;
        public IEnumerable<YoutubeVideo> Videos { get; set; } = [];
}
}
