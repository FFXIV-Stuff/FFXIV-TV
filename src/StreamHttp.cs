using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace FFXIVTv;

// HttpClient factory for googlevideo URLs. YouTube stream URLs are bound to the IP address (v4 or v6) that
// yt-dlp used; if .NET connects over the other family the server answers 403. So the client connects with the
// same family as the URL's "ip=" parameter.
internal static class StreamHttp
{
    public static AddressFamily FamilyFor(string url)
    {
        try
        {
            var q = new Uri(url).Query.TrimStart('?').Split('&');
            foreach (var kv in q)
                if (kv.StartsWith("ip=", StringComparison.OrdinalIgnoreCase))
                    return Uri.UnescapeDataString(kv[3..]).Contains(':') ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        }
        catch { }
        return AddressFamily.Unspecified;
    }

    public static HttpClient Create(string url, TimeSpan timeout)
    {
        var fam = FamilyFor(url);
        var h = new SocketsHttpHandler { AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.None };
        if (fam != AddressFamily.Unspecified)
        {
            h.ConnectCallback = async (ctx, ct) =>
            {
                var addrs = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, fam, ct);
                Exception? last = null;
                foreach (var a in addrs)
                {
                    var s = new Socket(a.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try { await s.ConnectAsync(new IPEndPoint(a, ctx.DnsEndPoint.Port), ct); return new NetworkStream(s, true); }
                    catch (Exception ex) { last = ex; s.Dispose(); }
                }
                throw last ?? new SocketException((int)SocketError.HostNotFound);
            };
        }
        return new HttpClient(h, true) { Timeout = timeout };
    }
}
