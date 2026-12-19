using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ChatTerror.Plugin.Logic;
using ChatTerror.Protocol;
using Dalamud.Plugin.Services;

namespace ChatTerror.Plugin.Services;

// Fingerprint is null when the request did not arrive during this plugin's active pairing session.
public sealed record PendingPair(string DeviceId, string DeviceName, string DevicePublicKey, string? Fingerprint)
{
    public bool Verified => Fingerprint != null;
}

// Only used from the framework thread; relay events are marshalled there.
// History saves and backlogs run in the background so a large history never stalls the game.
public sealed class DeviceHub : IDisposable
{
    private const int MaxPendingPairs = 10;
    private const long SeqSaveIntervalMs = 5_000;
    private const long HistorySaveIntervalMs = 60_000;
    private const int AwayQueueCapacity = 200;

    private readonly Configuration config;
    private readonly Action saveConfig;
    private readonly KeyStore keys;
    private readonly RelayClient relay;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly Func<string?> characterName;
    private readonly IdleClock idleClock;
    private readonly string historyPath;
    private readonly Dictionary<string, DeviceSession> sessions = new();
    private readonly List<PendingPair> pendingPairs = new();
    private readonly HashSet<string> onlineDevices = new();
    private readonly PairingGate pairingGate = new();
    private readonly HelloThrottle helloThrottle = new();
    // RunOnFrameworkThread does not keep order, and a device's messages must be opened in seq order.
    private readonly ConcurrentQueue<Action> relayEvents = new();
    private readonly SaveDebounce seqSave = new(SeqSaveIntervalMs);
    private readonly AwayQueue awayQueue = new(AwayQueueCapacity);
    private long savedHistoryVersion;
    private long lastHistorySaveAt;
    private Task historySave = Task.CompletedTask;
    private bool warnedHistoryUnsaved;
    private bool disposed;

    public DeviceHub(
        Configuration config,
        Action saveConfig,
        KeyStore keys,
        RelayClient relay,
        IFramework framework,
        IPluginLog log,
        Func<string?> characterName,
        IdleClock idleClock,
        string historyPath)
    {
        this.config = config;
        this.saveConfig = saveConfig;
        this.keys = keys;
        this.relay = relay;
        this.framework = framework;
        this.log = log;
        this.characterName = characterName;
        this.idleClock = idleClock;
        this.historyPath = historyPath;
        History = new MessageHistory(config.Settings.HistorySize, LoadHistory());
        savedHistoryVersion = History.Version;

        foreach (var device in config.Devices)
            AddSession(device);

        relay.FrameReceived += OnFrameReceived;
        relay.StateChanged += OnStateChanged;
        framework.Update += OnUpdate;
    }

    public event Action<SendRequest>? SendRequested;

    // Raised on the framework thread each time the relay connection is (re)established.
    public event Action? Connected;

    public event Action<PendingPair>? PairRequested;

    public event Action<RelayFrame>? TellFrameReceived;

    public event Action? FriendsChanged;

    public Func<IReadOnlyList<TellContact>> Contacts { get; set; } = () => [];
    public Func<string?> CharacterWorld { get; set; } = () => null;

    public MessageHistory History { get; }

    public IReadOnlyList<PendingPair> PendingPairs => pendingPairs;

    public IReadOnlySet<string> OnlineDevices => onlineDevices;

    public void Publish(ChatItem item, FilterResult filter)
    {
        item = DeviceSession.Fit(item);
        History.Add(item);
        foreach (var session in sessions.Values)
        {
            var online = onlineDevices.Contains(session.DeviceId);
            var notify = session.ShouldNotify(item, filter);
            if (notify && !online && TryQueueAwayCheck(session.Alerts.WaitSeconds, () => PushChat(session, item)))
                notify = false;

            // The relay drops a line for an offline phone unless it notifies. The phone gets it from the backlog once it connects.
            if (online || notify)
                SendTo(session, new ChatPayload(item), notify);
        }
    }

