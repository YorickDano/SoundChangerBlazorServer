using Microsoft.Extensions.Time.Testing;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Services.OAuth;

namespace SoundChanger.Tests.Testing.Harnesses;

internal sealed class OAuthTestHarness : TestServiceContainer
{
    public OAuthTestHarness(FakeTimeProvider? clock = null, bool useSqliteTracksStore = false)
        : base(clock: clock)
    {
        if (useSqliteTracksStore)
        {
            Database = Track(new TestSqliteDatabase("oauth-cache.db"));
            Replace<IYoutubeTracksStore>(Database.CreateYoutubeTracksStore());
        }
    }

    public TestSqliteDatabase? Database { get; }

    public YoutubeOAuthFlowService FlowService => GetRequiredService<YoutubeOAuthFlowService>();

    public IYoutubeTracksStore ActiveTracksStore => GetRequiredService<IYoutubeTracksStore>();

    public UserRefreshLockRegistry RefreshLocks => GetRequiredService<UserRefreshLockRegistry>();

    public GoogleAccessTokenProvider CreateAccessTokenProvider(FakeUserContext userContext) =>
        new(userContext, OAuthTokenStore, GoogleOAuthClient, Clock, RefreshLocks);
}
