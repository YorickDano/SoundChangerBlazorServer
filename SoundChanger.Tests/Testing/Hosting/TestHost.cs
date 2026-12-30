using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace SoundChanger.Tests.Testing.Hosting;

internal static class TestHost
{
    public static IWebHostEnvironment CreateEnvironment(
        string contentRootPath,
        string environmentName = "Production")
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ApplicationName.Returns("SoundChangerBlazorServer");
        env.EnvironmentName.Returns(environmentName);
        env.ContentRootPath.Returns(contentRootPath);
        env.WebRootPath.Returns(Path.Combine(contentRootPath, "wwwroot"));
        env.ContentRootFileProvider.Returns(new NullFileProvider());
        env.WebRootFileProvider.Returns(new NullFileProvider());
        return env;
    }
}
