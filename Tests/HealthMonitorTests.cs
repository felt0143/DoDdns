using DoDdns.Services;

namespace DoDdns.Tests;

public sealed class HealthMonitorTests
{
    [Fact]
    public void HealthTracksStartupFailuresSuccessAndRecovery()
    {
        var clock = new TestClock();
        var monitor = new HealthMonitor(clock);

        Assert.Equal(new HealthSnapshot("starting", null, null, 0), monitor.GetSnapshot());

        monitor.RecordFailure();
        Assert.Equal(new HealthSnapshot("unhealthy", clock.GetUtcNow(), null, 1), monitor.GetSnapshot());

        clock.Advance(TimeSpan.FromMinutes(1));
        monitor.RecordSuccess(TimeSpan.FromMinutes(15));
        var successTime = clock.GetUtcNow();
        Assert.Equal(new HealthSnapshot("healthy", successTime, successTime, 0), monitor.GetSnapshot());

        clock.Advance(TimeSpan.FromMinutes(15));
        monitor.RecordFailure();
        clock.Advance(TimeSpan.FromMinutes(15));
        monitor.RecordFailure();
        Assert.Equal(new HealthSnapshot("unhealthy", clock.GetUtcNow(), successTime, 2), monitor.GetSnapshot());

        clock.Advance(TimeSpan.FromMinutes(15));
        monitor.RecordSuccess(TimeSpan.FromMinutes(15));
        Assert.Equal(new HealthSnapshot("healthy", clock.GetUtcNow(), clock.GetUtcNow(), 0), monitor.GetSnapshot());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(180)]
    public void SuccessfulCheckBecomesStaleAfterPollingIntervalAndGracePeriod(int intervalMinutes)
    {
        var clock = new TestClock();
        var monitor = new HealthMonitor(clock);
        var period = TimeSpan.FromMinutes(intervalMinutes);
        monitor.RecordSuccess(period);
        var successTime = clock.GetUtcNow();

        clock.Advance(period + TimeSpan.FromMinutes(5));
        Assert.Equal("healthy", monitor.GetSnapshot().Status);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new HealthSnapshot("stale", successTime, successTime, 0), monitor.GetSnapshot());

        monitor.RecordSuccess(period);
        Assert.Equal("healthy", monitor.GetSnapshot().Status);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        private long timestamp;

        public override DateTimeOffset GetUtcNow() => now;
        public override long GetTimestamp() => timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan duration)
        {
            now += duration;
            timestamp += duration.Ticks;
        }
    }
}
