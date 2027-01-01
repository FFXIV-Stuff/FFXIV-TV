using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FFXIVTv;

// Loopback-only HTTP proxy for stream URLs that LibVLC cannot fetch itself (YouTube answers its own client
// with HTTP 403). VLC talks to http://127.0.0.1:port/s/{token}; the proxy fetches the real URL with
// HttpClient, using the headers yt-dlp resolved and the <=10 MB range chunks YouTube expects, and keeps the
// stream seekable by honouring VLC's Range requests. Only URLs registered via Register are served.
public sealed class StreamProxy : IDisposable
{
    private const long ChunkSize = 10L * 1024 * 1024;

    private sealed class Entry
    {
        public string Url = "";
        public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
        public long Total = -1;
        public HttpClient Http = null!;
        public string ContentType = "application/octet-stream";
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    public string LastError { get; private set; } = "";
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private int _port;

    private void EnsureStarted()
    {
        if (_listener != null) return;
        lock (this)
        {
            if (_listener != null) return;
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            _listener = l;
            _port = ((IPEndPoint)l.LocalEndpoint).Port;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _ = Task.Run(() => AcceptLoop(l, ct));
            Plugin.Log.Info($"[FFXIV-TV] StreamProxy listening on 127.0.0.1:{_port}");
        }
    }

    public string Register(string url, Dictionary<string, string>? headers)
    {
        EnsureStarted();
        LastError = "";
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var e = new Entry { Url = url, Http = StreamHttp.Create(url, Timeout.InfiniteTimeSpan) };
        if (headers != null) foreach (var kv in headers) e.Headers[kv.Key] = kv.Value;
        _entries[token] = e;
        return $"http://127.0.0.1:{_port}/s/{token}";
    }

    public void Clear()
    {
        foreach (var e in _entries.Values) { try { e.Http.Dispose(); } catch { } }
        _entries.Clear();
    }

    private async Task AcceptLoop(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var tcp = await l.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => Handle(tcp, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch { if (ct.IsCancellationRequested) break; }
        }
    }

