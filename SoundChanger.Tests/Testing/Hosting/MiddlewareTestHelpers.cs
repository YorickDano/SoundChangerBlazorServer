using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace SoundChanger.Tests.Testing.Hosting;

internal static class MiddlewareTestHelpers
{
    public static TMiddleware CreateMiddleware<TMiddleware>(
        IServiceProvider services,
        Action? onNext = null)
    {
        RequestDelegate next = onNext is null
            ? static _ => Task.CompletedTask
            : _ =>
            {
                onNext();
                return Task.CompletedTask;
            };

        return ActivatorUtilities.CreateInstance<TMiddleware>(services, next);
    }
}
