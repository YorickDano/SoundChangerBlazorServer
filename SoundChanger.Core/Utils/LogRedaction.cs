using System.Security.Cryptography;
using System.Text;

namespace SoundChanger.Core.Utils;

/// <summary>
/// Produces non-reversible, log-injection-safe summaries of user-supplied strings
/// (such as search queries, filenames, and emails) for diagnostic logging.
/// </summary>
public static class LogRedaction
{
    public static string Summarize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "empty";
        }

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(value), hash);
        var hashPrefix = Convert.ToHexStringLower(hash[..4]);
        return $"len={value.Length},sha256={hashPrefix}";
    }
}
