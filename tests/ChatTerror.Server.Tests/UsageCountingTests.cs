using System.Net;
using System.Net.Http.Json;
using ChatTerror.Protocol;
using ChatTerror.Server.Push;
using ChatTerror.Server.Relay;
using ChatTerror.Server.Tests.Support;
using ChatTerror.Server.Usage;
using Microsoft.Extensions.DependencyInjection;

namespace ChatTerror.Server.Tests;

public class UsageCountingTests
{
    private static long[] Counts(long frames = 0, long tells = 0, long rejected = 0, long pushes = 0, long pushFailures = 0)
    {
        var counts = new long[UsageCounter.MetricCount];
        counts[(int)UsageMetric.Frames] = frames;
        counts[(int)UsageMetric.Tells] = tells;
        counts[(int)UsageMetric.Rejected] = rejected;
        counts[(int)UsageMetric.Pushes] = pushes;
        counts[(int)UsageMetric.PushFailures] = pushFailures;
        return counts;
    }

    private static long[] Take(RelayApp app) => app.Services.GetRequiredService<UsageCounter>().TakePending();

    // A push is counted once its fire-and-forget send returns, so this sums the counts until one shows up.
    private static async Task<long[]> TakeAfterPushAsync(RelayApp app)
    {
        var counts = new long[UsageCounter.MetricCount];
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (counts[(int)UsageMetric.Pushes] + counts[(int)UsageMetric.PushFailures] == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
            var taken = Take(app);
            for (var i = 0; i < counts.Length; i++)
                counts[i] += taken[i];
        }
        return counts;
    }

