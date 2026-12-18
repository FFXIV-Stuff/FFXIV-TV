using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FFXIVTv;

// In-plugin Watch-Together room server: the same JSON protocol as relay-server/rooms.js, so the
// host never needs Node or a VPS. Uses a plain TcpListener and a manual WebSocket upgrade (no
// urlacl / admin). Tries a UPnP port mapping and looks up the public IP so an invite code can be built.
public sealed class LocalRoomServer : IDisposable
{
    private const int MaxQueue = 100, MaxMembers = 50, MaxUrl = 2048, MaxMessage = 64 * 1024;
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private sealed class Client
    {
        public string Id = Guid.NewGuid().ToString("N")[..8];
        public WebSocket Ws = null!;
        public Room? Room;
        public readonly SemaphoreSlim SendLock = new(1, 1);
        public double Tokens = 20; public long LastTicks = Environment.TickCount64;
    }

    private sealed class Room
    {
        public string Code = "";
        public string HostId = "";
        public readonly List<Client> Members = new();
        public string Url = ""; public bool IsPlaying; public double CurrentTime; public long UpdatedAt;
        public readonly List<string> Queue = new();
        public bool AllowGuestQueue = true;
        public JObject? Screen;
    }

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly object _lock = new();
    private readonly Dictionary<string, Room> _rooms = new();
    private readonly List<Client> _clients = new();

    private UPnPHelper.GatewayInfo? _gateway;
    private int _mappedPort = -1;

    public bool   IsRunning  => _listener != null;
    public int    Port       { get; private set; }
    public string LastError  { get; private set; } = "";
    public string PublicIp   { get; private set; } = "";
    public string LanIp      { get; private set; } = "";
    public string UPnPStatus { get; private set; } = "";
    public int    ClientCount { get { lock (_lock) return _clients.Count; } }


    // When set (VPN mode) the invite code uses this address instead of the public/LAN IP.
    public string CustomIp { get; set; } = "";
    private ITunnel? _tunnel;
    public string? TunnelUrl => _tunnel?.TunnelUrl;
    public string  TunnelStatus => _tunnel?.Status ?? "";
    public string  TunnelProvider => _tunnel?.Name ?? "";

    public bool StartWithTunnel(string pluginDir, int port, string ngrokToken = "")
    {
        if (!Start(port, useUpnp: false)) return false;
        UPnPStatus = "";
        var ct = _cts?.Token ?? CancellationToken.None;
        _ = Task.Run(() => RunTunnelAsync(pluginDir, port, ngrokToken, ct));
        return true;
    }

