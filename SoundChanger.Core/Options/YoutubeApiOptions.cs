namespace SoundChanger.Core.Options;

public sealed class YoutubeApiOptions
{
    public const string SectionName = "YoutubeApiSettings";

    public string ApiKey { get; set; } = string.Empty;

    public string RequireApiKey()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException(
                $"YouTube is not configured. Set {SectionName}:{nameof(ApiKey)}.");
        }

        return ApiKey;
    }
}