    private static async Task SubscribePushAsync(RelayApp app, ClaimResponse device)
    {
        var response = await app.Client(device.DeviceToken).PutAsJsonAsync("/api/devices/me/push",
            new { endpoint = "https://1.1.1.1/sub", keys = new { p256dh = "p256", auth = "secret" } });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static async Task<(InstallResponse A, InstallResponse B)> FriendsAsync(RelayApp app)
    {
        using var keyA = P256.Generate();
        using var keyB = P256.Generate();
        var a = await app.RegisterInstallAsync(keyA);
        var b = await app.RegisterInstallAsync(keyB);
        await app.PairFriendsAsync(a, b);
        await app.PutTellBundleAsync(a.InstallToken, keyA);
        await app.PutTellBundleAsync(b.InstallToken, keyB);
        return (a, b);
    }

    [Fact]
    public async Task PluginToOnlineDevice_CountsAFrame()
    {
        using var app = new RelayApp();
        var install = await app.RegisterInstallAsync();
        await using var plugin = await app.ConnectAsync(install.InstallToken);
        var device = await app.PairDeviceAsync(install, plugin);
        await using var phone = await app.ConnectAsync(device.DeviceToken);
        await plugin.ReceiveAsync<DeviceOnlineFrame>();
        Take(app);

        await plugin.SendAsync(new SendFrame(device.DeviceId, "cipher"));
        await phone.ReceiveAsync<MsgFrame>();

        Assert.Equal(Counts(frames: 1), Take(app));
    }

    [Fact]
    public async Task DeviceToOnlinePlugin_CountsAFrame()
    {
        using var app = new RelayApp();
        var install = await app.RegisterInstallAsync();
        await using var plugin = await app.ConnectAsync(install.InstallToken);
        var device = await app.PairDeviceAsync(install, plugin);
        await using var phone = await app.ConnectAsync(device.DeviceToken);
        Take(app);

        await phone.SendAsync(new SendFrame(Payload: "from-phone"));
        await plugin.ReceiveAsync<MsgFrame>();

        Assert.Equal(Counts(frames: 1), Take(app));
    }

    [Fact]
    public async Task DroppedFrames_AreNotCounted()
    {
        using var app = new RelayApp();
        var install = await app.RegisterInstallAsync();
        var plugin = await app.ConnectAsync(install.InstallToken);
        var device = await app.PairDeviceAsync(install, plugin);
        Take(app);

        await plugin.SendAsync(new SendFrame(device.DeviceId, "nobody-online"));
        await plugin.SendAsync(new SendFrame(device.DeviceId, "no-push", Notify: true));
        await plugin.BarrierAsync();
        await plugin.DisposeAsync();

        await using var phone = await app.ConnectAsync(device.DeviceToken);
        Assert.False((await phone.ReceiveAsync<PluginStatusFrame>()).Online);
        await phone.SendAsync(new SendFrame(Payload: "plugin-offline"));
        await phone.BarrierAsync();

        // Only the two barrier frames.
        Assert.Equal(Counts(rejected: 2), Take(app));
    }

    [Fact]
    public async Task AcceptedTell_IsCounted()
    {
        using var app = new RelayApp();
        var (a, b) = await FriendsAsync(app);
        await using var pluginA = await app.ConnectAsync(a.InstallToken);
        Take(app);

        await pluginA.SendAsync(new TellSendFrame("t1", b.InstallId, [new TellCopy(false, TellTargets.Plugin, "env")]));
        Assert.True((await pluginA.ReceiveAsync<TellResultFrame>()).Ok);

        Assert.Equal(Counts(tells: 1), Take(app));
    }

    [Fact]
    public async Task RefusedTell_IsRejected()
    {
        using var app = new RelayApp();
        var (a, b) = await FriendsAsync(app);
        await using var pluginA = await app.ConnectAsync(a.InstallToken);
        Take(app);

        await pluginA.SendAsync(new TellSendFrame("t1", b.InstallId, [new TellCopy(false, "not-in-bundle", "env")]));
        Assert.False((await pluginA.ReceiveAsync<TellResultFrame>()).Ok);

        Assert.Equal(Counts(rejected: 1), Take(app));
    }

    [Fact]
    public async Task BadFrames_AreRejected()
    {
        using var app = new RelayApp();
        var install = await app.RegisterInstallAsync();
        await using var plugin = await app.ConnectAsync(install.InstallToken);
        Take(app);

        await plugin.SendRawAsync("not json");
        Assert.Equal(RelayErrors.BadFrame, ((ErrorFrame)(await plugin.NextAsync())!).Code);
        await plugin.SendAsync(new SendFrame("nobody", "x"));
        Assert.Equal(RelayErrors.UnknownDevice, ((ErrorFrame)(await plugin.NextAsync())!).Code);

        Assert.Equal(Counts(rejected: 2), Take(app));
    }

    [Fact]
    public async Task RateLimitedFrames_AreRejected()
    {
        using var app = new RelayApp(new() { ["Relay:FramesPerSecond"] = "0.001", ["Relay:FrameBurst"] = "1" });
        var install = await app.RegisterInstallAsync();
        await using var plugin = await app.ConnectAsync(install.InstallToken);
        Take(app);

        await plugin.SendAsync(new SendFrame("nobody", "x"));
        await plugin.SendAsync(new SendFrame("nobody", "x"));
        await plugin.SendAsync(new TellSendFrame("t1", "someone", [new TellCopy(false, TellTargets.Plugin, "env")]));

        Assert.Equal(RelayErrors.UnknownDevice, ((ErrorFrame)(await plugin.NextAsync())!).Code);
        Assert.Equal(RelayErrors.RateLimited, ((ErrorFrame)(await plugin.NextAsync())!).Code);
        Assert.Equal(new TellResultFrame("t1", false, TellErrors.RateLimited), await plugin.NextAsync());
        Assert.Equal(Counts(rejected: 3), Take(app));
    }

    [Fact]
    public async Task OversizeFrame_IsRejected()
    {
        using var app = new RelayApp();
        var install = await app.RegisterInstallAsync();
        await using var plugin = await app.ConnectAsync(install.InstallToken);
        Take(app);

        await plugin.SendRawAsync(ProtocolJson.Serialize<RelayFrame>(new SendFrame("x", new string('a', Limits.MaxFrameBytes))));
        Assert.Contains(new ErrorFrame(RelayErrors.TooLarge), await plugin.ExpectClosedAsync());

        Assert.Equal(Counts(rejected: 1), Take(app));
    }

    [Fact]
    public async Task SuccessfulPush_IsCounted()
    {
        using var app = new RelayApp();
        var install = await app.RegisterInstallAsync();
        await using var plugin = await app.ConnectAsync(install.InstallToken);
        var device = await app.PairDeviceAsync(install, plugin);
        await SubscribePushAsync(app, device);
        Take(app);

        await plugin.SendAsync(new SendFrame(device.DeviceId, "cipher", Notify: true));

        Assert.Equal(Counts(frames: 1, pushes: 1), await TakeAfterPushAsync(app));
    }

    [Theory]
    [InlineData(PushResult.Failed)]
    [InlineData(PushResult.Gone)]
    public async Task UnsuccessfulPush_CountsAsAFailure(PushResult result)
    {
        using var app = new RelayApp();
        app.Push.Result = result;
        var install = await app.RegisterInstallAsync();
        await using var plugin = await app.ConnectAsync(install.InstallToken);
        var device = await app.PairDeviceAsync(install, plugin);
        await SubscribePushAsync(app, device);
        Take(app);

        await plugin.SendAsync(new SendFrame(device.DeviceId, "cipher", Notify: true));

        Assert.Equal(Counts(frames: 1, pushFailures: 1), await TakeAfterPushAsync(app));
    }

    [Fact]
    public async Task SkippedPush_CountsAsAFailure()
    {
        using var app = new RelayApp();
        var install = await app.RegisterInstallAsync();
        await using var plugin = await app.ConnectAsync(install.InstallToken);
        var device = await app.PairDeviceAsync(install, plugin);
        await SubscribePushAsync(app, device);
        Take(app);

        await plugin.SendAsync(new SendFrame(device.DeviceId, new string('a', RelaySocketHandler.MaxPushBodyBytes), Notify: true));

        Assert.Equal(Counts(frames: 1, pushFailures: 1), await TakeAfterPushAsync(app));
        Assert.Empty(app.Push.Calls);
    }
}
