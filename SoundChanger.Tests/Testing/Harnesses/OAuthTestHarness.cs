using Microsoft.Extensions.Time.Testing;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Endpoints;

namespace SoundChanger.Tests.Testing.Harnesses;

internal sealed class OAuthTestHarness : TestServiceContainer
{
    public OAuthTestHarness(FakeTimeProvider? clock = null, bool useSqliteTracksStore = false)
        : base(clock: clock)
    {
        if (useSqliteTracksStore)
        {
            SqliteDb = Track(new SqliteTestDatabase("oauth-cache.db"));
            Replace<IYoutubeTracksStore>(SqliteDb.CreateTracksStore());
        }
    }

    public SqliteTestDatabase? SqliteDb { get; }

    public OAuthCallbackHandler CallbackHandler => GetRequiredService<OAuthCallbackHandler>();

    public IYoutubeTracksStore TracksStore => GetRequiredService<IYoutubeTracksStore>();

    public UserRefreshLockRegistry RefreshLocks => GetRequiredService<UserRefreshLockRegistry>();

    public GoogleTokenProvider CreateTokenProvider(FakeUserContext userContext) =>
        new(userContext, TokenStorage, GoogleTokenService, Clock, RefreshLocks);
}
