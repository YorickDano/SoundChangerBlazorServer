using SoundChanger.Tests.Testing.Attributes;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class KeyedConcurrencyGateTests
{
    [Fact]
    public async Task RunAsync_SameKey_AtMostPermitsConcurrently()
    {
        var gate = new KeyedConcurrencyGate(permitsPerKey: 2);
        var ct = TestContext.Current.CancellationToken;
        var active = 0;
        var peak = 0;
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 5).Select(i => gate.RunAsync(
            "ws-a",
            async innerCt =>
            {
                var now = Interlocked.Increment(ref active);
                while (true)
                {
                    var currentPeak = Volatile.Read(ref peak);
                    if (now <= currentPeak || Interlocked.CompareExchange(ref peak, now, currentPeak) == currentPeak)
                    {
                        break;
                    }
                }

                if (now == 2)
                {
                    bothEntered.TrySetResult();
                }

                await release.Task.WaitAsync(innerCt);
                await Task.Yield();
                Interlocked.Decrement(ref active);
                return i;
            },
            ct)).ToArray();

        await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await Task.Delay(30, ct);
        Assert.Equal(2, Volatile.Read(ref peak));

        release.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.Equal([0, 1, 2, 3, 4], results);
        Assert.Equal(2, Volatile.Read(ref peak));
        Assert.Equal(0, gate.TrackedKeyCount);
    }

    [Fact]
    public async Task RunAsync_DifferentKeys_Independent()
    {
        var gate = new KeyedConcurrencyGate(permitsPerKey: 1);
        var ct = TestContext.Current.CancellationToken;
        var aStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var taskA = gate.RunAsync(
            "ws-a",
            async innerCt =>
            {
                aStarted.TrySetResult();
                await releaseA.Task.WaitAsync(innerCt);
                return "a";
            },
            ct);

        await aStarted.Task.WaitAsync(ct);

        var resultB = await gate.RunAsync("ws-b", _ => Task.FromResult("b"), ct);
        Assert.Equal("b", resultB);

        releaseA.SetResult();
        Assert.Equal("a", await taskA);
        Assert.Equal(0, gate.TrackedKeyCount);
    }

    [Fact]
    public async Task RunAsync_CancelWhileWaiting_RemovesEntry()
    {
        var gate = new KeyedConcurrencyGate(permitsPerKey: 1);
        var ct = TestContext.Current.CancellationToken;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = gate.RunAsync(
            "ws-a",
            async innerCt =>
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(innerCt);
                return 1;
            },
            ct);

        await firstStarted.Task.WaitAsync(ct);

        using var waiterCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waiting = gate.RunAsync("ws-a", _ => Task.FromResult(2), waiterCts.Token);
        await waiterCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        releaseFirst.SetResult();
        Assert.Equal(1, await first);
        Assert.Equal(0, gate.TrackedKeyCount);
    }

    [Fact]
    public async Task RunAsync_BodyThrows_ReleasesAndRemovesEntry()
    {
        var gate = new KeyedConcurrencyGate(permitsPerKey: 1);
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            gate.RunAsync<int>("ws-a", _ => throw new InvalidOperationException("boom"), ct));

        Assert.Equal(0, gate.TrackedKeyCount);
        Assert.Equal(42, await gate.RunAsync("ws-a", _ => Task.FromResult(42), ct));
        Assert.Equal(0, gate.TrackedKeyCount);
    }
}
