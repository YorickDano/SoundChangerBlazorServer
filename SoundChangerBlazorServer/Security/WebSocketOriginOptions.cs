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
            var origin = AllowedOrigins[i];
            if (WebSocketOriginMiddleware.NormalizeOrigin(origin) is null
                || !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                || uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" || uri.Fragment.Length != 0)
            {
                yield return new ValidationResult($"WebSockets:AllowedOrigins:{i} must be an HTTP or HTTPS origin.");
            }
        }
    }
}
