using ChatTerror.Server.Data;
using ChatTerror.Server.Relay;

namespace ChatTerror.Server.Usage;

public sealed class UsageService : BackgroundService
{
    private const int WeekHours = 168;

    private readonly RelayStore store;
    private readonly ConnectionRegistry registry;
    private readonly UsageCounter counter;
    private readonly TimeProvider time;
    private readonly ILogger<UsageService> log;

    public UsageService(RelayStore store, ConnectionRegistry registry, UsageCounter counter, TimeProvider time, ILogger<UsageService> log)
    {
        this.store = store;
        this.registry = registry;
        this.counter = counter;
        this.time = time;
        this.log = log;
        Snapshot = Rebuild(CurrentHour);
    }

    public UsageSnapshot Snapshot { get; private set; }

    private long CurrentHour => time.GetUtcNow().ToUnixTimeMilliseconds() / RelayStore.UsageHourMs;

    public void Flush()
    {
        var counts = counter.TakePending();
        if (counts.Any(count => count != 0))
            store.AddUsage(CurrentHour, counts);
    }

    // Only rebuilds once a new hour has started.
    public void Refresh()
    {
        var hour = CurrentHour;
        if (hour != Snapshot.UpdatedAt / RelayStore.UsageHourMs)
            Snapshot = Rebuild(hour);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                Flush();
                Refresh();
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Usage update failed");
            }
        }
    }

    // Flushes after the timer loop has stopped, so counts since the last tick survive a restart.
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Flush();
    }

    private UsageSnapshot Rebuild(long hour)
    {
        store.DeleteUsageBefore(hour - WeekHours);
        var snapshot = Build(hour);
        LogSummary(snapshot);
        return snapshot;
    }

    private UsageSnapshot Build(long hour)
    {
        var rows = store.UsageSince(hour - WeekHours).ToDictionary(row => row.Start);
        var hourly = new UsageHour[WeekHours];
        for (var i = 0; i < WeekHours; i++)
        {
            var start = (hour - WeekHours + i) * RelayStore.UsageHourMs;
            hourly[i] = rows.GetValueOrDefault(start) ?? new UsageHour(start, 0, 0, 0, 0, 0);
        }

        // last_seen only moves on connect and disconnect, so long-lived connections come from the registry.
        var connectedInstalls = registry.ConnectedInstallIds.ToList();
        var connectedDevices = registry.ConnectedDeviceIds.ToList();

        UsageWindow Window(int hours)
        {
            var span = hourly[^hours..];
            var since = (hour - hours) * RelayStore.UsageHourMs;
            return new UsageWindow(
                span.Sum(h => h.Frames),
                span.Sum(h => h.Tells),
                span.Sum(h => h.Rejected),
                span.Sum(h => h.Pushes),
                span.Sum(h => h.PushFailures),
                store.InstallsSeenSince(since).Union(connectedInstalls).Count(),
                store.DevicesSeenSince(since).Union(connectedDevices).Count());
        }

        return new UsageSnapshot(hour * RelayStore.UsageHourMs, Window(1), Window(24), Window(WeekHours), hourly);
    }

    private void LogSummary(UsageSnapshot snapshot)
    {
        string Each(Func<UsageWindow, long> value) => $"{value(snapshot.Hour)}/{value(snapshot.Day)}/{value(snapshot.Week)}";

        log.LogInformation(
            "Usage last 1h/24h/7d: frames {Frames}, tells {Tells}, rejected {Rejected}, pushes {Pushes}, push failures {PushFailures}, installs {Installs}, devices {Devices}",
            Each(w => w.Frames), Each(w => w.Tells), Each(w => w.Rejected), Each(w => w.Pushes), Each(w => w.PushFailures),
            Each(w => w.Installs), Each(w => w.Devices));
    }
}
