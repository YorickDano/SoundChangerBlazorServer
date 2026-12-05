namespace SoundChanger.Core.Services.Interfaces;

public interface ITokenProvider
{
    Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default);
}
