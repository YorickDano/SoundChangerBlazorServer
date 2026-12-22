using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class UserWorkspaceTests
{
    [Fact]
    public void AdoptionNotice_SetAndDismiss_RaisesStorageChanged()
    {
        using var testWs = new TestWorkspace();
        var notifications = 0;
        testWs.UserWorkspace.StorageChanged += () => Interlocked.Increment(ref notifications);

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
}
