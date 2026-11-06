using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ChatTerror.Server.Data;
using ChatTerror.Server.Tests.Support;
using ChatTerror.Server.Usage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ChatTerror.Server.Tests;

public class UsageStatsTests
{
    private const long HourMs = RelayStore.UsageHourMs;

    [Fact]
    public void Flush_AddsUpWithinAnHourAndSplitsAcrossHours()
    {
        using var app = new RelayApp();
        var (store, counter, usage) = Services(app);
        StartNextHour(app);
        var hour = CurrentHour(app);

        usage.Flush();
        Assert.Empty(store.UsageSince(0));

        counter.Add(UsageMetric.Frames);
        counter.Add(UsageMetric.Tells);
        usage.Flush();
        counter.Add(UsageMetric.Frames);
        counter.Add(UsageMetric.PushFailures);
        app.Time.Advance(TimeSpan.FromMinutes(59));
        usage.Flush();
        app.Time.Advance(TimeSpan.FromMinutes(1));
        counter.Add(UsageMetric.Pushes);
        counter.Add(UsageMetric.Rejected);
        usage.Flush();

        Assert.Equal(
            [new UsageHour(hour * HourMs, 2, 1, 0, 0, 1), new UsageHour((hour + 1) * HourMs, 0, 0, 1, 1, 0)],
            store.UsageSince(hour));
    }

    [Fact]
    public void Refresh_DropsHoursOlderThanAWeek()
    {
        using var app = new RelayApp();
        var (store, _, usage) = Services(app);
        StartNextHour(app);
        var hour = CurrentHour(app);
        store.AddUsage(hour - 169, [1, 0, 0, 0, 0]);
        store.AddUsage(hour - 168, [2, 0, 0, 0, 0]);
        store.AddUsage(hour - 1, [3, 0, 0, 0, 0]);

        usage.Refresh();

        Assert.Equal([(hour - 168) * HourMs, (hour - 1) * HourMs], store.UsageSince(0).Select(row => row.Start));
    }

    [Fact]
    public void Snapshot_SumsWholeHoursAndZeroFillsTheWeek()
    {
        using var app = new RelayApp();
        var (store, _, usage) = Services(app);
        StartNextHour(app);
        var hour = CurrentHour(app);
        store.AddUsage(hour, [500, 0, 0, 0, 0]);
        store.AddUsage(hour - 1, [1, 2, 3, 4, 5]);
        store.AddUsage(hour - 2, [10, 20, 30, 40, 50]);
        store.AddUsage(hour - 30, [100, 0, 0, 0, 0]);
        store.AddUsage(hour - 168, [1000, 0, 0, 0, 0]);

        usage.Refresh();
        var snapshot = usage.Snapshot;

        Assert.Equal(hour * HourMs, snapshot.UpdatedAt);
        Assert.Equal(new UsageWindow(1, 2, 3, 4, 5, 0, 0), snapshot.Hour);
        Assert.Equal(new UsageWindow(11, 22, 33, 44, 55, 0, 0), snapshot.Day);
        Assert.Equal(new UsageWindow(1111, 22, 33, 44, 55, 0, 0), snapshot.Week);
        Assert.Equal(Enumerable.Range(0, 168).Select(i => (hour - 168 + i) * HourMs), snapshot.Hourly.Select(row => row.Start));
        Assert.Equal(new UsageHour((hour - 168) * HourMs, 1000, 0, 0, 0, 0), snapshot.Hourly[0]);
        Assert.Equal(new UsageHour((hour - 30) * HourMs, 100, 0, 0, 0, 0), snapshot.Hourly[138]);
        Assert.Equal(new UsageHour((hour - 1) * HourMs, 1, 2, 3, 4, 5), snapshot.Hourly[^1]);
        Assert.Equal(164, snapshot.Hourly.Count(row => row == new UsageHour(row.Start, 0, 0, 0, 0, 0)));
    }

    [Fact]
    public async Task Snapshot_CountsSeenAndConnectedIdsOnce()
    {
        using var app = new RelayApp();
        var (_, _, usage) = Services(app);
        var connected = await app.RegisterInstallAsync();
        await app.RegisterInstallAsync();
        await using var plugin = await app.ConnectAsync(connected.InstallToken);
        var online = await app.PairDeviceAsync(connected, plugin);
        await app.PairDeviceAsync(connected, plugin);
        await using var phone = await app.ConnectAsync(online.DeviceToken);
        await phone.BarrierAsync();

        // Every last_seen is now older than a day but inside the week.
        app.Time.Advance(TimeSpan.FromDays(2));
        StartNextHour(app);
        await app.RegisterInstallAsync();
        usage.Refresh();
        var snapshot = usage.Snapshot;

        Assert.Equal((2, 1), (snapshot.Hour.Installs, snapshot.Hour.Devices));
        Assert.Equal((2, 1), (snapshot.Day.Installs, snapshot.Day.Devices));
        Assert.Equal((3, 2), (snapshot.Week.Installs, snapshot.Week.Devices));
    }

