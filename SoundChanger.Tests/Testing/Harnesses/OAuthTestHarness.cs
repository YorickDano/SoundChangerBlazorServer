using Microsoft.Extensions.Time.Testing;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Services.OAuth;

namespace SoundChanger.Tests.Testing.Harnesses;

internal sealed class OAuthTestHarness : TestServiceContainer
{
    public OAuthTestHarness(FakeTimeProvider? clock = null, bool useSqliteStores = false)
        : base(clock: clock)
    {
        if (useSqliteStores)
        {
            Database = Track(new TestSqliteDatabase("oauth-cache.db"));
            Replace<IOAuthTokenStore>(Database.CreateOAuthTokenStore(DataProtection, Clock));
            Replace<IYoutubeTracksStore>(Database.CreateYoutubeTracksStore(Clock));
        }
    }

    public TestSqliteDatabase? Database { get; }

    public YoutubeOAuthFlowService FlowService => GetRequiredService<YoutubeOAuthFlowService>();

    public IOAuthTokenStore ActiveTokenStore => GetRequiredService<IOAuthTokenStore>();

    public IYoutubeTracksStore ActiveTracksStore => GetRequiredService<IYoutubeTracksStore>();

    public UserRefreshLockRegistry RefreshLocks => GetRequiredService<UserRefreshLockRegistry>();

    public GoogleAccessTokenProvider CreateAccessTokenProvider(FakeUserContext userContext) =>
        new(userContext, ActiveTokenStore, GoogleOAuthClient, Clock, RefreshLocks);
}
