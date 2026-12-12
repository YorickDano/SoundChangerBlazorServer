using Microsoft.Extensions.Time.Testing;

namespace SoundChanger.Tests.Testing.Fakes;

/// <summary>
/// <see cref="FakeTimeProvider"/> subclass that notifies tests when a background service
/// or component registers a timer, eliminating race conditions with .NET 10's async
/// <see cref="Microsoft.Extensions.Hosting.BackgroundService.StartAsync"/>.
/// </summary>
internal sealed class ObservableFakeTimeProvider(DateTimeOffset startDateTime) : FakeTimeProvider(startDateTime)
{
    private readonly TaskCompletionSource _timerRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ObservableFakeTimeProvider()
        : this(Builders.TestOptions.DefaultUtcNow)
    {
    }

    public Task WaitForTimerRegistrationAsync(CancellationToken cancellationToken = default) =>
        _timerRegistered.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        _timerRegistered.TrySetResult();
        return timer;
    }
}