    [Fact]
    public void Snapshot_OnlyChangesOnceTheHourRolls()
    {
        using var app = new RelayApp();
        var (_, counter, usage) = Services(app);
        StartNextHour(app);
        usage.Refresh();
        var first = usage.Snapshot;

        counter.Add(UsageMetric.Frames);
        usage.Flush();
        app.Time.Advance(TimeSpan.FromMinutes(59));
        usage.Refresh();
        Assert.Same(first, usage.Snapshot);

        app.Time.Advance(TimeSpan.FromMinutes(1));
        usage.Refresh();
        Assert.Equal(first.UpdatedAt + HourMs, usage.Snapshot.UpdatedAt);
        Assert.Equal(1, usage.Snapshot.Hour.Frames);
    }

    [Fact]
    public void Refresh_LogsOneSummaryLine()
    {
        var logs = new LogCapture();
        using var app = new RelayApp { ExtraServices = services => services.AddSingleton<ILoggerProvider>(logs) };
        var (store, _, usage) = Services(app);
        StartNextHour(app);
        var hour = CurrentHour(app);
        store.AddUsage(hour - 1, [120, 8, 0, 5, 0]);
        store.AddUsage(hour - 30, [2180, 142, 3, 75, 1]);
        logs.Messages.Clear();

        usage.Refresh();
        usage.Refresh();

        Assert.Equal(
            "Usage last 1h/24h/7d: frames 120/120/2300, tells 8/8/150, rejected 0/0/3, pushes 5/5/80, push failures 0/0/1, installs 0/0/0, devices 0/0/0",
            Assert.Single(logs.Messages));
    }

    [Fact]
    public async Task StatsEndpoint_ReturnsCamelCaseSnapshot()
    {
        using var app = new RelayApp();
        var (store, _, usage) = Services(app);
        StartNextHour(app);
        store.AddUsage(CurrentHour(app) - 1, [1, 2, 3, 4, 5]);
        usage.Refresh();

        var response = await app.Client().GetAsync("/api/stats");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("public, max-age=60", response.Headers.CacheControl?.ToString());
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.Equal(["updatedAt", "hour", "day", "week", "hourly"], root.EnumerateObject().Select(property => property.Name));
        Assert.Equal(usage.Snapshot.UpdatedAt, root.GetProperty("updatedAt").GetInt64());
        foreach (var window in new[] { "hour", "day", "week" })
        {
            Assert.Equal(["frames", "tells", "rejected", "pushes", "pushFailures", "installs", "devices"],
                root.GetProperty(window).EnumerateObject().Select(property => property.Name));
        }
        Assert.Equal(5, root.GetProperty("hour").GetProperty("pushFailures").GetInt64());

        var hourly = root.GetProperty("hourly");
        Assert.Equal(168, hourly.GetArrayLength());
        Assert.Equal(["start", "frames", "tells", "rejected", "pushes", "pushFailures"], hourly[0].EnumerateObject().Select(property => property.Name));
        Assert.Equal(usage.Snapshot.UpdatedAt - HourMs, hourly[167].GetProperty("start").GetInt64());
    }

    [Fact]
    public async Task StatsEndpoint_AllowsPlainGetsWithOrWithoutOrigin()
    {
        using var app = new RelayApp();

        Assert.Equal(HttpStatusCode.OK, (await app.Client().GetAsync("/api/stats")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Client(origin: "http://localhost").GetAsync("/api/stats")).StatusCode);
    }

    [Fact]
    public async Task StatsEndpoint_DisabledReturns404()
    {
        using var app = new RelayApp(new() { ["Relay:PublicStats"] = "false" });

        var response = await app.Client().GetAsync("/api/stats");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("statsDisabled", (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error);
    }

    [Fact]
    public async Task StatsEndpoint_IsRateLimited()
    {
        using var app = new RelayApp(new() { ["Relay:StatsRequestsPerMinute"] = "2" });
        var client = app.Client();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/stats")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/stats")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/api/stats")).StatusCode);
    }

    [Fact]
    public async Task Counts_SurviveARestart()
    {
        using var first = new RelayApp();
        var (_, counter, usage) = Services(first);
        for (var i = 0; i < 3; i++)
            counter.Add(UsageMetric.Tells);
        await usage.StopAsync(CancellationToken.None);

        using var second = new RelayApp(new() { ["Relay:DbPath"] = first.DbPath });
        second.Time.Advance(first.Time.GetUtcNow() - second.Time.GetUtcNow() + TimeSpan.FromHours(1));

        Assert.Equal(3, second.Services.GetRequiredService<UsageService>().Snapshot.Hour.Tells);
        var stats = await second.Client().GetFromJsonAsync<JsonElement>("/api/stats");
        Assert.Equal(3, stats.GetProperty("hour").GetProperty("tells").GetInt64());
    }

    private static (RelayStore Store, UsageCounter Counter, UsageService Usage) Services(RelayApp app) =>
        (app.Services.GetRequiredService<RelayStore>(), app.Services.GetRequiredService<UsageCounter>(),
            app.Services.GetRequiredService<UsageService>());

    private static long CurrentHour(RelayApp app) => app.Time.GetUtcNow().ToUnixTimeMilliseconds() / HourMs;

    private static void StartNextHour(RelayApp app) =>
        app.Time.Advance(TimeSpan.FromMilliseconds(HourMs - app.Time.GetUtcNow().ToUnixTimeMilliseconds() % HourMs));

    private sealed class LogCapture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => categoryName == typeof(UsageService).FullName ? this : NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Enqueue(formatter(state, exception));

        public void Dispose()
        {
        }
    }
}
