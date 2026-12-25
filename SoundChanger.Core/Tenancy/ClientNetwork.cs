using System.Net;
using System.Net.Sockets;

namespace SoundChanger.Core.Tenancy;

public static class ClientNetwork
{
    public static string? FromNormalizedIp(string? normalizedIp)
    {
        if (normalizedIp is null || !normalizedIp.EndsWith("/56", StringComparison.Ordinal)
            || !IPAddress.TryParse(normalizedIp.AsSpan(0, normalizedIp.Length - 3), out var address)
            || address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return null;
        }

        var bytes = address.GetAddressBytes();
        bytes.AsSpan(6).Clear();
        return new IPAddress(bytes) + "/48";
    }
}
