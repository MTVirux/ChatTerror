namespace ChatTerror.Server.Usage;

public enum UsageMetric
{
    Frames,
    Tells,
    Rejected,
    Pushes,
    PushFailures,
}

// Only plain counts, never who or what, so nothing here can be tied to an install or device.
public sealed class UsageCounter
{
    public static readonly int MetricCount = Enum.GetValues<UsageMetric>().Length;

    private readonly long[] pending = new long[MetricCount];

    public void Add(UsageMetric metric) => Interlocked.Increment(ref pending[(int)metric]);

    // Returns the counts added since the last call, indexed by UsageMetric, and resets them.
    public long[] TakePending()
    {
        var counts = new long[MetricCount];
        for (var i = 0; i < counts.Length; i++)
            counts[i] = Interlocked.Exchange(ref pending[i], 0);
        return counts;
    }
}
