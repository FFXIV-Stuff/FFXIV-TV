using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace FFXIVTv;

public enum WatchRole { None, Host, Guest }

// The host's screen placement, shared so every guest in the same place sees it where the host put it.
public sealed record SharedScreen(string Loc, float Cx, float Cy, float Cz, float Yaw, float Pitch, float Roll, float W, float H, bool Visible);

// Watch Together client for the room protocol of relay-server/rooms.js.
// Socket I/O runs on background tasks; incoming messages are queued and applied in Update
// (framework thread) so the player and config are never touched from network threads.
public sealed class SyncManager : IDisposable
{
    public const double DriftThresholdSeconds = 3.0;
    public const double HeartbeatSeconds      = 4.0;
    private const double HostSeekDetectSeconds = 2.0;
    private const double CorrectionCooldownSeconds = 10.0;

    private readonly SyncCoordinator _sync;
    private readonly Configuration   _config;

    private CancellationTokenSource? _cts;
    private Channel<string>?         _outbound;
    private readonly ConcurrentQueue<JObject> _inbound = new();
    private volatile string _status = "Disconnected";
    private volatile bool   _connected;
    private string _lastRoomCode = string.Empty;   // for rejoin after reconnect (network thread + Update)

    public readonly LocalRoomServer LocalServer = new();
    private bool    _pendingCreate;
    private string? _pendingJoin;
    public bool HostingLocally => LocalServer.IsRunning;

    // Shareable code for a locally hosted room (address + room), empty until known.
    public string InviteCode
    {
        get
        {
            if (!HostingLocally || RoomCode.Length == 0) return "";
            if (LocalServer.TunnelUrl is { } t) return LocalRoomServer.FormatTunnelInvite(t, RoomCode);
            if (LocalServer.TunnelStatus.Length > 0) return "";
            string ip = LocalServer.CustomIp.Length > 0 ? LocalServer.CustomIp : LocalServer.PublicIp.Length > 0 ? LocalServer.PublicIp : LocalServer.LanIp;
            if (ip.Length == 0) return "";
            string addr = LocalRoomServer.EncodeAddress(ip, LocalServer.Port);
            return addr.Length == 0 ? "" : LocalRoomServer.FormatInvite(addr, RoomCode);
        }
    }
    public bool InviteIsLanOnly => HostingLocally && LocalServer.CustomIp.Length == 0 && LocalServer.PublicIp.Length == 0 && LocalServer.TunnelStatus.Length == 0;

    public string     Status          => _status;
    public bool       IsConnected     => _connected;
    public bool       Enabled         => _cts != null;
    public WatchRole  Role            { get; private set; } = WatchRole.None;
    public string     RoomCode        { get; private set; } = string.Empty;
    public int        Members         { get; private set; }
    public bool       AllowGuestQueue { get; private set; }
    public IReadOnlyList<string> Queue { get; private set; } = Array.Empty<string>();
    public string     LastError       { get; private set; } = string.Empty;

    private sealed class RoomState
    {
        public string Url = "";
        public bool   IsPlaying;
        public double ExpectedAtReceive;
        public long   ReceivedTicks;
    }
    private RoomState? _state;
    private string     _loadedUrl = "";
    private long       _loadedTicks;
    private long       _lastCorrectionTicks;
    private SharedScreen? _lastSentScreen;
    private long       _lastScreenSendTicks;
    private bool       _screenSyncUnsupported;
    public Func<string?>? LocationProvider { get; set; }
    public SharedScreen?  HostScreen { get; private set; }
    private double     _prevActual;
    private long       _prevActualTicks;
    private bool       _buffering;
    private float      _rate = 1f;

    private bool   _hostLastPlaying;
    private double _hostLastTime;
    private long   _hostLastSampleTicks;
    private long   _lastHeartbeatTicks;

    public SyncManager(SyncCoordinator sync, Configuration config)
    {
        _sync   = sync;
        _config = config;
        // Prevent the coordinator's local loop/playlist logic from fighting the room.
        _sync.EndOfMediaIntercept = OnEndOfMedia;
    }


