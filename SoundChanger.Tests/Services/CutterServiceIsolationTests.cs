using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class CutterServiceIsolationTests
{
    [Fact]
    public async Task LoadAndDelete_IsolatesCutsStrictlyPerWorkspace()
    {
        using var workspaces = new TestWorkspaceManager();
        var ct = TestContext.Current.CancellationToken;

        var wsA = workspaces.CreateGuestWorkspace(out _);
        var wsB = workspaces.CreateGuestWorkspace(out _);
        workspaces.SeedWaveTrack(wsA, "songA.wav", seconds: 2.0);
        workspaces.SeedWaveTrack(wsB, "songB.wav", seconds: 2.0);

        var cutterA = new CutterService(wsA);
        var cutterB = new CutterService(wsB);

        var cutB = await cutterB.CutAsync(
            wsB.AudioService.GetCurrentFile(),
            AudioFileBuilder.WavCut(0.2, 1.0),
            ct);

        var stateA = await cutterA.LoadAsync(ct);
        var stateB = await cutterB.LoadAsync(ct);

        Assert.Empty(stateA.Cutters);
        Assert.Single(stateB.Cutters);

        // User A cannot delete a cut file belonging to User B's workspace.
        var deleted = await cutterA.DeleteCutAsync(cutB, ct);
        Assert.False(deleted);
        Assert.True(File.Exists(cutB.FilePath));
    }
}
