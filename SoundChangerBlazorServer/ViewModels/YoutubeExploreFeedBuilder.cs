using SoundChanger.Infrastructure.YouTube;
using SoundChangerBlazorServer.Models;

namespace SoundChangerBlazorServer.ViewModels;

internal sealed record YoutubeChannelSeed(string ChannelId, string ChannelTitle);

/// <summary>
/// Pure feed curation helpers for building the YouTube Music explore view
/// (artist seeds, recommendation shelves, quick picks, and hero track).
/// </summary>
internal static class YoutubeExploreFeedBuilder
{
    public const string LikesShelfKey = "likes";
    public const int RecommendationCount = 30;
    public const int MaxRecommendationShelves = 4;
    public const int QuickPickCount = 8;

    public static IReadOnlyList<YoutubeChannelSeed> SelectRecommendationSeeds(
        IReadOnlyList<YoutubeTrack> likedTracks) =>
        likedTracks
            .Where(track => !string.IsNullOrWhiteSpace(track.ChannelId))
            .GroupBy(track => track.ChannelId!, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.First().ChannelTitle, StringComparer.OrdinalIgnoreCase)
            .Take(MaxRecommendationShelves)
            .Select(group => new YoutubeChannelSeed(group.Key, group.First().ChannelTitle))
            .ToList();

    public static YoutubeMusicShelf? BuildRecommendationShelf(
        YoutubeChannelSeed seed,
        IReadOnlyList<YoutubeTrack> channelTracks,
        IReadOnlySet<string> likedTrackIds)
    {
        var recommendations = channelTracks
            .Where(track => !likedTrackIds.Contains(track.Id))
            .GroupBy(track => track.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .Take(RecommendationCount)
            .ToList();

        if (recommendations.Count < 4)
        {
            return null;
        }

        return new YoutubeMusicShelf
        {
            Key = $"because-{seed.ChannelId}",
            Kicker = "Made for you",
            Title = $"Because you liked {seed.ChannelTitle}",
            Subtitle = $"More from {seed.ChannelTitle} and similar picks",
            Tracks = recommendations
        };
    }

    public static string FormatLikesSubtitle(int trackCount) =>
        trackCount switch
        {
            0 => "Older likes may include music",
            1 => "1 track you liked on YouTube Music",
            _ => $"{trackCount} tracks you liked on YouTube Music"
        };

    public static YoutubeMusicShelf CreateLikesShelf(
        IReadOnlyList<YoutubeTrack> likedTracks,
        bool canLoadMore) =>
        new()
        {
            Key = LikesShelfKey,
            Kicker = "Your library",
            Title = "Your likes",
            Subtitle = FormatLikesSubtitle(likedTracks.Count),
            EmptyMessage = "No music in your recent likes yet — load older likes.",
            Tracks = likedTracks,
            CanLoadMore = canLoadMore
        };

    public static YoutubeTrack? SelectHeroTrack(
        IReadOnlyList<YoutubeMusicShelf> recommendationShelves,
        IReadOnlyList<YoutubeTrack> likedTracks) =>
        recommendationShelves
            .SelectMany(shelf => shelf.Tracks)
            .FirstOrDefault()
        ?? likedTracks.FirstOrDefault();

    public static List<YoutubeTrack> BuildQuickPicks(
        IReadOnlyList<YoutubeTrack> likedTracks,
        IReadOnlyList<YoutubeMusicShelf> recommendationShelves)
    {
        var picks = new List<YoutubeTrack>(QuickPickCount);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        AddPicks(likedTracks, 3);

        foreach (var shelf in recommendationShelves)
        {
            AddPicks(shelf.Tracks, 2);
        }

        AddPicks(likedTracks, QuickPickCount);

        foreach (var shelf in recommendationShelves)
        {
            AddPicks(shelf.Tracks, QuickPickCount);
        }

        return picks;

        void AddPicks(IEnumerable<YoutubeTrack> source, int count)
        {
            var added = 0;

            foreach (var track in source)
            {
                if (added >= count || picks.Count >= QuickPickCount)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(track.Id) && seen.Add(track.Id))
                {
                    picks.Add(track);
                    added++;
                }
            }
        }
    }
}
