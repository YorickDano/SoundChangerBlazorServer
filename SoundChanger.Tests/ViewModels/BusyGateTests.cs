using SoundChanger.Tests.Testing.Attributes;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.ViewModels;

[TestCategory(TestCategory.Unit)]
public class BusyGateTests
{
    [Fact]
    public void TryEnter_WhenBusy_ReturnsFalse()
    {
        var gate = new BusyGate();

        Assert.True(gate.TryEnter("First", out var firstGen));
        Assert.True(gate.IsBusy);
        Assert.True(gate.IsCurrent(firstGen));

        Assert.False(gate.TryEnter("Second", out var secondGen));
        Assert.Equal(0, secondGen);
        Assert.False(gate.IsCurrent(secondGen));
        Assert.Equal("First", gate.Operation);
    }

    [Fact]
    public void Exit_StaleGeneration_DoesNotClearNewOperation()
    {
        var gate = new BusyGate();

        Assert.True(gate.TryEnter("Old", out var oldGen));
        gate.Supersede();
        Assert.False(gate.IsBusy);
        Assert.False(gate.IsCurrent(oldGen));

        Assert.True(gate.TryEnter("New", out var newGen));
        Assert.True(gate.IsBusy);
        Assert.True(gate.IsCurrent(newGen));

        gate.Exit(oldGen);

        Assert.True(gate.IsBusy);
        Assert.True(gate.IsCurrent(newGen));
        Assert.Equal("New", gate.Operation);

        gate.Exit(newGen);

        Assert.False(gate.IsBusy);
        Assert.Null(gate.Operation);
    }

    [Fact]
    public void Operation_SetOnEnter_ClearedOnExit()
    {
        var gate = new BusyGate();

        Assert.False(gate.IsBusy);
        Assert.Null(gate.Operation);

        Assert.True(gate.TryEnter("Upload", out var gen));
        Assert.True(gate.IsBusy);
        Assert.Equal("Upload", gate.Operation);

        gate.Exit(gen);

        Assert.False(gate.IsBusy);
        Assert.Null(gate.Operation);
    }
}
