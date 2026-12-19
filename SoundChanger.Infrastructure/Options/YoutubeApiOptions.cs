using SoundChanger.Core.Services;

namespace SoundChanger.Infrastructure.Options;

public sealed class YoutubeApiOptions
{
    public const string SectionName = "YoutubeApiSettings";

    public const int MaxSearchQueryLength = 150;

    public const int DefaultDailySearchQuotaUnits = 8000;

    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Instance-wide daily budget for expensive YouTube Data API <c>search.list</c> calls
    /// (100 units each), resetting at midnight America/Los_Angeles.
    /// Set to 0 to disable the local budget guard.
    /// </summary>
    public int DailySearchQuotaUnits { get; set; } = DefaultDailySearchQuotaUnits;

    public static void EnsureValidSearchQueryLength(string trimmedQuery)
    {
        if (trimmedQuery.Length > MaxSearchQueryLength)
        {
            throw new UserFacingException(
                $"Search query is too long (maximum {MaxSearchQueryLength} characters).");
        }
    }

    public string RequireApiKey()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException(
                $"YouTube is not configured. Set {SectionName}:{nameof(ApiKey)}.");
        }

        return ApiKey;
    }

    public bool IsValid(out string? error)
    {
        if (DailySearchQuotaUnits < 0 || DailySearchQuotaUnits > 10_000_000)
        {
            error = $"{SectionName}:{nameof(DailySearchQuotaUnits)} must be between 0 and 10000000.";
            return false;
        }

        error = null;
        return true;
    }
}
