namespace DoDdns.Services;

internal sealed record HealthSnapshot(string Status, DateTimeOffset? LastCheckUtc,
    DateTimeOffset? LastSuccessfulCheckUtc, int ConsecutiveFailures);

internal sealed class HealthMonitor(TimeProvider timeProvider)
{
    private static readonly TimeSpan CheckGracePeriod = TimeSpan.FromMinutes(5);
    private readonly object sync = new();
    private HealthSnapshot snapshot = new("starting", null, null, 0);
    private long lastSuccessTimestamp;
    private TimeSpan maximumCheckAge;

    public void RecordSuccess(TimeSpan updatePeriod)
    {
        lock (sync)
        {
            var now = timeProvider.GetUtcNow();
            lastSuccessTimestamp = timeProvider.GetTimestamp();
            maximumCheckAge = updatePeriod + CheckGracePeriod;
            snapshot = new("healthy", now, now, 0);
        }
    }

    public void RecordFailure()
    {
        lock (sync)
        {
            snapshot = snapshot with
            {
                Status = "unhealthy",
                LastCheckUtc = timeProvider.GetUtcNow(),
                ConsecutiveFailures = snapshot.ConsecutiveFailures + 1
            };
        }
    }

    public HealthSnapshot GetSnapshot()
    {
        lock (sync)
        {
            if (snapshot.Status == "healthy" && timeProvider.GetElapsedTime(lastSuccessTimestamp) > maximumCheckAge)
            {
                return snapshot with { Status = "stale" };
            }

            return snapshot;
        }
    }
}
