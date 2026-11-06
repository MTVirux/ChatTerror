using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using ChatTerror.Protocol;

namespace ChatTerror.Server.Relay;

public sealed class Conn
{
    public const long MaxQueuedBytes = 1024 * 1024;
    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(5);

    private readonly WebSocket socket;
    private readonly Channel<byte[]> outbox = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource aborted = new();
    private readonly Lock closeLock = new();
    private (WebSocketCloseStatus Status, string Reason)? close;
    private long queuedBytes;

    public Conn(WebSocket socket)
    {
        this.socket = socket;
        Writer = Task.Run(WriteLoopAsync);
    }

    public string Role { get; set; } = "";

    public string Id { get; set; } = "";

    public string InstallId { get; set; } = "";

    // Features a plugin listed in its auth frame. Always empty for devices.
    public IReadOnlySet<string> Features { get; set; } = FrozenSet<string>.Empty;

    public bool IsAuthenticated => Role != "";

    public bool IsClosing => close != null;

    // Set when the install's active device count may have changed, so the plugin frame budget is recomputed.
    public volatile bool BudgetStale = true;

    public Task Writer { get; }

    // Cancelled when the socket is dead or the peer ignored our close for too long.
    public CancellationToken Aborted => aborted.Token;

    public static byte[] Encode(RelayFrame frame) => Encoding.UTF8.GetBytes(ProtocolJson.Serialize(frame));

    public void Send(RelayFrame frame) => SendEncoded(Encode(frame));

    public void SendEncoded(byte[] bytes)
    {
        if (Interlocked.Add(ref queuedBytes, bytes.Length) > MaxQueuedBytes)
        {
            Close(WebSocketCloseStatus.PolicyViolation, "Too slow");
            return;
        }
        if (!outbox.Writer.TryWrite(bytes))
            Interlocked.Add(ref queuedBytes, -bytes.Length);
    }

    // Queued frames are still delivered before the close frame.
    public void Close(WebSocketCloseStatus status, string reason)
    {
        lock (closeLock)
        {
            if (close != null)
                return;
            close = (status, reason);
        }
        outbox.Writer.TryComplete();
        aborted.CancelAfter(CloseGrace);
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var bytes in outbox.Reader.ReadAllAsync(aborted.Token))
            {
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, aborted.Token);
                Interlocked.Add(ref queuedBytes, -bytes.Length);
            }

            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(close!.Value.Status, close.Value.Reason, aborted.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            aborted.Cancel();
        }
    }
}

public sealed class ConnectionRegistry
{
    private readonly ConcurrentDictionary<string, Conn> plugins = new();
    private readonly ConcurrentDictionary<string, Conn> devices = new();

    public Conn? Plugin(string installId) => plugins.GetValueOrDefault(installId);

    public Conn? Device(string deviceId) => devices.GetValueOrDefault(deviceId);

    public IEnumerable<Conn> DevicesOf(string installId) => devices.Values.Where(conn => conn.InstallId == installId);

    public IEnumerable<string> ConnectedInstallIds => plugins.Keys;

    public IEnumerable<string> ConnectedDeviceIds => devices.Keys;

    public void Add(Conn conn)
    {
        Conn? replaced = null;
        MapFor(conn).AddOrUpdate(conn.Id, conn, (_, existing) =>
        {
            replaced = existing;
            return conn;
        });
        replaced?.Close(WebSocketCloseStatus.PolicyViolation, "Replaced by a newer connection");
    }

    // False when a newer connection already took this id.
    public bool Remove(Conn conn) => MapFor(conn).TryRemove(KeyValuePair.Create(conn.Id, conn));

    public void Revoke(string deviceId, string installId, bool notifyPlugin)
    {
        if (Device(deviceId) is { } device)
        {
            device.Send(new RevokedFrame());
            device.Close(WebSocketCloseStatus.NormalClosure, "Revoked");
        }
        if (Plugin(installId) is { } plugin)
        {
            plugin.BudgetStale = true;
            if (notifyPlugin)
                plugin.Send(new DeviceRevokedFrame(deviceId));
        }
    }

    private ConcurrentDictionary<string, Conn> MapFor(Conn conn) => conn.Role == RelayRoles.Plugin ? plugins : devices;
}
