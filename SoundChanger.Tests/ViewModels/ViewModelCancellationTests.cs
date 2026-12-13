using SoundChanger.Tests.Testing.Attributes;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.ViewModels;

[TestCategory(TestCategory.Unit)]
public class ViewModelCancellationTests
{
    [Fact]
    public void Dispose_MarksCanceledAndAvoidsObjectDisposedException()
    {
        var lifetime = new ViewModelCancellation();

        Assert.False(lifetime.IsDisposed);
        Assert.False(lifetime.IsCancellationRequested);
        Assert.False(lifetime.Token.IsCancellationRequested);

        lifetime.Dispose();
        lifetime.Dispose();

        Assert.True(lifetime.IsDisposed);
        Assert.True(lifetime.IsCancellationRequested);
        Assert.True(lifetime.Token.IsCancellationRequested);

        using var linked = lifetime.CreateLinked(CancellationToken.None);
        Assert.True(linked.IsCancellationRequested);
    }

    [Fact]
    public async Task RunLinkedAsync_ReturnsFallbackWhenDisposedDuringOperation()
    {
        var lifetime = new ViewModelCancellation();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var runTask = lifetime.RunLinkedAsync(async ct =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return "completed";
        }, TestContext.Current.CancellationToken, onLifetimeCanceled: "canceled");

        await started.Task;
        lifetime.Dispose();

        Assert.Equal("canceled", await runTask);
    }

    [Fact]
    public async Task RunLinkedAsync_PropagatesExternalCancellation()
    {
        using var lifetime = new ViewModelCancellation();
        using var externalCts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var runTask = lifetime.RunLinkedAsync(async ct =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return "completed";
        }, externalCts.Token);

        await started.Task;
        await externalCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
    }

    [Fact]
    public async Task ConcurrentDisposeAndAccess_NeverThrowsObjectDisposedException()
    {
        for (var iteration = 0; iteration < 50; iteration++)
        {
            var lifetime = new ViewModelCancellation();
            using var gate = new ManualResetEventSlim(false);

            var reader = Task.Run(() =>
            {
                gate.Wait();
                for (var i = 0; i < 200; i++)
                {
                    _ = lifetime.IsCancellationRequested;
                    _ = lifetime.Token.IsCancellationRequested;
                    using var linked = lifetime.CreateLinked(CancellationToken.None);
                    _ = linked.IsCancellationRequested;
                }
            }, TestContext.Current.CancellationToken);

            var disposer = Task.Run(() =>
            {
                gate.Wait();
                lifetime.Dispose();
            }, TestContext.Current.CancellationToken);

            gate.Set();
            await Task.WhenAll(reader, disposer);
        }
    }
}