    private async Task Handle(TcpClient tcp, CancellationToken ct)
    {
        try
        {
            tcp.NoDelay = true;
            using var _ = tcp;
            var stream = tcp.GetStream();

            var sb = new StringBuilder();
            var one = new byte[1];
            using (var hs = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                hs.CancelAfter(TimeSpan.FromSeconds(10));
                while (sb.Length < 8192)
                {
                    if (await stream.ReadAsync(one, hs.Token) == 0) return;
                    sb.Append((char)one[0]);
                    if (sb.Length >= 4 && sb[^4] == '\r' && sb[^3] == '\n' && sb[^2] == '\r' && sb[^1] == '\n') break;
                }
            }
            var lines = sb.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return;
            var rl = lines[0].Split(' ');
            if (rl.Length < 2 || (rl[0] != "GET" && rl[0] != "HEAD")) { await Status(stream, 405, "Method Not Allowed"); return; }
            string path = rl[1];
            if (!path.StartsWith("/s/") || !_entries.TryGetValue(path[3..].Split('?')[0], out var entry)) { await Status(stream, 404, "Not Found"); return; }

            long start = 0, end = -1;
            foreach (var h in lines.Skip1())
            {
                if (!h.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) continue;
                var v = h[6..].Trim();
                if (!v.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = v[6..].Split('-');
                if (parts.Length == 2)
                {
                    if (parts[0].Length > 0 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var a)) start = a;
                    if (parts[1].Length > 0 && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var b)) end = b;
                }
            }
            bool isHead = rl[0] == "HEAD";

            long firstEnd = end >= 0 ? Math.Min(end, start + ChunkSize - 1) : start + ChunkSize - 1;
            using var first = await Fetch(entry, start, firstEnd, ct);
            if (first == null || !(first.StatusCode == HttpStatusCode.PartialContent || first.StatusCode == HttpStatusCode.OK))
            {
                await Status(stream, 502, "Bad Gateway");
                return;
            }
            if (first.Content.Headers.ContentType != null) entry.ContentType = first.Content.Headers.ContentType.ToString();
            long total = entry.Total;
            var cr = first.Content.Headers.ContentRange;
            if (cr?.Length is long tl) { total = tl; entry.Total = tl; }
            else if (first.StatusCode == HttpStatusCode.OK && first.Content.Headers.ContentLength is long cl) { total = cl; entry.Total = cl; start = 0; }

            if (total >= 0 && start >= total) { await Status(stream, 416, "Range Not Satisfiable"); return; }
            long last = end >= 0 ? end : (total >= 0 ? total - 1 : -1);
            if (total >= 0 && last >= total) last = total - 1;

            var head = new StringBuilder();
            bool ranged = start > 0 || end >= 0 || lines.Any(l => l.StartsWith("Range:", StringComparison.OrdinalIgnoreCase));
            head.Append(ranged ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
            head.Append("Content-Type: ").Append(entry.ContentType).Append("\r\n");
            head.Append("Accept-Ranges: bytes\r\n");
            if (last >= 0)
            {
                head.Append("Content-Length: ").Append(last - start + 1).Append("\r\n");
                if (ranged && total >= 0) head.Append("Content-Range: bytes ").Append(start).Append('-').Append(last).Append('/').Append(total).Append("\r\n");
            }
            head.Append("Connection: close\r\n\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), ct);
            if (isHead) return;

            // Stream the body chunk by chunk. The next chunk is requested while the current one is still
            // being delivered, so there is no stall at each 10 MB boundary. A server that goes quiet
            // mid-chunk is re-asked for the rest from the exact byte, so playback heals instead of freezing.
            long pos = start;
            var cur = first;
            var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(256 * 1024);
            Task<HttpResponseMessage?>? prefetch = null;
            int stalls = 0;
            try
            {
                while (true)
                {
                    long nextFrom = pos + (cur.Content.Headers.ContentLength ?? ChunkSize);
                    bool more = !(last >= 0 && nextFrom > last) && !(total >= 0 && nextFrom >= total);
                    if (more)
                    {
                        long ce0 = last >= 0 ? Math.Min(last, nextFrom + ChunkSize - 1) : nextFrom + ChunkSize - 1;
                        prefetch = Fetch(entry, nextFrom, ce0, ct);
                    }

                    bool chunkDone = false;
                    while (!chunkDone)
                    {
                        try
                        {
                            using var body = await cur.Content.ReadAsStreamAsync(ct);
                            while (true)
                            {
                                int n = await ReadUpstream(body, buf, ct);
                                if (n <= 0) break;
                                if (last >= 0 && pos + n > last + 1) n = (int)(last + 1 - pos);
                                await stream.WriteAsync(buf.AsMemory(0, n), ct);
                                pos += n;
                                if (last >= 0 && pos > last) break;
                            }
                            chunkDone = true;
                        }
                        catch (UpstreamStall) when (stalls < 4 && !ct.IsCancellationRequested)
                        {
                            stalls++;
                            Plugin.Log.Warning($"[FFXIV-TV] StreamProxy: the video server stopped sending at byte {pos}, asking again ({stalls}/4)");
                            if (cur != first) cur.Dispose();
                            if (prefetch != null) { try { (await prefetch)?.Dispose(); } catch { } prefetch = null; }
                            long ceR = last >= 0 ? Math.Min(last, pos + ChunkSize - 1) : pos + ChunkSize - 1;
                            var again = await Fetch(entry, pos, ceR, ct);
                            if (again == null) { LastError = "the video server stopped responding"; return; }
                            cur = again;
                            nextFrom = pos + (cur.Content.Headers.ContentLength ?? ChunkSize);
                            more = !(last >= 0 && nextFrom > last) && !(total >= 0 && nextFrom >= total);
                            if (more)
                            {
                                long ce1 = last >= 0 ? Math.Min(last, nextFrom + ChunkSize - 1) : nextFrom + ChunkSize - 1;
                                prefetch = Fetch(entry, nextFrom, ce1, ct);
                            }
                        }
                    }
                    if (cur != first) cur.Dispose();
                    if (last >= 0 && pos > last) break;
                    if (last < 0 && total >= 0 && pos >= total) break;
                    stalls = 0;

                    HttpResponseMessage? next;
                    if (prefetch != null && pos == nextFrom) { next = await prefetch; prefetch = null; }
                    else
                    {
                        if (prefetch != null) { (await prefetch)?.Dispose(); prefetch = null; }
                        long ce = last >= 0 ? Math.Min(last, pos + ChunkSize - 1) : pos + ChunkSize - 1;
                        next = await Fetch(entry, pos, ce, ct);
                    }
                    if (next == null || (next.StatusCode != HttpStatusCode.PartialContent && next.StatusCode != HttpStatusCode.OK)) { next?.Dispose(); break; }
                    cur = next;
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buf);
                if (prefetch != null) { try { (await prefetch)?.Dispose(); } catch { } }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception ex) { Plugin.Log.Warning($"[FFXIV-TV] StreamProxy: {ex.GetType().Name}: {ex.Message}"); }
    }

    private sealed class UpstreamStall : Exception { }

    // A read from the video server that gives up after 20 s of silence, so a dead connection cannot freeze playback.
    private static async Task<int> ReadUpstream(Stream body, byte[] buf, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        try { return await body.ReadAsync(buf.AsMemory(), cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new UpstreamStall(); }
        catch (IOException) { throw new UpstreamStall(); }
        catch (HttpRequestException) { throw new UpstreamStall(); }
    }

    private async Task<HttpResponseMessage?> Fetch(Entry e, long from, long to, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, e.Url);
                foreach (var kv in e.Headers)
                    if (!kv.Key.Equals("Range", StringComparison.OrdinalIgnoreCase) && !kv.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                        req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                req.Headers.TryAddWithoutValidation("Range", $"bytes={from}-{to}");
                using var hdr = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hdr.CancelAfter(TimeSpan.FromSeconds(20));
                var resp = await e.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdr.Token);
                if (resp.StatusCode == HttpStatusCode.PartialContent || resp.StatusCode == HttpStatusCode.OK) return resp;
                Plugin.Log.Warning($"[FFXIV-TV] StreamProxy upstream HTTP {(int)resp.StatusCode} for bytes {from}-{to} (attempt {attempt}/3)");
                LastError = $"the video server answered HTTP {(int)resp.StatusCode}";
                resp.Dispose();
                if (resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.Gone) return null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { Plugin.Log.Warning($"[FFXIV-TV] StreamProxy upstream error: {ex.Message} (attempt {attempt}/3)"); LastError = "could not reach the video server (" + ex.Message + ")"; }
            await Task.Delay(300 * attempt, ct);
        }
        return null;
    }

    private static async Task Status(NetworkStream s, int code, string text)
    {
        try { await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {text}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")); } catch { }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        Clear();
    }
}

internal static class StreamProxyExt
{
    public static IEnumerable<string> Skip1(this string[] a) { for (int i = 1; i < a.Length; i++) yield return a[i]; }
}
