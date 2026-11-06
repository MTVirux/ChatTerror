using ChatTerror.Server.Usage;

namespace ChatTerror.Server.Data;

public sealed partial class RelayStore
{
    public const long UsageHourMs = 3_600_000;

    // Keyed by hour index (unix ms / UsageHourMs) and holding only counts, so no row can be tied to an install or device.
    private const string UsageSchema = """
        CREATE TABLE IF NOT EXISTS usage_hourly(
            hour INTEGER PRIMARY KEY,
            frames INTEGER NOT NULL DEFAULT 0,
            tells INTEGER NOT NULL DEFAULT 0,
            rejected INTEGER NOT NULL DEFAULT 0,
            pushes INTEGER NOT NULL DEFAULT 0,
            push_failures INTEGER NOT NULL DEFAULT 0);
        """;

    // Counts are indexed by UsageMetric and added to what the hour already has.
    public void AddUsage(long hour, long[] counts) =>
        Execute("""
            INSERT INTO usage_hourly(hour, frames, tells, rejected, pushes, push_failures)
            VALUES($hour, $frames, $tells, $rejected, $pushes, $pushFailures)
            ON CONFLICT(hour) DO UPDATE SET
                frames = frames + excluded.frames,
                tells = tells + excluded.tells,
                rejected = rejected + excluded.rejected,
                pushes = pushes + excluded.pushes,
                push_failures = push_failures + excluded.push_failures
            """,
            ("$hour", hour),
            ("$frames", counts[(int)UsageMetric.Frames]),
            ("$tells", counts[(int)UsageMetric.Tells]),
            ("$rejected", counts[(int)UsageMetric.Rejected]),
            ("$pushes", counts[(int)UsageMetric.Pushes]),
            ("$pushFailures", counts[(int)UsageMetric.PushFailures]));

    public List<UsageHour> UsageSince(long hour) =>
        Query("SELECT hour, frames, tells, rejected, pushes, push_failures FROM usage_hourly WHERE hour >= $hour ORDER BY hour",
            reader => new UsageHour(reader.GetInt64(0) * UsageHourMs, reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                reader.GetInt64(4), reader.GetInt64(5)),
            ("$hour", hour));

    public int DeleteUsageBefore(long hour) =>
        Execute("DELETE FROM usage_hourly WHERE hour < $hour", ("$hour", hour));

    public List<string> InstallsSeenSince(long since) =>
        Query("SELECT id FROM installs WHERE last_seen >= $since", reader => reader.GetString(0), ("$since", since));

    public List<string> DevicesSeenSince(long since) =>
        Query("SELECT id FROM devices WHERE last_seen >= $since", reader => reader.GetString(0), ("$since", since));
}
