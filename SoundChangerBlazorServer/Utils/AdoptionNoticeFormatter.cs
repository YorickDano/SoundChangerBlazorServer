using System.Globalization;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Utils;

public readonly record struct AdoptionNoticeBanner(string Text, string CssModifier);

/// <summary>
/// Maps a <see cref="GuestAdoptionResult"/> to its banner copy and CSS modifier in a single pass.
/// </summary>
public static class AdoptionNoticeFormatter
{
    public const string InfoModifier = "adoption-notice-banner--info";
    public const string WarningModifier = "adoption-notice-banner--warning";
    public const string ErrorModifier = "adoption-notice-banner--error";

    public static AdoptionNoticeBanner? FormatBanner(GuestAdoptionResult? notice)
    {
        if (notice is null)
        {
            return null;
        }

        return notice.Status switch
        {
            GuestAdoptionStatus.Deferred => new AdoptionNoticeBanner(
                "Signed in. Your guest files will be moved here as soon as the current operation finishes.",
                InfoModifier),
            GuestAdoptionStatus.Failed => new AdoptionNoticeBanner(
                "We could not move your guest files to your account.",
                ErrorModifier),
            GuestAdoptionStatus.Completed when notice.HasDataLoss || notice.JobsCancelled > 0 => new AdoptionNoticeBanner(
                BuildWarningMessage(notice),
                WarningModifier),
            GuestAdoptionStatus.Completed => new AdoptionNoticeBanner(
                "Your guest files were moved to your account.",
                InfoModifier),
            _ => null
        };
    }

    private static string BuildWarningMessage(GuestAdoptionResult notice)
    {
        if (notice.JobsCancelled == 0)
        {
            return BuildLossMessage(notice);
        }

        var jobs = notice.JobsCancelled == 1
            ? "1 unfinished guest job was cancelled after the wait limit."
            : $"{notice.JobsCancelled} unfinished guest jobs were cancelled after the wait limit.";
        return notice.HasDataLoss || notice.FilesMoved > 0 ? $"{BuildLossMessage(notice)} {jobs}" : jobs;
    }

    private static string BuildLossMessage(GuestAdoptionResult notice)
    {
        var quotaPart = notice.FilesDroppedForQuota > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{notice.FilesDroppedForQuota} guest file(s) ({Format.Megabytes(notice.BytesDroppedForQuota):F1} MB) did not fit into your account storage and were removed.")
            : null;

        var failedPart = notice.FilesFailed > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{notice.FilesFailed} file(s) could not be moved and were removed.")
            : null;

        return quotaPart is not null && failedPart is not null
            ? $"{quotaPart} {failedPart}"
            : quotaPart ?? failedPart ?? "Your guest files were moved to your account.";
    }
}
