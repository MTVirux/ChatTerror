namespace ChatTerror.Server.Usage;

public sealed record UsageWindow(long Frames, long Tells, long Rejected, long Pushes, long PushFailures, int Installs, int Devices);

public sealed record UsageHour(long Start, long Frames, long Tells, long Rejected, long Pushes, long PushFailures);

// Only whole hours up to UpdatedAt, so the numbers move once an hour and can't show who just came online.
public sealed record UsageSnapshot(long UpdatedAt, UsageWindow Hour, UsageWindow Day, UsageWindow Week, IReadOnlyList<UsageHour> Hourly);
