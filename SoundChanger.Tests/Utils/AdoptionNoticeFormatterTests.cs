using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChangerBlazorServer.Utils;

namespace SoundChanger.Tests.Utils;

[TestCategory(TestCategory.Unit)]
public class AdoptionNoticeFormatterTests
{
    [Fact]
    public void FormatBanner_ReturnsNull_ForNullAndNothingToAdopt()
    {
        Assert.Null(AdoptionNoticeFormatter.FormatBanner(null));
        Assert.Null(AdoptionNoticeFormatter.FormatBanner(GuestAdoptionResult.Nothing));
    }

    [Fact]
    public void FormatBanner_MapsDeferredCompletedAndFailed()
    {
        var deferred = AdoptionNoticeFormatter.FormatBanner(new GuestAdoptionResult(GuestAdoptionStatus.Deferred));
        Assert.NotNull(deferred);
        Assert.Equal(AdoptionNoticeFormatter.InfoModifier, deferred.Value.CssModifier);
        Assert.Equal("Signed in. Your guest files will be moved here as soon as the current operation finishes.", deferred.Value.Text);

        var completed = AdoptionNoticeFormatter.FormatBanner(new GuestAdoptionResult(GuestAdoptionStatus.Completed, FilesMoved: 2));
        Assert.NotNull(completed);
        Assert.Equal(AdoptionNoticeFormatter.InfoModifier, completed.Value.CssModifier);
        Assert.Equal("Your guest files were moved to your account.", completed.Value.Text);

        var failed = AdoptionNoticeFormatter.FormatBanner(new GuestAdoptionResult(GuestAdoptionStatus.Failed));
        Assert.NotNull(failed);
        Assert.Equal(AdoptionNoticeFormatter.ErrorModifier, failed.Value.CssModifier);
        Assert.Equal("We could not move your guest files to your account.", failed.Value.Text);
    }

    [Fact]
    public void FormatBanner_FormatsQuotaAndFailedLossesWithWarningModifier()
    {
        var quotaOnly = AdoptionNoticeFormatter.FormatBanner(new GuestAdoptionResult(
            GuestAdoptionStatus.Completed,
            FilesMoved: 1,
            FilesDroppedForQuota: 2,
            BytesDroppedForQuota: 5 * 1024 * 1024));
        Assert.NotNull(quotaOnly);
        Assert.Equal(AdoptionNoticeFormatter.WarningModifier, quotaOnly.Value.CssModifier);
        Assert.Equal("2 guest file(s) (5.0 MB) did not fit into your account storage and were removed.", quotaOnly.Value.Text);

        var failedOnly = AdoptionNoticeFormatter.FormatBanner(new GuestAdoptionResult(
            GuestAdoptionStatus.Completed,
            FilesMoved: 1,
            FilesFailed: 3));
        Assert.NotNull(failedOnly);
        Assert.Equal(AdoptionNoticeFormatter.WarningModifier, failedOnly.Value.CssModifier);
        Assert.Equal("3 file(s) could not be moved and were removed.", failedOnly.Value.Text);

        var both = AdoptionNoticeFormatter.FormatBanner(new GuestAdoptionResult(
            GuestAdoptionStatus.Completed,
            FilesMoved: 1,
            FilesDroppedForQuota: 1,
            BytesDroppedForQuota: (long)(2.5 * 1024 * 1024),
            FilesFailed: 2));
        Assert.NotNull(both);
        Assert.Equal(AdoptionNoticeFormatter.WarningModifier, both.Value.CssModifier);
        Assert.Equal("1 guest file(s) (2.5 MB) did not fit into your account storage and were removed. 2 file(s) could not be moved and were removed.", both.Value.Text);
    }
}
