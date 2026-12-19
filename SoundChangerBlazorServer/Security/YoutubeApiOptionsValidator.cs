using Microsoft.Extensions.Options;
using SoundChanger.Infrastructure.Options;

namespace SoundChangerBlazorServer.Security;

public sealed class YoutubeApiOptionsValidator : IValidateOptions<YoutubeApiOptions>
{
    public ValidateOptionsResult Validate(string? name, YoutubeApiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.IsValid(out var error)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(error ?? "YoutubeApiSettings configuration is invalid.");
    }
}