    // ngrok first when a token is set, then Cloudflare. Its quick-tunnel names sometimes never appear in DNS, so when the address does not resolve
    // within 30 s the tunnel switches to localhost.run over SSH.
    private async Task RunTunnelAsync(string pluginDir, int port, string ngrokToken, CancellationToken ct)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(ngrokToken))
            {
                var ng = new NgrokHelper(pluginDir, ngrokToken);
                _tunnel = ng;
                await ng.StartAsync(port, ct);
                for (int i = 0; i < 60 && ng.TunnelUrl == null && !ct.IsCancellationRequested; i++)
                {
                    if (ng.Status.StartsWith("ngrok stopped") || ng.Status.Contains("failed") || ng.Status.StartsWith("Could not")) break;
                    await Task.Delay(1000, ct);
                }
                if (ng.TunnelUrl != null || ct.IsCancellationRequested) return;
                Plugin.Log.Warning($"[FFXIV-TV] ngrok did not open a tunnel ({ng.Status}) - trying Cloudflare");
                ng.Dispose();
            }

            var cf = new CloudflaredHelper(pluginDir);
            _tunnel = cf;
            await cf.StartAsync(port, ct, watchdog: false);
            for (int i = 0; i < 30 && !ct.IsCancellationRequested; i++)
            {
                if (cf.TunnelUrl is { } url && await NameResolvesAsync(url)) return;
                await Task.Delay(1000, ct);
            }
            if (ct.IsCancellationRequested) return;
            Plugin.Log.Warning("[FFXIV-TV] Cloudflare tunnel address does not resolve - switching to localhost.run");
            cf.Dispose();
            var ssh = new SshTunnelHelper();
            _tunnel = ssh;
            await ssh.StartAsync(port, ct);
            for (int i = 0; i < 40 && ssh.TunnelUrl == null && !ct.IsCancellationRequested; i++) await Task.Delay(1000, ct);
            if (ssh.TunnelUrl == null && ssh.Status.StartsWith("Starting"))
                ssh.SetFailed("no tunnel address received");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Plugin.Log.Warning($"[FFXIV-TV] tunnel start failed: {ex.Message}"); }
    }

    private static async Task<bool> NameResolvesAsync(string wssUrl)
    {
        try { return (await Dns.GetHostAddressesAsync(new Uri(wssUrl.Replace("wss://", "https://")).Host)).Length > 0; }
        catch { return false; }
    }

    public bool Start(int port, bool useUpnp = true)
    {
        Stop();
        LastError = ""; UPnPStatus = useUpnp ? "Mapping..." : ""; PublicIp = ""; Port = port;
        try
        {
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Any, port);
            _listener.Start();
            var ct = _cts.Token;
            _ = Task.Run(() => AcceptLoop(_listener, ct));
            if (useUpnp) _ = Task.Run(() => SetupNetworkAsync(port, ct));
            Plugin.Log.Info($"[FFXIV-TV] LocalRoomServer listening on {port}");
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message; _listener = null;
            Plugin.Log.Error($"[FFXIV-TV] LocalRoomServer failed to start: {ex.Message}");
            return false;
        }
    }

    public void Stop()
    {
        _tunnel?.Dispose(); _tunnel = null;
        _cts?.Cancel(); _cts = null;
        try { _listener?.Stop(); } catch { }
        _listener = null;
        lock (_lock)
        {
            foreach (var c in _clients) try { c.Ws.Abort(); } catch { }
            _clients.Clear(); _rooms.Clear();
        }
        if (_gateway != null && _mappedPort >= 0)
        {
            var gw = _gateway; var p = _mappedPort;
            _ = Task.Run(async () => { try { await UPnPHelper.DeletePortMappingAsync(gw, p); } catch { } });
        }
        _gateway = null; _mappedPort = -1;
        UPnPStatus = ""; PublicIp = "";
    }

    public void Dispose() => Stop();

    private async Task SetupNetworkAsync(int port, CancellationToken ct)
    {
        try
        {
            LanIp = UPnPHelper.GetLocalIp() ?? "";
            var ipTask = UPnPHelper.GetPublicIpAsync(ct);
            var gwTask = UPnPHelper.DiscoverAsync(ct);
            await Task.WhenAll(ipTask, gwTask);
            if (ipTask.Result != null) PublicIp = ipTask.Result;
            var gw = gwTask.Result;
            if (gw == null) { UPnPStatus = "No UPnP router found - forward the port manually"; return; }
            if (LanIp.Length == 0) { UPnPStatus = "Could not determine local IP"; return; }
            if (await UPnPHelper.AddPortMappingAsync(gw, port, port, LanIp, ct))
            {
                _gateway = gw; _mappedPort = port;
                UPnPStatus = $"UPnP: port {port} opened";
            }
            else UPnPStatus = "UPnP mapping failed - forward the port manually";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { UPnPStatus = "UPnP error"; Plugin.Log.Warning($"[FFXIV-TV] LocalRoomServer UPnP: {ex.Message}"); }
    }

    // Invite codes
    // 10 chars encode IPv4 + port (48 bits); optionally followed by the 5-char room code: XXXXX-XXXXX-RRRRR.

    public static string EncodeAddress(string ipv4, int port)
    {
        if (!IPAddress.TryParse(ipv4, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return "";
        var b = ip.GetAddressBytes();
        ulong v = ((ulong)b[0] << 40) | ((ulong)b[1] << 32) | ((ulong)b[2] << 24) | ((ulong)b[3] << 16) | (ushort)port;
        var sb = new StringBuilder();
        for (int i = 9; i >= 0; i--) sb.Append(CodeAlphabet[(int)((v >> (i * 5)) & 31)]);
        return sb.ToString();
    }

    // Cloudflare addresses are shortened to their first part; other providers keep the full host name.
    public static string FormatTunnelInvite(string tunnelUrl, string roomCode)
    {
        var host = new Uri(tunnelUrl.Replace("wss://", "https://")).Host;
        const string suffix = ".trycloudflare.com";
        return host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? host[..^suffix.Length] + "/" + roomCode : host + "/" + roomCode;
    }

    public static bool TryDecodeTunnelInvite(string invite, out string wssUrl, out string roomCode)
    {
        wssUrl = ""; roomCode = "";
        var parts = (invite ?? "").Trim().ToLowerInvariant().Split('/');
        if (parts.Length != 2 || parts[0].Length is < 3 or > 80 || parts[1].Length != 5) return false;
        if (!parts[0].All(ch => (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-' || ch == '.')) return false;
        // A dot means a full host name (localhost.run); otherwise it is a trycloudflare.com name.
        wssUrl = parts[0].Contains('.') ? $"wss://{parts[0]}" : $"wss://{parts[0]}.trycloudflare.com";
        roomCode = parts[1].ToUpperInvariant();
        return true;
    }

    public static bool TryDecodeInvite(string invite, out string host, out int port, out string roomCode)
    {
        host = ""; port = 0; roomCode = "";
        var s = new string((invite ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        if (s.Length != 15) return false;
        ulong v = 0;
        for (int i = 0; i < 10; i++)
        {
            int idx = CodeAlphabet.IndexOf(s[i]);
            if (idx < 0) return false;
            v = (v << 5) | (uint)idx;
        }
        if ((v >> 48) != 0) return false;
        host = $"{(v >> 40) & 255}.{(v >> 32) & 255}.{(v >> 24) & 255}.{(v >> 16) & 255}";
        port = (int)(v & 0xFFFF);
        roomCode = s.Substring(10, 5);
        return port > 0;
    }

    public static string FormatInvite(string address10, string roomCode5) =>
        $"{address10[..5]}-{address10[5..]}-{roomCode5}";


    private async Task AcceptLoop(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var tcp = await listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleTcp(tcp, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception) when (!ct.IsCancellationRequested) { await Task.Delay(100, ct); }
            catch { break; }
        }
    }

    private async Task HandleTcp(TcpClient tcp, CancellationToken ct)
    {
        Client? client = null;
        try
        {
            tcp.NoDelay = true;
            var stream = tcp.GetStream();
            using var hs = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hs.CancelAfter(TimeSpan.FromSeconds(8));
            string? key = await ReadWsKey(stream, hs.Token);
            if (key == null) { tcp.Dispose(); return; }

            string accept = Convert.ToBase64String(SHA1.HashData(Encoding.UTF8.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.UTF8.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n"), ct);
            var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(20));

            client = new Client { Ws = ws };
            lock (_lock) _clients.Add(client);
            await ReceiveLoop(client, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Plugin.Log.Warning($"[FFXIV-TV] LocalRoomServer client: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (client != null) Remove(client);
            try { tcp.Dispose(); } catch { }
        }
    }

    private static async Task<string?> ReadWsKey(NetworkStream stream, CancellationToken ct)
    {
        var sb = new StringBuilder(512);
        var one = new byte[1];
        while (sb.Length < 8192)
        {
            if (await stream.ReadAsync(one, ct) == 0) return null;
            sb.Append((char)one[0]);
            if (sb.Length >= 4 && sb[^4] == '\r' && sb[^3] == '\n' && sb[^2] == '\r' && sb[^1] == '\n') break;
        }
        foreach (var line in sb.ToString().Split('\n'))
            if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                return line[(line.IndexOf(':') + 1)..].Trim();
        return null;
    }

    private async Task ReceiveLoop(Client c, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        using var ms = new System.IO.MemoryStream();
        while (c.Ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await c.Ws.ReceiveAsync(buf, ct);
                if (r.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buf, 0, r.Count);
                if (ms.Length > MaxMessage) return;
            } while (!r.EndOfMessage);

            long now = Environment.TickCount64;
            c.Tokens = Math.Min(20, c.Tokens + (now - c.LastTicks) / 1000.0 * 10);
            c.LastTicks = now;
            if (c.Tokens < 1) continue;
            c.Tokens -= 1;

            JObject? msg;
            try { msg = JObject.Parse(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length)); }
            catch { Reply(c, new { type = "error", message = "Invalid JSON" }); continue; }
            if (msg.Value<string>("type") is not { } type) continue;

            List<(Client, string)> outbox;
            lock (_lock) outbox = Dispatch(c, type, msg);
            foreach (var (to, json) in outbox) _ = SendAsync(to, json);
        }
    }

    private void Remove(Client c)
    {
        List<(Client, string)> outbox;
        lock (_lock)
        {
            _clients.Remove(c);
            outbox = RemoveMember(c);
        }
        foreach (var (to, json) in outbox) _ = SendAsync(to, json);
        try { c.Ws.Abort(); } catch { }
    }

    private async Task SendAsync(Client c, string json)
    {
        try
        {
            await c.SendLock.WaitAsync();
            try { if (c.Ws.State == WebSocketState.Open) await c.Ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None); }
            finally { c.SendLock.Release(); }
        }
        catch { /* client gone */ }
    }

    private void Reply(Client c, object obj) => _ = SendAsync(c, JsonConvert.SerializeObject(obj));


    private static bool ValidUrl(string? u) =>
        !string.IsNullOrEmpty(u) && u.Length <= MaxUrl
        && (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        && Uri.TryCreate(u, UriKind.Absolute, out _)
        && !u.Any(ch => ch == '"' || ch == '\'' || ch == '\\' || char.IsWhiteSpace(ch) || char.IsControl(ch));

    private static string Snapshot(Room r, string reason, Client to) => JsonConvert.SerializeObject(new
    {
        type = "sync_state", reason, code = r.Code, url = r.Url, isPlaying = r.IsPlaying, currentTime = r.CurrentTime,
        updatedAt = r.UpdatedAt, serverNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        queue = r.Queue, allowGuestQueue = r.AllowGuestQueue, hostId = r.HostId, members = r.Members.Count,
        role = to.Id == r.HostId ? "host" : "guest",
        screen = r.Screen,
    });

    private static List<(Client, string)> Broadcast(Room r, string reason) =>
        r.Members.Select(m => (m, Snapshot(r, reason, m))).ToList();

    private static string Err(string m) => JsonConvert.SerializeObject(new { type = "error", message = m });

    private string NewCode()
    {
        string code;
        do
        {
            var b = RandomNumberGenerator.GetBytes(5);
            code = new string(b.Select(x => CodeAlphabet[x % CodeAlphabet.Length]).ToArray());
        } while (_rooms.ContainsKey(code));
        return code;
    }

    private List<(Client, string)> RemoveMember(Client c)
    {
        var room = c.Room;
        var o = new List<(Client, string)>();
        if (room == null) return o;
        c.Room = null;
        room.Members.Remove(c);
        if (room.Members.Count == 0) { _rooms.Remove(room.Code); return o; }
        if (room.HostId == c.Id) { room.HostId = room.Members[0].Id; return Broadcast(room, "host_changed"); }
        return Broadcast(room, "member_left");
    }

    private List<(Client, string)> Dispatch(Client c, string type, JObject m)
    {
        var o = new List<(Client, string)>();
        var room = c.Room;
        bool isHost = room != null && room.HostId == c.Id;
        List<(Client, string)> Fail(string msg) { o.Add((c, Err(msg))); return o; }

        switch (type)
        {
            case "ping":
                o.Add((c, JsonConvert.SerializeObject(new { type = "pong", serverNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() })));
                return o;
            case "create_room":
            {
                if (room != null) RemoveMember(c);
                var r = new Room { Code = NewCode(), HostId = c.Id, UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                r.Members.Add(c); c.Room = r; _rooms[r.Code] = r;
                o.Add((c, JsonConvert.SerializeObject(new { type = "room_created", code = r.Code, clientId = c.Id, role = "host" })));
                o.Add((c, Snapshot(r, "created", c)));
                return o;
            }
            case "join_room":
            {
                string code = (m.Value<string>("code") ?? "").Trim().ToUpperInvariant();
                if (!_rooms.TryGetValue(code, out var r)) return Fail("Room not found");
                if (r.Members.Count >= MaxMembers) return Fail("Room is full");
                if (room != null) RemoveMember(c);
                r.Members.Add(c); c.Room = r;
                o.Add((c, JsonConvert.SerializeObject(new { type = "room_joined", code, clientId = c.Id, role = "guest" })));
                o.Add((c, Snapshot(r, "join", c)));
                foreach (var other in r.Members.Where(x => x != c)) o.Add((other, Snapshot(r, "member_joined", other)));
                return o;
            }
            case "leave_room":
                o.AddRange(RemoveMember(c));
                o.Add((c, JsonConvert.SerializeObject(new { type = "left_room" })));
                return o;
        }

        if (room == null) return Fail("Not in a room");
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        switch (type)
        {
            case "set_state":
            {
                if (!isHost) return Fail("Only the host can control playback");
                string? url = m.Value<string>("url");
                if (m["url"] != null)
                {
                    if (!string.IsNullOrEmpty(url) && !ValidUrl(url)) return Fail("Invalid URL");
                    room.Url = url ?? "";
                }
                if (m["isPlaying"]?.Type == JTokenType.Boolean) room.IsPlaying = m.Value<bool>("isPlaying");
                if (m["currentTime"] != null && double.TryParse(m["currentTime"]!.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var t) && double.IsFinite(t))
                    room.CurrentTime = Math.Max(0, t);
                room.UpdatedAt = now;
                return Broadcast(room, m["url"] != null ? "load" : "state");
            }
            case "heartbeat":
            {
                if (!isHost) return o;
                if (m["currentTime"] != null && double.TryParse(m["currentTime"]!.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var t) && double.IsFinite(t))
                    room.CurrentTime = Math.Max(0, t);
                if (m["isPlaying"]?.Type == JTokenType.Boolean) room.IsPlaying = m.Value<bool>("isPlaying");
                room.UpdatedAt = now;
                return Broadcast(room, "heartbeat");
            }
            case "queue_add":
            {
                if (!isHost && !room.AllowGuestQueue) return Fail("Guests cannot add to the queue");
                string? url = m.Value<string>("url");
                if (!ValidUrl(url)) return Fail("Invalid URL");
                if (room.Queue.Count >= MaxQueue) return Fail("Queue is full");
                if (room.Url.Length == 0)
                {
                    room.Url = url!; room.IsPlaying = true; room.CurrentTime = 0; room.UpdatedAt = now;
                    return Broadcast(room, "load");
                }
                room.Queue.Add(url!);
                return Broadcast(room, "queue");
            }
            case "queue_remove":
            {
                if (!isHost) return Fail("Only the host can remove queue items");
                int i = m.Value<int?>("index") ?? -1;
                if (i < 0 || i >= room.Queue.Count) return Fail("Bad queue index");
                room.Queue.RemoveAt(i);
                return Broadcast(room, "queue");
            }
            case "queue_skip":
            {
                if (!isHost) return Fail("Only the host can skip");
                if (room.Queue.Count == 0) { room.Url = ""; room.IsPlaying = false; room.CurrentTime = 0; }
                else { room.Url = room.Queue[0]; room.Queue.RemoveAt(0); room.IsPlaying = true; room.CurrentTime = 0; }
                room.UpdatedAt = now;
                return Broadcast(room, "load");
            }
            case "set_options":
            {
                if (!isHost) return Fail("Only the host can change options");
                if (m["allowGuestQueue"]?.Type == JTokenType.Boolean) room.AllowGuestQueue = m.Value<bool>("allowGuestQueue");
                return Broadcast(room, "options");
            }
            case "set_screen":
            {
                if (!isHost) return Fail("Only the host can move the screen");
                if (m["screen"] is not JObject s || s.Value<string>("loc") is not { Length: <= 120 } loc) return Fail("Invalid screen");
                static double N(JToken? v) => v != null && double.TryParse(v.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : 0;
                room.Screen = new JObject
                {
                    ["loc"] = loc, ["cx"] = N(s["cx"]), ["cy"] = N(s["cy"]), ["cz"] = N(s["cz"]),
                    ["yaw"] = N(s["yaw"]), ["pitch"] = N(s["pitch"]), ["roll"] = N(s["roll"]),
                    ["w"] = N(s["w"]), ["h"] = N(s["h"]), ["visible"] = s["visible"]?.Type != JTokenType.Boolean || s.Value<bool>("visible"),
                };
                return Broadcast(room, "screen");
            }
            default:
                return Fail($"Unknown message type: {type}");
        }
    }
}