    public void Alert(AlertKind kind, string? duty)
    {
        if (!config.Enabled || sessions.Count == 0 || IsQuietHours())
            return;

        log.Verbose($"{kind} alert, the game has been idle for {IdleText(idleClock.IdleSeconds())} ({idleClock.TimersText()}).");
        var alert = new AlertPayload(kind, characterName() ?? "", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), duty);
        var raisedAt = Environment.TickCount64;
        foreach (var session in sessions.Values)
        {
            var wanted = kind == AlertKind.DutyPop ? session.Alerts.DutyPop : session.Alerts.PartyFull;
            if (wanted)
                NotifyWhenAway(AwayCheck.AlertWaitSetting(kind, session.Alerts.WaitSeconds), () => SendAlert(session, alert, raisedAt));
        }
    }

    // Phones got their own sealed copy and push, so relayed tells only go into history and the backlog.
    public void PublishRelayed(ChatItem item) => Publish(item, new FilterResult(true, false, false));

    public void SendResult(string deviceId, SendResultPayload result)
    {
        if (sessions.TryGetValue(deviceId, out var session))
            SendTo(session, result, false);
    }

    // Offline phones get the settings when they connect.
    public void BroadcastSettings()
    {
        foreach (var session in sessions.Values.Where(s => onlineDevices.Contains(s.DeviceId)))
            SendTo(session, BuildSettings(), false);
    }

    public void StartPairing(string secret, long expiresAt) => pairingGate.Start(secret, expiresAt);

    public void CancelPairing() => pairingGate.Cancel();

    public bool Approve(PendingPair pair)
    {
        if (!pair.Verified || !relay.Send(new PairDecisionFrame(pair.DeviceId, true)))
            return false;

        pendingPairs.Remove(pair);
        pairingGate.Forget(pair.DeviceId);
        var device = new PairedDevice
        {
            DeviceId = pair.DeviceId,
            Name = pair.DeviceName,
            PublicKey = pair.DevicePublicKey,
            PairedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        config.Devices.RemoveAll(d => d.DeviceId == device.DeviceId);
        config.Devices.Add(device);
        saveConfig();
        AddSession(device);
        return true;
    }

    public bool Reject(PendingPair pair)
    {
        if (!relay.Send(new PairDecisionFrame(pair.DeviceId, false)))
            return false;

        pendingPairs.Remove(pair);
        pairingGate.Forget(pair.DeviceId);
        return true;
    }

    public void RemoveDevice(string deviceId)
    {
        pendingPairs.RemoveAll(p => p.DeviceId == deviceId);
        pairingGate.Forget(deviceId);
        sessions.Remove(deviceId);
        helloThrottle.Forget(deviceId);
        onlineDevices.Remove(deviceId);
        if (config.Devices.RemoveAll(d => d.DeviceId == deviceId) > 0)
            saveConfig();
    }

    public void ClearDevices()
    {
        sessions.Clear();
        awayQueue.Clear();
        helloThrottle.Clear();
        pendingPairs.Clear();
        pairingGate.Clear();
        onlineDevices.Clear();
        config.Devices.Clear();
        saveConfig();
    }

    public void ClearHistory()
    {
        History.Clear();
        historySave = historySave.ContinueWith(_ => SaveHistory(), TaskScheduler.Default);
    }

    public void Dispose()
    {
        disposed = true;
        relay.FrameReceived -= OnFrameReceived;
        relay.StateChanged -= OnStateChanged;
        framework.Update -= OnUpdate;
        awayQueue.Clear();
        if (seqSave.Dirty)
            saveConfig();
        try
        {
            historySave.Wait();
        }
        catch (AggregateException)
        {
        }
        SaveHistory();
    }

    private void OnStateChanged(RelayState state) =>
        relayEvents.Enqueue(() =>
        {
            if (state == RelayState.Connected)
            {
                Connected?.Invoke();
                return;
            }

            onlineDevices.Clear();
            pendingPairs.Clear();
        });

    private void OnFrameReceived(RelayFrame frame) =>
        relayEvents.Enqueue(() =>
        {
            try
            {
                Handle(frame);
            }
            catch (Exception ex)
            {
                log.Error(ex, $"Failed to handle a {frame.GetType().Name} from the relay.");
            }
        });

    private void OnUpdate(IFramework _)
    {
        while (!disposed && relayEvents.TryDequeue(out var relayEvent))
            relayEvent();

        SaveSeqIfDue();
        var now = Environment.TickCount64;
        foreach (var (deviceId, sinceTs) in helloThrottle.TakeDue(now))
        {
            if (sessions.TryGetValue(deviceId, out var session))
                ServeHello(session, sinceTs);
        }

        RunDueAwayChecks(now);

        if (now - lastHistorySaveAt < HistorySaveIntervalMs || !historySave.IsCompleted)
            return;
        lastHistorySaveAt = now;
        historySave = Task.Run(SaveHistory);
    }

    private void RunDueAwayChecks(long now)
    {
        var due = awayQueue.TakeDue(now);
        if (due.Count == 0 || !config.Enabled)
            return;

        var idle = idleClock.IdleSeconds();
        log.Verbose($"{due.Count} waiting notifications are due, the game has been idle for {IdleText(idle)} ({idleClock.TimersText()}).");
        foreach (var (startedAt, notify) in due)
        {
            if (!AwayCheck.StillAway(idle, now - startedAt))
                continue;
            try
            {
                notify();
            }
            catch (Exception ex)
            {
                log.Error(ex, "Failed to send a waiting notification.");
            }
        }
    }

    private static string IdleText(float? idle) => idle is { } seconds ? $"{seconds:0.0} s" : "an unknown time";

    private List<ChatItem> LoadHistory()
    {
        try
        {
            if (HistoryFile.Load(historyPath) is { } items)
                return items;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        log.Warning("The saved chat history could not be read and was discarded.");
        return [];
    }

    private void SaveHistory()
    {
        var version = History.Version;
        if (version == savedHistoryVersion)
            return;
        savedHistoryVersion = version;
        try
        {
            if (!HistoryFile.Save(historyPath, History.Since(long.MinValue)) && !warnedHistoryUnsaved)
            {
                warnedHistoryUnsaved = true;
                log.Warning("Chat history was not saved: Windows data protection is unavailable.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warning(ex, "Failed to save the chat history.");
        }
    }

    private void SaveSeqIfDue()
    {
        if (seqSave.TakeDue(Environment.TickCount64))
            saveConfig();
    }

    // Persisted so a reloaded plugin still rejects replays of messages it already acted on.
    private void RememberSeq(DeviceSession session)
    {
        var device = config.Devices.FirstOrDefault(d => d.DeviceId == session.DeviceId);
        if (device == null)
            return;
        device.LastSeenSeq = session.LastSeenSeq;
        seqSave.MarkDirty();
        SaveSeqIfDue();
    }

    private void Handle(RelayFrame frame)
    {
        if (disposed)
            return;

        switch (frame)
        {
            case MsgFrame msg:
                HandleMessage(msg);
                break;
            case PairRequestFrame request:
                HandlePairRequest(request);
                break;
            case DeviceRevokedFrame revoked:
                RemoveDevice(revoked.DeviceId);
                break;
            case DeviceOnlineFrame online:
                onlineDevices.Add(online.DeviceId);
                break;
            case DeviceOfflineFrame offline:
                onlineDevices.Remove(offline.DeviceId);
                break;
            case TellFrame tell:
                PushTellWhenAway(tell);
                TellFrameReceived?.Invoke(frame);
                break;
            case TellResultFrame:
                TellFrameReceived?.Invoke(frame);
                break;
            case FriendsChangedFrame:
                FriendsChanged?.Invoke();
                break;
            case ErrorFrame error:
                log.Warning($"Relay error: {error.Code}");
                break;
        }
    }

    private void HandleMessage(MsgFrame msg)
    {
        if (!sessions.TryGetValue(msg.From, out var session))
            return;

        var payload = session.Open(msg.Payload);
        if (payload == null)
        {
            log.Warning($"Dropped an undecryptable or replayed message from device {msg.From}.");
            return;
        }

        switch (payload)
        {
            case HelloPayload hello:
                if (helloThrottle.TryServe(session.DeviceId, hello.SinceTs, Environment.TickCount64))
                    ServeHello(session, hello.SinceTs);
                break;
            case SendChatPayload send when !config.Enabled:
                RememberSeq(session);
                SendTo(session, new SendResultPayload(send.RequestId, false, SendErrors.Disabled), false);
                break;
            case SendChatPayload send:
                RememberSeq(session);
                SendRequested?.Invoke(new SendRequest(session.DeviceId, send));
                break;
            case PrefsPayload prefs:
                RememberSeq(session);
                UpdatePrefs(session, prefs.MutedChannels, prefs.Channels ?? [], prefs.Alerts?.Clamped() ?? session.Alerts);
                break;
            case TellKeyPayload tellKey:
                RememberSeq(session);
                SetTellKey(session.DeviceId, tellKey.PublicKey);
                break;
        }
    }

    private void ServeHello(DeviceSession session, long sinceTs)
    {
        SendTo(session, BuildSettings(), false);
        Task.Run(() =>
        {
            foreach (var chunk in DeviceSession.Backlog(History.Since(sinceTs)))
                SendTo(session, chunk, false);
        });
    }

    private void HandlePairRequest(PairRequestFrame request)
    {
        if (pendingPairs.Any(p => p.DeviceId == request.DeviceId))
            return;

        if (pendingPairs.Count >= MaxPendingPairs)
        {
            log.Warning($"Rejecting pair request from {request.DeviceName}: too many pending requests.");
            relay.Send(new PairDecisionFrame(request.DeviceId, false));
            return;
        }

        byte[] devicePublic;
        try
        {
            devicePublic = Base64Url.Decode(request.DevicePublicKey);
            P256.ImportPublicRaw(devicePublic).Dispose();
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException)
        {
            log.Warning($"Rejecting pair request with an invalid key from {request.DeviceName}.");
            relay.Send(new PairDecisionFrame(request.DeviceId, false));
            return;
        }

        var secret = pairingGate.Bind(request.DeviceId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var fingerprint = secret == null ? null : Fingerprint.Compute(secret, keys.PublicRaw, devicePublic);
        var pair = new PendingPair(request.DeviceId, request.DeviceName, request.DevicePublicKey, fingerprint);
        pendingPairs.Add(pair);
        PairRequested?.Invoke(pair);
    }

    private void SetTellKey(string deviceId, string publicKey)
    {
        var device = config.Devices.FirstOrDefault(d => d.DeviceId == deviceId);
        if (device == null || device.TellKey == publicKey)
            return;
        try
        {
            P256.ImportPublicRaw(Base64Url.Decode(publicKey)).Dispose();
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException)
        {
            log.Warning($"Ignoring an invalid tell key from {device.Name}.");
            return;
        }
        device.TellKey = publicKey;
        saveConfig();
    }

    private void UpdatePrefs(DeviceSession session, IReadOnlyList<ChatChannel> muted, IReadOnlyList<ChannelPref> overrides, AlertPrefs alerts)
    {
        session.Muted.Clear();
        session.Muted.UnionWith(muted);
        session.Overrides.Clear();
        session.Overrides.AddRange(overrides);
        session.Alerts = alerts;

        // Phones resend their prefs on every connect, usually unchanged.
        var device = config.Devices.FirstOrDefault(d => d.DeviceId == session.DeviceId);
        var distinctMuted = muted.Distinct().ToList();
        if (device == null
            || (device.MutedChannels.SequenceEqual(distinctMuted) && device.ChannelOverrides.SequenceEqual(overrides) && device.Alerts == alerts))
            return;
        device.MutedChannels = distinctMuted;
        device.ChannelOverrides = overrides.ToList();
        device.Alerts = alerts;
        saveConfig();
    }

    // The relay lists the friend-tell pushes it left to this plugin, and still applies its push rules to each request.
    private void PushTellWhenAway(TellFrame tell)
    {
        foreach (var deviceId in tell.DeferredPush ?? [])
        {
            if (sessions.TryGetValue(deviceId, out var session))
                NotifyWhenAway(session.Alerts.WaitSeconds, () => PushTell(session, tell.Id));
        }
    }

    // True when notify waits in the queue, false when it should run now.
    private bool TryQueueAwayCheck(int waitSetting, Action notify)
    {
        var wait = AwayCheck.WaitSeconds(waitSetting, idleClock.IdleSeconds());
        var now = Environment.TickCount64;
        return wait > 0 && awayQueue.TryAdd(now, now + wait * 1000L, notify);
    }

    private void NotifyWhenAway(int waitSetting, Action notify)
    {
        if (!TryQueueAwayCheck(waitSetting, notify))
            notify();
    }

    // Quiet hours may have started during the wait.
    private void PushChat(DeviceSession session, ChatItem item)
    {
        if (StillOffline(session) && !IsQuietHours())
            SendTo(session, new ChatPayload(item), true);
    }

    private void PushTell(DeviceSession session, string tellId)
    {
        if (StillOffline(session))
            relay.Send(new TellPushFrame(tellId, session.DeviceId));
    }

    // Alerts go out even to a connected phone, which shows the notification itself.
    private void SendAlert(DeviceSession session, AlertPayload alert, long raisedAt)
    {
        if (IsCurrent(session) && !IsQuietHours())
            SendTo(session, alert, true, AwayCheck.AlertTtlSeconds(alert.Kind, Environment.TickCount64 - raisedAt));
    }

    private bool IsQuietHours() => QuietHours.IsQuiet(config.Settings, TimeOnly.FromDateTime(DateTime.Now));

    private bool StillOffline(DeviceSession session) => IsCurrent(session) && !onlineDevices.Contains(session.DeviceId);

    // A queued notification can outlive its device being removed or paired again.
    private bool IsCurrent(DeviceSession session) => sessions.TryGetValue(session.DeviceId, out var current) && current == session;

    private void AddSession(PairedDevice device)
    {
        try
        {
            var devicePublic = Base64Url.Decode(device.PublicKey);
            var key = E2eCrypto.DeriveKey(keys.Key, devicePublic, keys.PublicRaw, devicePublic);
            sessions[device.DeviceId] = new DeviceSession(device.DeviceId, key, device.MutedChannels, device.LastSeenSeq, device.ChannelOverrides, device.Alerts);
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException)
        {
            log.Error($"Skipping device {device.Name}: invalid public key.");
        }
    }

    private SettingsPayload BuildSettings()
    {
        var settings = config.Settings;
        var order = settings.OrderedChannels();
        return new SettingsPayload(
            Character: characterName(),
            RelayChannels: order.Where(c => settings.Channels.TryGetValue(c, out var s) && s.Relay).ToList(),
            SendChannels: order.Where(c => SendValidator.CanSend(c) && settings.Channels.TryGetValue(c, out var s) && s.Send).ToList(),
            MaxLength: Math.Min(config.Settings.MaxLengthBytes, Limits.MaxTextBytes),
            Contacts: Contacts(),
            CharacterWorld: CharacterWorld(),
            SupportsAlerts: true);
    }

    // Devices drop anything that arrives out of seq order, so sealing and queueing can't interleave with a backlog.
    private void SendTo(DeviceSession session, Payload payload, bool notify, int? ttl = null)
    {
        lock (session)
            relay.Send(new SendFrame(To: session.DeviceId, Payload: session.Seal(payload), Notify: notify, Ttl: ttl));
    }
}
