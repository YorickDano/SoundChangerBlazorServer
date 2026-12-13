using SoundChanger.Core.Utils;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class WorkspacePathGuardTests
{
    [Fact]
    public void IsWithinRoot_AcceptsNestedFileAndBlocksSiblingPrefixAndTraversal()
    {
        using var dir = new TestDirectory();
        var root = dir.SubDirectory("ws");
        var sibling = dir.SubDirectory("ws-other");

        Assert.True(WorkspacePathGuard.IsWithinRoot(root, Path.Combine(root, "track.mp3")));
        Assert.False(WorkspacePathGuard.IsWithinRoot(root, Path.Combine(sibling, "track.mp3")));
        Assert.False(WorkspacePathGuard.IsWithinRoot(root, Path.Combine(root, "..", "ws-other", "track.mp3")));
        Assert.False(WorkspacePathGuard.IsWithinRoot(string.Empty, Path.Combine(root, "track.mp3")));
    }
}
