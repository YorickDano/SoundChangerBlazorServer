using System.Net;
using System.Text;

namespace SoundChanger.Tests.Testing.Http;

internal static class HttpTestResponses
{
    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    public static HttpResponseMessage Status(HttpStatusCode status) => new(status);
}
