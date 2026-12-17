using System.Text;
using Microsoft.AspNetCore.Components.Forms;
using SoundChanger.Tests.Testing.Audio;

namespace SoundChanger.Tests.Testing.Fakes;

internal sealed class FakeBrowserFile(
    string name,
    byte[] content,
    string contentType = "audio/mpeg") : IBrowserFile
{
    public string Name => name;

    public DateTimeOffset LastModified => DateTimeOffset.UtcNow;

    public long Size => content.Length;

    public string ContentType => contentType;

    public static FakeBrowserFile FromWave(string name = "track.wav", double seconds = 1.5) =>
        new(name, AudioTestFiles.GetWaveBytes(seconds), "audio/wav");

    public static FakeBrowserFile FromAiff(string name = "track.aiff", double seconds = 1.5) =>
        new(name, AudioTestFiles.GetAiffBytes(seconds), "audio/aiff");

    public static FakeBrowserFile FromBytes(string name, int sizeBytes, string contentType = "audio/mpeg") =>
        new(name, new byte[sizeBytes], contentType);

    public static FakeBrowserFile FromBytes(string name, byte[] bytes, string contentType = "audio/mpeg") =>
        new(name, bytes, contentType);

    public static FakeBrowserFile FromText(string name, string text, string contentType = "text/plain") =>
        new(name, Encoding.UTF8.GetBytes(text), contentType);

    public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default)
    {
        if (Size > maxAllowedSize)
        {
            throw new IOException(
                $"Supplied file with size {Size} bytes exceeds the maximum of {maxAllowedSize} bytes.");
        }

        return new MemoryStream(content, writable: false);
    }
}
