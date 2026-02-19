using Google.Apis.Services;
using Google.Apis.YouTube.v3;
using Microsoft.Extensions.Options;
using SoundChangerBlazorServer.Models.YoutubeModels;
using YoutubeDLSharp;
using YoutubeDLSharp.Options;
using YoutubeExplode.Videos;

namespace SoundChangerBlazorServer.Services.YoutubeServices
{
    public class YoutubeDownloader
    {
        private readonly YouTubeService _youTubeService;
        private readonly YoutubeDL _youtubeDL;

        private readonly string BaseVideoUrl;
        private readonly string BasePlaylistUrl;
        private readonly string WebRootPath;

        public YoutubeDownloader(IConfiguration configuration, IWebHostEnvironment hostEnvironment,
                                 IOptions<YoutubeDownloaderSettings> youtubeDownloadSettings)
        {
            _youTubeService = new YouTubeService(new BaseClientService.Initializer()
            {
                ApiKey = configuration["YoutubeApiSettings:ApiKey"],
                ApplicationName = "YouTubeMusicApp",
            });
            BaseVideoUrl = youtubeDownloadSettings.Value.BaseVideoUrl;
            BasePlaylistUrl = youtubeDownloadSettings.Value.BasePlaylistUrl;
            WebRootPath = hostEnvironment.WebRootPath;
            _youtubeDL = new YoutubeDL
            {
                YoutubeDLPath = Path.Combine(WebRootPath, "yt-dlp.exe"),
                FFmpegPath = Path.Combine(WebRootPath, "ffmpeg.exe"),
                OutputFolder = WebRootPath
            };
        }

        public async Task<(YoutubeVideo Video, string Path)> Download(string videoId, AudioConversionFormat audioFormat = AudioConversionFormat.Wav)
        {
            var videoTask = GetVideo(videoId);
            var resultTask = _youtubeDL.RunAudioDownload(BaseVideoUrl + videoId, audioFormat);
            await Task.WhenAll(videoTask, resultTask);
            var directoryInfo = new DirectoryInfo(WebRootPath);
            var file = directoryInfo.GetFiles()
                                    .FirstOrDefault(f => f.Name.Contains(videoId));

            if (file == null)
            {
                return (new YoutubeVideo(), string.Empty);
            }

            return (videoTask.Result, file!.FullName);
        }

        public async Task<(YoutubeVideo Video, string Path)> Download(YoutubeVideo video, AudioConversionFormat audioFormat = AudioConversionFormat.Wav)
        {
            var result = await  _youtubeDL.RunAudioDownload(video.Id, audioFormat);
            var directoryInfo = new DirectoryInfo(WebRootPath);
            var file = directoryInfo.GetFiles()
                                    .FirstOrDefault(f => f.Name.Contains(video.Id));

            if (file == null)
            {
                return (new YoutubeVideo(), string.Empty);
            }

            return (video, file!.FullName);
        }

        public async Task<(YoutubeVideo Video, string Path)> SearchAndDownload(string query, AudioConversionFormat audioFormat = AudioConversionFormat.Wav)
        {
            var video = await SearchVideoAsync(query);

            return await Download(video, audioFormat);
        }

        public async Task<YoutubeVideo> GetVideo(string id, CancellationToken ct = default)
        {
            var search = _youTubeService.Videos.List("snippet");
            search.Id = id;
            var res = await search.ExecuteAsync(ct)
                                  .ConfigureAwait(false);

            return new YoutubeVideo()
            {
                Title = res.Items[0].Snippet.Title,
                Url = BaseVideoUrl + res.Items[0].Id,
                ImgUrl = res.Items[0].Snippet.Thumbnails.Medium.Url,
                Id = res.Items[0].Id,
                ChannelTitle = res.Items[0].Snippet.ChannelTitle
            };
        }

        public async Task<YoutubeVideo> SearchVideoAsync(string query)
        {
            var search = _youTubeService.Search.List("snippet");
            search.Q = query;

            var response = await search.ExecuteAsync();

            if (response.Items.Any())
            {
                var item = response.Items[0];
                return new YoutubeVideo()
                {
                    Title = item.Snippet.Title,
                    Url = BaseVideoUrl + item.Id.VideoId,
                    ImgUrl = item.Snippet.Thumbnails.Medium.Url,
                    Id = item.Id.VideoId,
                    ChannelTitle = item.Snippet.ChannelTitle
                };
            }

            return new YoutubeVideo();
        }

        public async Task<IEnumerable<YoutubeVideo>> GetVideosAsync(string query)
        {
            var search = _youTubeService.Search.List("snippet");
            search.Q = query;

            var response = await search.ExecuteAsync();

            return response.Items.Select(x => new YoutubeVideo()
            {
                Title = x.Snippet.Title,
                Url = BaseVideoUrl + x.Id.VideoId,
                ImgUrl = x.Snippet.Thumbnails.Medium.Url,
                Id = x.Id.VideoId
            });
        }

        public async Task<YoutubePlaylist> GetPlaylistAsync(string query)
        {
            var youtubePlaylist = new YoutubePlaylist();

            var searchListResponse = await GetSearchRequest(query).ExecuteAsync();
            var playlistId = searchListResponse.Items[0].Id.PlaylistId;
            var result = await _youtubeDL.RunVideoDataFetch(BasePlaylistUrl + playlistId);
            youtubePlaylist.Videos = result.Data.Entries.Select(x => new YoutubeVideo
            {
                Id = x.ID,
                Title = x.Title,
                Url = x.Url,
                ImgUrl = x.Thumbnails[1].Url
            });
            return youtubePlaylist;
        }

        private SearchResource.ListRequest GetSearchRequest(string query)
        {
            var searchRequest = _youTubeService.Search.List("snippet");
            searchRequest.Q = query;
            searchRequest.MaxResults = 5;

            return searchRequest;
        }
    }
}
