using SoundChanger.Core.Utils;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class WorkspacePathGuardTests
{
    [Fact]
    public void IsWithinRoot_AcceptsNestedFilesAndDoubleDotPrefixFileNames()
    {
        using var dir = new TestDirectory();
        var root = dir.SubDirectory("ws");

        Assert.True(WorkspacePathGuard.IsWithinRoot(root, Path.Combine(root, "track.mp3")));
        Assert.True(WorkspacePathGuard.IsWithinRoot(root, Path.Combine(root, "sub", "track.mp3")));
        Assert.True(WorkspacePathGuard.IsWithinRoot(root, Path.Combine(root, "sub", "..", "track.mp3")));
        Assert.True(WorkspacePathGuard.IsWithinRoot(root, Path.Combine(root, "..leading-dots.mp3")));
        Assert.True(WorkspacePathGuard.IsWithinRoot(root + Path.DirectorySeparatorChar, Path.Combine(root, "track.mp3")));
    }

    [Fact]
    public void IsWithinRoot_BlocksRootSelfParentSiblingPrefixTraversalAndEmptyInputs()
    {
        using var dir = new TestDirectory();
        var root = dir.SubDirectory("ws");
        var sibling = dir.SubDirectory("ws-other");

        Assert.False(WorkspacePathGuard.IsWithinRoot(root, root));
        Assert.False(WorkspacePathGuard.IsWithinRoot(root, root + Path.DirectorySeparatorChar));
        Assert.False(WorkspacePathGuard.IsWithinRoot(root, Path.GetFullPath(Path.Combine(root, ".."))));
        Assert.False(WorkspacePathGuard.IsWithinRoot(root, Path.Combine(sibling, "track.mp3")));
        Assert.False(WorkspacePathGuard.IsWithinRoot(root, Path.Combine(root, "..", "ws-other", "track.mp3")));
        Assert.False(WorkspacePathGuard.IsWithinRoot(string.Empty, Path.Combine(root, "track.mp3")));
        Assert.False(WorkspacePathGuard.IsWithinRoot(root, "   "));
    }
}
