using System.ComponentModel.DataAnnotations;

namespace SoundChangerBlazorServer.Security;

public sealed class WebSocketOriginOptions : IValidatableObject
{
    public const string SectionName = "WebSockets";

    public string[] AllowedOrigins { get; set; } = [];

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        for (var i = 0; i < AllowedOrigins.Length; i++)
        {
            if (!IsValidOrigin(AllowedOrigins[i]))
            {
                yield return new ValidationResult($"WebSockets:AllowedOrigins:{i} must be an HTTP or HTTPS origin.");
            }
        }
    }

    private static bool IsValidOrigin(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        // Check the original authority before Uri can collapse a path such as /private/..
        var origin = value.Trim();
        var schemeEnd = origin.IndexOf(Uri.SchemeDelimiter, StringComparison.Ordinal);
        if (schemeEnd < 0)
        {
            return false;
        }

        var authority = origin.AsSpan(schemeEnd + Uri.SchemeDelimiter.Length);
        if (authority.EndsWith('/'))
        {
            authority = authority[..^1];
        }

        return !authority.IsEmpty && !authority.ContainsAny("/\\?#@")
            && WebSocketOriginMiddleware.NormalizeOrigin(origin) is not null;
    }
}
