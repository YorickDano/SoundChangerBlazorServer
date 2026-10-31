using Google.Apis.Services;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Infrastructure.YouTube;

public class YoutubeMusicService
{
    private readonly YouTubeService _youtubeService;
    private readonly IOAuthService _oauthService;
    private readonly ITokenProvider _tokenProvider;

    public YoutubeMusicService(IOptions<YoutubeApiSettings> youtubeApiSettings,
        IOAuthService oauthService,
        ITokenProvider tokenProvider)
    {
        _youtubeService = new YouTubeService(new BaseClientService.Initializer
        {
            ApiKey = youtubeApiSettings.Value.ApiKey,
            ApplicationName = "YouTubeMusicApp"
        });
        _oauthService = oauthService;
        _tokenProvider = tokenProvider;
    }

    public async Task Authorize()
    {
        await _oauthService.AuthorizeAsync();
    }

    public async Task<List<YoutubeTrack>> GetMostPopularTracksAsync()
    {
        try
        {
            var accessToken = await _tokenProvider.GetAccessTokenAsync();

            var searchRequest = _youtubeService.Videos.List("snippet");
            searchRequest.Chart = VideosResource.ListRequest.ChartEnum.MostPopular;
            searchRequest.VideoCategoryId = "10";
            searchRequest.MaxResults = 50;
            searchRequest.AccessToken = accessToken;

            var searchResponse = await searchRequest.ExecuteAsync();
            return VideoResponseToTracks(searchResponse);
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Error getting popular tracks", ex);
        }
    }

    public async Task<(List<YoutubeTrack> tracks, string nextPageToken)> GetLikedTracksAsync(
        string? nextPageToken = null,
        int maxResults = 10)
    {
        try
        {
            var accessToken = await _tokenProvider.GetAccessTokenAsync();

            var searchRequest = _youtubeService.Videos.List("snippet");
            searchRequest.MyRating = VideosResource.ListRequest.MyRatingEnum.Like;
            searchRequest.VideoCategoryId = "10";
            searchRequest.PageToken = nextPageToken;
            searchRequest.MaxResults = maxResults;
            searchRequest.AccessToken = accessToken;

            var searchResponse = await searchRequest.ExecuteAsync();
            return (VideoResponseToTracks(searchResponse), searchResponse.NextPageToken);
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Error getting liked tracks", ex);
        }
    }

    private static List<YoutubeTrack> VideoResponseToTracks(VideoListResponse response)
    {
        return (response.Items ?? Enumerable.Empty<Video>())
            .Where(i => i.Snippet?.CategoryId == "10")
            .Select(searchResult => new YoutubeTrack
            {
                Id = searchResult.Id,
                Title = searchResult.Snippet?.Title ?? string.Empty,
                ChannelTitle = searchResult.Snippet?.ChannelTitle ?? string.Empty,
                ThumbnailUrl = searchResult.Snippet?.Thumbnails?.Medium?.Url,
                PublishedAt = searchResult.Snippet?.PublishedAtDateTimeOffset?.UtcDateTime
            })
            .ToList();
    }
}
