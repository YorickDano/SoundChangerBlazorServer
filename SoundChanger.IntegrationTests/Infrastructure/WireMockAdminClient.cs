using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace SoundChanger.IntegrationTests.Infrastructure;

/// <summary>
/// Minimal typed client for the WireMock Admin API (<c>/__admin/*</c>) used to configure
/// and verify external OAuth HTTP interactions without calling live Google endpoints.
/// </summary>
public sealed class WireMockAdminClient : IDisposable
{
    private readonly HttpClient _http;

    public WireMockAdminClient(Uri adminBaseAddress)
    {
        ArgumentNullException.ThrowIfNull(adminBaseAddress);
        _http = new HttpClient
        {
            BaseAddress = adminBaseAddress,
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync("/__admin/health", cancellationToken);
        return response.IsSuccessStatusCode;
    }

    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsync("/__admin/reset", content: null, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public Task StubJsonGetAsync(
        string urlPath,
        string responseJson,
        int statusCode = 200,
        CancellationToken cancellationToken = default) =>
        StubJsonAsync("GET", urlPath, responseJson, statusCode, cancellationToken);

    public Task StubJsonPostAsync(
        string urlPath,
        string responseJson,
        int statusCode = 200,
        CancellationToken cancellationToken = default) =>
        StubJsonAsync("POST", urlPath, responseJson, statusCode, cancellationToken);

    private async Task StubJsonAsync(
        string method,
        string urlPath,
        string responseJson,
        int statusCode,
        CancellationToken cancellationToken)
    {
        var mapping = new
        {
            request = new
            {
                method,
                urlPath
            },
            response = new
            {
                status = statusCode,
                headers = new Dictionary<string, string>
                {
                    ["Content-Type"] = "application/json"
                },
                body = responseJson
            }
        };

        using var content = new StringContent(JsonSerializer.Serialize(mapping), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync("/__admin/mappings", content, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task<int> CountRequestsAsync(string method, string urlPath, CancellationToken cancellationToken = default)
    {
        var criteria = new { method, urlPath };
        using var response = await _http.PostAsJsonAsync("/__admin/requests/count", criteria, cancellationToken);
        response.EnsureSuccessStatusCode();

        using var doc = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        return doc.RootElement.GetProperty("count").GetInt32();
    }

    public void Dispose() => _http.Dispose();
}