    public void Connect(string? urlOverride = null)
    {
        Disconnect(full: false);
        string url = NormalizeUrl(urlOverride ?? _config.WatchServerUrl);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "ws" && uri.Scheme != "wss"))
        {
            _status = "Invalid server URL (use ws:// or wss://)";
            return;
        }
        _cts      = new CancellationTokenSource();
        _outbound = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        var cts = _cts; var outbound = _outbound;
        _ = Task.Run(() => ConnectLoop(uri, cts.Token, outbound));
    }

    public void HostLocal()
    {
        Disconnect(full: true);
        int port = Math.Clamp(_config.WatchHostPort, 1024, 65535);
        bool ok;
        switch (_config.WatchHostMode)
        {
            case 1: ok = LocalServer.Start(port, useUpnp: true); break;
            case 2:
                if (!System.Net.IPAddress.TryParse(_config.WatchVpnAddress.Trim(), out var ip)
                    || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                { LastError = "Enter your VPN IPv4 address first (e.g. 26.x.x.x from Radmin)."; return; }
                ok = LocalServer.Start(port, useUpnp: false);
                if (ok) { LocalServer.CustomIp = ip.ToString(); }
                break;
            default:
                ok = LocalServer.StartWithTunnel(Plugin.PluginInterface.AssemblyLocation.DirectoryName ?? ".", port, _config.NgrokAuthToken);
                break;
        }
        if (!ok) { _status = "Could not start server: " + LocalServer.LastError; return; }
        _pendingCreate = true;
        Connect($"ws://127.0.0.1:{port}");
    }

    public void JoinInvite(string invite)
    {
        if (string.IsNullOrWhiteSpace(invite)) { LastError = "Paste the invite code first."; return; }
        if (LocalRoomServer.TryDecodeTunnelInvite(invite, out var wss, out var troom))
        {
            Disconnect(full: true);
            LastError = "";
            _pendingJoin = troom;
            Connect(wss);
            return;
        }
        if (!LocalRoomServer.TryDecodeInvite(invite, out var host, out var port, out var room))
        {
            LastError = "Invalid invite code (expected something like quick-brown-fox/AB3CD).";
            return;
        }
        Disconnect(full: true);
        LastError = "";
        _pendingJoin = room;
        Connect($"ws://{host}:{port}");
    }

    public void Disconnect() => Disconnect(full: true);

    private void Disconnect(bool full)
    {
        if (full)
        {
            _pendingCreate = false; _pendingJoin = null;
            LocalServer.Stop();
        }
        _cts?.Cancel();
        _cts = null;
        _outbound?.Writer.TryComplete();
        _outbound = null;
        _connected = false;
        _status    = "Disconnected";
        ClearRoom();
        _lastRoomCode = string.Empty;
        _sync.WatchGuestMode = false;
    }

    public void CreateRoom() => Send(new { type = "create_room" });
    public void JoinRoom(string code) => Send(new { type = "join_room", code = code.Trim().ToUpperInvariant() });
    public void LeaveRoom()
    {
        if (HostingLocally) { Disconnect(full: true); return; }   // hosting: closing the room stops the server
        Send(new { type = "leave_room" });
        _lastRoomCode = string.Empty;
        ClearRoom();
        _sync.WatchGuestMode = false;
    }

    public void HostLoadUrl(string url)
    {
        if (Role != WatchRole.Host) return;
        LoadLocal(url);
        Send(new { type = "set_state", url, isPlaying = true, currentTime = 0.0 });
    }
    public void HostSetPlaying(bool playing)
    {
        if (Role != WatchRole.Host) return;
        if (playing && _sync.IsPaused) _sync.TogglePause();
        else if (!playing && _sync.IsPlaying) _sync.TogglePause();
        EmitHostState();
    }
    public void HostSeekSeconds(double seconds)
    {
        if (Role != WatchRole.Host) return;
        SeekLocalSeconds(seconds);
        _hostLastTime = seconds; _hostLastSampleTicks = Stopwatch.GetTimestamp();
        Send(new { type = "set_state", currentTime = seconds, isPlaying = _sync.IsPlaying });
    }
    public void HostSkip()      { if (Role == WatchRole.Host) Send(new { type = "queue_skip" }); }
    public void QueueAdd(string url) => Send(new { type = "queue_add", url });
    public void QueueRemove(int index) => Send(new { type = "queue_remove", index });
    public void SetAllowGuestQueue(bool allow) => Send(new { type = "set_options", allowGuestQueue = allow });


    public void Update()
    {
        while (_inbound.TryDequeue(out var msg)) Handle(msg);

        if (_connected)
        {
            if (_pendingCreate) { _pendingCreate = false; CreateRoom(); }
            if (_pendingJoin != null) { var c = _pendingJoin; _pendingJoin = null; JoinRoom(c); }
        }

        if (Role == WatchRole.Host) HostTick();
        else if (Role == WatchRole.Guest) GuestTick();
    }


    private void Handle(JObject m)
    {
        switch (m.Value<string>("type"))
        {
            case "room_created":
            case "room_joined":
                RoomCode      = m.Value<string>("code") ?? "";
                _lastRoomCode = RoomCode;
                LastError     = "";
                break;
            case "left_room":
                ClearRoom();
                break;
            case "error":
                LastError = m.Value<string>("message") ?? "Error";
                // A relay server that predates screen sharing rejects set_screen; that is not worth showing.
                if (LastError.Contains("set_screen")) { _screenSyncUnsupported = true; LastError = ""; break; }
                // A failed rejoin (room gone) must not loop forever.
                if (LastError == "Room not found") _lastRoomCode = string.Empty;
                break;
            case "sync_state":
                ApplySyncState(m);
                break;
        }
    }

    private void ApplySyncState(JObject m)
    {
        var newRole = (m.Value<string>("role") ?? "guest") == "host" ? WatchRole.Host : WatchRole.Guest;
        RoomCode        = m.Value<string>("code") ?? RoomCode;
        Members         = m.Value<int?>("members") ?? Members;
        AllowGuestQueue = m.Value<bool?>("allowGuestQueue") ?? false;
        var q = new List<string>();
        if (m["queue"] is JArray arr) foreach (var t in arr) q.Add(t.ToString());
        Queue = q;

        HostScreen = ParseScreen(m["screen"] as JObject);
        bool becameHost = newRole == WatchRole.Host && Role != WatchRole.Host;
        if (becameHost) _lastSentScreen = null;
        Role = newRole;
        _sync.WatchGuestMode = Role == WatchRole.Guest;

        long serverNow = m.Value<long?>("serverNow") ?? 0;
        long updatedAt = m.Value<long?>("updatedAt") ?? serverNow;
        bool playing   = m.Value<bool?>("isPlaying") ?? false;
        double cur     = m.Value<double?>("currentTime") ?? 0;
        double elapsed = playing ? Math.Max(0, (serverNow - updatedAt) / 1000.0) : 0;

        _state = new RoomState
        {
            Url               = m.Value<string>("url") ?? "",
            IsPlaying         = playing,
            ExpectedAtReceive = cur + elapsed,
            ReceivedTicks     = Stopwatch.GetTimestamp(),
        };

        if (becameHost)
        {
            // Promoted (or just created): adopt local state as the new baseline.
            _hostLastPlaying = _sync.IsPlaying; _hostLastTime = LocalSeconds();
            _hostLastSampleTicks = Stopwatch.GetTimestamp();
        }
    }


    private void GuestTick() => Reconcile(allowDriftSeek: true);

    // Host only reconciles when the room URL differs from what it has loaded (e.g. queue skip).
    private void Reconcile(bool allowDriftSeek)
    {
        var s = _state;
        if (s == null) return;

        if (string.IsNullOrEmpty(s.Url))
        {
            if (_loadedUrl.Length > 0) { _sync.Stop(); _loadedUrl = ""; }
            return;
        }

        if (!VideoPlayer.IsSafeUrl(s.Url))
        {
            LastError = "Room URL rejected (unsafe characters)";
            return;
        }

        if (s.Url != _loadedUrl)
        {
            LoadLocal(s.Url);
            return;
        }

        bool ready = _sync.IsPlaying || _sync.IsPaused;
        if (!ready) return;
        if (!allowDriftSeek) return;

        if (s.IsPlaying && _sync.IsPaused) _sync.TogglePause();
        else if (!s.IsPlaying && _sync.IsPlaying) _sync.TogglePause();

        long len = _sync.LengthMs;
        if (len <= 0) return;
        double expected = ExpectedNow(s);
        double actual   = LocalSeconds();

        // A player that has stopped advancing is buffering. Seeking it again only restarts the buffering,
        // which is what made guests jump around, so wait until the position moves again.
        long nowTicks = Stopwatch.GetTimestamp();
        double sinceSample = (nowTicks - _prevActualTicks) / (double)Stopwatch.Frequency;
        if (sinceSample >= 1.0)
        {
            _buffering = s.IsPlaying && Math.Abs(actual - _prevActual) < 0.2;
            _prevActual = actual;
            _prevActualTicks = nowTicks;
        }
        if (_buffering) { SetGuestRate(1f); return; }

        double cooldown = (Stopwatch.GetTimestamp() - _lastCorrectionTicks) / (double)Stopwatch.Frequency;
        double drift = actual - expected;
        if (Math.Abs(drift) > DriftThresholdSeconds && cooldown > CorrectionCooldownSeconds)
        {
            SeekLocalSeconds(Math.Min(expected, len / 1000.0 - 0.5));
            _lastCorrectionTicks = Stopwatch.GetTimestamp();
            SetGuestRate(1f);
        }
        else if (!s.IsPlaying) SetGuestRate(1f);
        else if (Math.Abs(drift) > 0.7) SetGuestRate(drift < 0 ? 1.05f : 0.95f);   // small drift: catch up by playing slightly faster or slower, no jump
        else if (Math.Abs(drift) < 0.25) SetGuestRate(1f);
    }

    private void SetGuestRate(float rate)
    {
        if (Math.Abs(_rate - rate) < 0.001f) return;
        _rate = rate;
        _sync.SetRate(rate);
    }

    private static double ExpectedNow(RoomState s)
    {
        if (!s.IsPlaying) return s.ExpectedAtReceive;
        return s.ExpectedAtReceive + (Stopwatch.GetTimestamp() - s.ReceivedTicks) / (double)Stopwatch.Frequency;
    }


    private static SharedScreen? ParseScreen(JObject? s)
    {
        if (s == null || s.Value<string>("loc") is not { Length: > 0 } loc) return null;
        float F(string k) => s.Value<float?>(k) ?? 0f;
        return new SharedScreen(loc, F("cx"), F("cy"), F("cz"), F("yaw"), F("pitch"), F("roll"), F("w"), F("h"), s.Value<bool?>("visible") ?? true);
    }

    private static bool SameScreen(SharedScreen a, SharedScreen b) =>
        a.Loc == b.Loc && a.Visible == b.Visible
        && MathF.Abs(a.Cx - b.Cx) < 0.005f && MathF.Abs(a.Cy - b.Cy) < 0.005f && MathF.Abs(a.Cz - b.Cz) < 0.005f
        && MathF.Abs(a.Yaw - b.Yaw) < 0.05f && MathF.Abs(a.Pitch - b.Pitch) < 0.05f && MathF.Abs(a.Roll - b.Roll) < 0.05f
        && MathF.Abs(a.W - b.W) < 0.005f && MathF.Abs(a.H - b.H) < 0.005f;

    // The host pushes its screen placement whenever it changes (at most 4 times a second).
    private void SendScreenIfChanged()
    {
        if (_screenSyncUnsupported || LocationProvider?.Invoke() is not { Length: > 0 } loc) return;
        long now = Stopwatch.GetTimestamp();
        if ((now - _lastScreenSendTicks) / (double)Stopwatch.Frequency < 0.25) return;

        var sc = _config.Screen;
        var cur = new SharedScreen(loc, sc.Center.X, sc.Center.Y, sc.Center.Z, sc.YawDegrees, sc.PitchDegrees, sc.RollDegrees, sc.Width, sc.Height, sc.Visible);
        if (_lastSentScreen != null && SameScreen(_lastSentScreen, cur)) return;

        Send(new { type = "set_screen", screen = new { loc = cur.Loc, cx = cur.Cx, cy = cur.Cy, cz = cur.Cz, yaw = cur.Yaw, pitch = cur.Pitch, roll = cur.Roll, w = cur.W, h = cur.H, visible = cur.Visible } });
        _lastSentScreen = cur;
        _lastScreenSendTicks = now;
    }

    private void HostTick()
    {
        SendScreenIfChanged();
        Reconcile(allowDriftSeek: false);

        long now = Stopwatch.GetTimestamp();
        bool playing = _sync.IsPlaying;
        double t = LocalSeconds();
        double dt = (now - _hostLastSampleTicks) / (double)Stopwatch.Frequency;

        // Skip change detection while the loaded media is still starting.
        bool ready = _sync.IsPlaying || _sync.IsPaused;
        if (ready && _loadedUrl.Length > 0 && _state?.Url == _loadedUrl)
        {
            double predicted = _hostLastPlaying ? _hostLastTime + dt : _hostLastTime;
            bool seeked = Math.Abs(t - predicted) > HostSeekDetectSeconds && now - _loadedTicks > Stopwatch.Frequency * 2;
            if (playing != _hostLastPlaying || seeked)
                EmitHostState();
            else if ((now - _lastHeartbeatTicks) / (double)Stopwatch.Frequency >= HeartbeatSeconds)
            {
                Send(new { type = "heartbeat", currentTime = t, isPlaying = playing });
                _lastHeartbeatTicks = now;
            }
        }
        _hostLastPlaying = playing; _hostLastTime = t; _hostLastSampleTicks = now;
    }

    private void EmitHostState()
    {
        double t = LocalSeconds();
        bool playing = _sync.IsPlaying;
        Send(new { type = "set_state", isPlaying = playing, currentTime = t });
        _hostLastPlaying = playing; _hostLastTime = t;
        _hostLastSampleTicks = _lastHeartbeatTicks = Stopwatch.GetTimestamp();
    }

    private bool OnEndOfMedia()
    {
        if (Role == WatchRole.Host)  { Send(new { type = "queue_skip" }); return true; }
        if (Role == WatchRole.Guest) return true;
        return false;
    }


    private void LoadLocal(string url)
    {
        _config.ActiveMode = ContentMode.UrlVideo;
        _config.VideoUrl   = url;
        _sync.Stop();            // VideoPlayer.Play() would just resume if currently paused
        _sync.Play(url);
        _loadedUrl           = url;
        _loadedTicks         = Stopwatch.GetTimestamp();
        SetGuestRate(1f);
        _lastCorrectionTicks = _loadedTicks;
    }

    private double LocalSeconds() => _sync.TimeMs < 0 ? 0 : _sync.TimeMs / 1000.0;

    private void SeekLocalSeconds(double seconds)
    {
        long len = _sync.LengthMs;
        if (len <= 0) return;
        _sync.Seek((float)Math.Clamp(seconds * 1000.0 / len, 0.0, 1.0));
    }

    private void ClearRoom()
    {
        Role = WatchRole.None; RoomCode = ""; Members = 0; AllowGuestQueue = false;
        Queue = Array.Empty<string>(); _state = null; HostScreen = null; _lastSentScreen = null; SetGuestRate(1f);
    }


    private void Send(object payload)
    {
        _outbound?.Writer.TryWrite(Newtonsoft.Json.JsonConvert.SerializeObject(payload));
    }

    private async Task ConnectLoop(Uri uri, CancellationToken ct, Channel<string> outbound)
    {
        int delayMs = 2000;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                _status = "Connecting...";
                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(uri, ct);
                _connected = true;
                _status    = "Connected";
                delayMs    = 2000;

                string rejoin = _lastRoomCode;
                if (!string.IsNullOrEmpty(rejoin))
                    await SendRaw(ws, Newtonsoft.Json.JsonConvert.SerializeObject(new { type = "join_room", code = rejoin }), ct);

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var send = SendLoop(ws, outbound, linked.Token);
                var recv = ReceiveLoop(ws, linked.Token);
                await Task.WhenAny(send, recv);
                linked.Cancel();
                try { await Task.WhenAll(send, recv); } catch { /* already handled */ }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _status = $"Failed: {ex.Message}";
                Plugin.Log.Warning($"[FFXIV-TV] SyncManager: {ex.Message}");
            }

            _connected = false;
            if (ct.IsCancellationRequested) break;
            _status = $"Reconnecting in {delayMs / 1000}s...";
            try { await Task.Delay(delayMs, ct); } catch (OperationCanceledException) { break; }
            delayMs = Math.Min(delayMs * 2, 30_000);
        }
        _connected = false;
    }

    private static Task SendRaw(ClientWebSocket ws, string text, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);

    private static async Task SendLoop(ClientWebSocket ws, Channel<string> outbound, CancellationToken ct)
    {
        try
        {
            await foreach (var text in outbound.Reader.ReadAllAsync(ct))
                if (ws.State == WebSocketState.Open) await SendRaw(ws, text, ct);
        }
        catch (OperationCanceledException) { }
    }

    private async Task ReceiveLoop(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        using var ms = new System.IO.MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buf, ct);
                if (r.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buf, 0, r.Count);
                if (ms.Length > 256 * 1024) return;
            } while (!r.EndOfMessage);

            try
            {
                if (JObject.Parse(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length)) is { } obj)
                    _inbound.Enqueue(obj);
            }
            catch (Exception ex) { Plugin.Log.Warning($"[FFXIV-TV] SyncManager parse error: {ex.Message}"); }
        }
    }

    private static string NormalizeUrl(string s)
    {
        s = (s ?? "").Trim();
        if (s.Length == 0) return "ws://localhost:8080";
        if (s.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("wss://", StringComparison.OrdinalIgnoreCase)) return s;
        return "ws://" + s;
    }

    public void Dispose()
    {
        LocalServer.Dispose();
        _cts?.Cancel();
        _cts = null;
        _outbound?.Writer.TryComplete();
        _sync.EndOfMediaIntercept = null;
        _sync.WatchGuestMode = false;
    }
}
