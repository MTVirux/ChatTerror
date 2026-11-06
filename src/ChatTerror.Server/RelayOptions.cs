namespace ChatTerror.Server;

public sealed class RelayOptions
{
    public const string Section = "Relay";

    public string DbPath { get; set; } = "chatterror.db";

    public string VapidPublicKey { get; set; } = "";

    public string VapidPrivateKey { get; set; } = "";

    public string VapidSubject { get; set; } = "mailto:admin@localhost";

    // Lists are comma separated, so each fits in a single environment variable.
    public string AllowedOrigins { get; set; } = "";

    // IPs or CIDRs whose X-Forwarded-* headers are trusted. Empty disables forwarded headers.
    public string TrustedProxies { get; set; } = "";

    public double FramesPerSecond { get; set; } = 20;

    public int FrameBurst { get; set; } = 40;

    public TimeSpan AuthTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public int MaxSocketsPerClient { get; set; } = 20;

    public int SocketConnectsPerMinute { get; set; } = 60;

    public int PushSubscriptionsPerMinute { get; set; } = 10;

    public int TellRequestsPerMinute { get; set; } = 60;

    public int TellsPerRecipientPerMinute { get; set; } = 30;

    public TimeSpan TellPushCooldown { get; set; } = TimeSpan.FromSeconds(10);

    // Across all installs. Once full, friend tells are pushed directly again.
    public int MaxDeferredTellPushes { get; set; } = 10000;

    public int MaxQueuedTellsPerSender { get; set; } = 20;

    // "*.example.com" matches any subdomain of example.com, but not example.com itself.
    public string PushServiceHosts { get; set; } = "fcm.googleapis.com,*.push.services.mozilla.com,*.push.apple.com,*.notify.windows.com";

    public int PairingRequestsPerMinute { get; set; } = 10;

    public int PortraitRequestsPerMinute { get; set; } = 120;

    public int StatsRequestsPerMinute { get; set; } = 60;

    // Off makes /api/stats return 404. The counts are still kept and logged.
    public bool PublicStats { get; set; } = true;

    public int InstallsPerHour { get; set; } = 5;

    // Across all clients, so a large pool of addresses cannot fill the database.
    public int MaxInstallsPerDay { get; set; } = 2000;

    public int PairingsPerInstallPerHour { get; set; } = 10;

    // Per install and friend. Profiles only change when characters do, plus once per reconnect.
    public int FriendProfilesPerHour { get; set; } = 30;

    // Installs with no devices are deleted once they have not connected for this long.
    public TimeSpan InstallTtl { get; set; } = TimeSpan.FromDays(30);

    // Installs are deleted with all their devices once the plugin has not connected for this long.
    public TimeSpan InactiveInstallTtl { get; set; } = TimeSpan.FromDays(90);

    public TimeSpan InactiveDeviceTtl { get; set; } = TimeSpan.FromDays(90);

    public TimeSpan PendingDeviceTtl { get; set; } = TimeSpan.FromHours(1);

    public int MaxConcurrentPushes { get; set; } = 32;

    public int MaxPushesPerInstall { get; set; } = 4;

    public TimeSpan PushTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public long MaxConcurrentConnections { get; set; } = 10000;

    public long MaxConcurrentUpgradedConnections { get; set; } = 5000;

    public long MaxRequestBodyBytes { get; set; } = 16 * 1024;

    public string[] GetAllowedOrigins() => SplitList(AllowedOrigins).Select(origin => origin.TrimEnd('/')).ToArray();

    public string[] GetTrustedProxies() => SplitList(TrustedProxies);

    public string[] GetPushServiceHosts() => SplitList(PushServiceHosts);

    private static string[] SplitList(string value) =>
        value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
