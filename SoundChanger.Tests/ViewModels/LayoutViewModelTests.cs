using SoundChanger.Core.Jobs;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChanger.Tests.Testing.Harnesses;

namespace SoundChanger.Tests.ViewModels;

[TestCategory(TestCategory.Unit)]
public class LayoutViewModelTests
{
    [Fact]
    public void WorkspaceStorageText_FormatsUsedAndQuotaInMegabytes_WhenWorkspacePresent()
    {
        using var harness = new LayoutTestHarness(TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 10));
        harness.Workspace.Directory.WriteBytes("sample.mp3", new byte[2 * 1024 * 1024]);
        _ = harness.Workspace.UserWorkspace.GetUsedBytes();

        Assert.Equal("2.0 / 10 MB", harness.ViewModel.WorkspaceStorageText);
    }

    [Fact]
    public void WorkspaceStorageText_FallsBackToAudioServiceTotal_WhenWorkspaceIsNull()
    {
        using var harness = new LayoutTestHarness().WithoutWorkspace();
        harness.Workspace.AddMetadataTrack("track", sizeBytes: 2L * 1024 * 1024);

        var vm = harness.ViewModel;

        Assert.Equal("2.00 MB", vm.WorkspaceStorageText);
        Assert.False(vm.IsJobQueued);
        Assert.Equal(0, vm.QueuedJobCount);
    }

    [Fact]
    public void AuthProperties_ReflectUserContextAndOAuthConfiguration()
    {
        using var harness = new LayoutTestHarness()
            .WithUser(FakeUserContext.Authenticated(
                userId: "google:42",
                email: "ada.lovelace@example.com",
                displayName: "Ada Lovelace",
                avatarUrl: "https://example.test/ada.png"))
            .WithAntiforgeryToken("af-token-123");

        var vm = harness.ViewModel;

        Assert.True(vm.IsAuthenticated);
        Assert.True(vm.IsGoogleAuthConfigured);
        Assert.Equal("Ada Lovelace", vm.DisplayName);
        Assert.Equal("ada.lovelace@example.com", vm.Email);
        Assert.Equal("https://example.test/ada.png", vm.AvatarUrl);
        Assert.Equal("AL", vm.UserInitials);
        Assert.Equal("af-token-123", vm.AntiforgeryRequestToken);
        Assert.False(vm.CookiesUnavailable);
    }

    [Fact]
    public void CookiesUnavailable_ReflectsGuestFallbackFlag()
    {
        using var harness = new LayoutTestHarness()
            .WithUser(FakeUserContext.Guest(cookiesUnavailable: true));

        Assert.False(harness.ViewModel.IsAuthenticated);
        Assert.True(harness.ViewModel.CookiesUnavailable);
    }

    [Theory]
    [InlineData("Ada Lovelace", null, "AL")]
    [InlineData("Madonna", null, "M")]
    [InlineData(null, "guest@example.com", "G")]
    [InlineData("   ", null, "?")]
    public void UserInitials_ComputesExpectedInitials(string? displayName, string? email, string expected)
    {
        using var harness = new LayoutTestHarness()
            .WithUser(FakeUserContext.Authenticated(displayName: displayName, email: email));

        Assert.Equal(expected, harness.ViewModel.UserInitials);
    }

    [Fact]
    public void IsGoogleAuthConfigured_IsFalseWhenCredentialsMissing()
    {
        using var harness = new LayoutTestHarness().WithUnconfiguredGoogleOAuth();

        Assert.False(harness.ViewModel.IsGoogleAuthConfigured);
    }

    [Fact]
    public async Task QueueBannerText_HandlesSingularAndPluralQueuedJobs()
    {
        using var scheduler = new AudioJobScheduler(TestOptions.AudioLimits(o =>
        {
            o.MaxConcurrentProcessingJobs = 1;
            o.MaxQueuedJobs = 4;
        }));
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);

        try
        {
            using var ws1 = new TestWorkspace(jobScheduler: scheduler);
            using var ws2 = new TestWorkspace(jobScheduler: scheduler);
            using var harness = new LayoutTestHarness();
            harness.Replace<IUserWorkspace>(ws1.UserWorkspace);

            var queuedJob1 = ws1.UserWorkspace.RunJobAsync(AudioJobKind.Processing, _ => Task.FromResult(true), ct);

            Assert.True(harness.ViewModel.IsJobQueued);
            Assert.Equal(1, harness.ViewModel.QueuedJobCount);
            Assert.Contains("waiting in the queue", harness.ViewModel.QueueBannerText);
            Assert.DoesNotContain("jobs queued", harness.ViewModel.QueueBannerText);

            var queuedJob2 = ws2.UserWorkspace.RunJobAsync(AudioJobKind.Processing, _ => Task.FromResult(true), ct);

            Assert.Equal(2, harness.ViewModel.QueuedJobCount);
            Assert.Contains("(2 jobs queued)", harness.ViewModel.QueueBannerText);

            gate.SetResult(true);
            await Task.WhenAll(blocker, queuedJob1, queuedJob2);

            Assert.False(harness.ViewModel.IsJobQueued);
        }
        finally
        {
            gate.TrySetResult(true);
        }
    }
}
