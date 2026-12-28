using SoundChanger.Core.Jobs;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class UserWorkspaceTests
{
    [Fact]
    public void AdoptionNotice_SetAndDismiss_RaisesChanged()
    {
        using var testWs = new TestWorkspace();
        var notifications = 0;
        testWs.UserWorkspace.Changed += () => Interlocked.Increment(ref notifications);

        Assert.Null(testWs.UserWorkspace.AdoptionNotice);

        var notice = new GuestAdoptionResult(GuestAdoptionStatus.Deferred);
        testWs.UserWorkspace.ApplyAdoptionNotice(notice);

        Assert.Equal(notice, testWs.UserWorkspace.AdoptionNotice);
        Assert.Equal(1, notifications);

        testWs.UserWorkspace.DismissAdoptionNotice();

        Assert.Null(testWs.UserWorkspace.AdoptionNotice);
        Assert.Equal(2, notifications);
    }

    [Fact]
    public async Task UserWorkspace_Changed_RaisedOnJobStateStorageAndLibrary()
    {
        using var testWs = new TestWorkspace();
        var notifications = 0;
        testWs.UserWorkspace.Changed += () => Interlocked.Increment(ref notifications);

        // 1. Library change
        testWs.AddMetadataTrack("track-a");
        Assert.True(notifications >= 1);

        // 2. Storage change
        var afterLibrary = notifications;
        testWs.AddMp3StubTrack("new.mp3", sizeBytes: 32);
        Assert.True(notifications > afterLibrary);

        // 3. Job state change
        var afterStorage = notifications;
        await testWs.UserWorkspace.RunJobAsync(
            AudioJobKind.Processing,
            _ => Task.FromResult(true),
            TestContext.Current.CancellationToken);
        Assert.True(notifications >= afterStorage + 2);
    }

    [Fact]
    public void UserWorkspace_Changed_FailingSubscriberIsolated()
    {
        using var testWs = new TestWorkspace();
        var healthyCalls = 0;
        testWs.UserWorkspace.Changed += () => throw new InvalidOperationException("boom");
        testWs.UserWorkspace.Changed += () => Interlocked.Increment(ref healthyCalls);

        testWs.AddMp3StubTrack("new.mp3", sizeBytes: 32);

        Assert.Equal(1, healthyCalls);
    }

    [Fact]
    public void EnsureAcceptingNewWork_SealedWorkspace_ThrowsWorkspaceMoving()
    {
        using var testWs = new TestWorkspace();

        testWs.UserWorkspace.EnsureAcceptingNewWork();
        testWs.UserWorkspace.SealForAdoption();

        var ex = Assert.Throws<UserFacingException>(() => testWs.UserWorkspace.EnsureAcceptingNewWork());
        Assert.Equal(UserFacingException.WorkspaceMoving().Message, ex.Message);

        testWs.UserWorkspace.UnsealAfterFailedAdoption();
        testWs.UserWorkspace.EnsureAcceptingNewWork();
    }

    [Theory]
    [InlineData(null, ClientKey.Unknown)]
    [InlineData("", ClientKey.Unknown)]
    [InlineData("   ", ClientKey.Unknown)]
    [InlineData("  198.51.100.5  ", "198.51.100.5")]
    public void ClientKey_For_NullOrBlank_ReturnsUnknown(string? rawIp, string expected)
    {
        Assert.Equal(expected, ClientKey.For(rawIp));
    }

    [Fact]
    public void UserFacingException_Factories_SetStatusCode()
    {
        Assert.Equal(422, UserFacingException.UnreadableAudio().StatusCode);
        Assert.Equal(413, UserFacingException.UploadTooLarge(1024).StatusCode);
        Assert.Equal(503, UserFacingException.ServerBusy().StatusCode);
        Assert.Equal(504, UserFacingException.DownloadTimedOut(TimeSpan.FromSeconds(5)).StatusCode);
        Assert.Equal(504, UserFacingException.ProcessingTimedOut(TimeSpan.FromSeconds(5)).StatusCode);
        Assert.Equal(429, UserFacingException.RateLimited(TimeSpan.FromSeconds(10)).StatusCode);
    }
}
