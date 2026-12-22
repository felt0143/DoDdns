using System.Threading.Channels;

namespace DoDdns.Tests;

// Controls one-shot timers used by Task.Delay without waiting for real time to pass.
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly Channel<PendingDelay> delays = Channel.CreateUnbounded<PendingDelay>();
    private long timestamp;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref timestamp);
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (period != Timeout.InfiniteTimeSpan)
        {
            throw new NotSupportedException("Only one-shot timers are supported");
        }

        var delay = new PendingDelay(this, callback, state, dueTime);
        delays.Writer.TryWrite(delay);
        return delay;
    }

    public ValueTask<PendingDelay> WaitForDelayAsync(CancellationToken cancellationToken) =>
        delays.Reader.ReadAsync(cancellationToken);

    internal sealed class PendingDelay(ManualTimeProvider clock, TimerCallback callback, object? state, TimeSpan duration) : ITimer
    {
        private int disposed;

        public TimeSpan Duration { get; } = duration;
        public bool IsDisposed => Volatile.Read(ref disposed) != 0;

        public void Elapse()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                throw new InvalidOperationException("The delay has already completed or been disposed");
            }

            Interlocked.Add(ref clock.timestamp, Duration.Ticks);
            callback(state);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

        public void Dispose() => Interlocked.Exchange(ref disposed, 1);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
