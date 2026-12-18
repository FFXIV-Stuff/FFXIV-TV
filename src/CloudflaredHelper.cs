using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FFXIVTv;

/// <summary>
/// Manages a cloudflared quick-tunnel subprocess.
/// When started, cloudflared creates an outbound HTTPS tunnel to a local port and
/// returns a public wss:// URL that anyone on the internet can connect to — no
/// port forwarding or firewall rules required on the host's machine.
///
/// The binary is downloaded once to the plugin directory (~30 MB) and reused.
/// Quick tunnels are free, require no Cloudflare account, and work immediately.
/// </summary>
public interface ITunnel : IDisposable
{
    string  Name { get; }
    string  Status { get; }
    string? TunnelUrl { get; }
}

public sealed class CloudflaredHelper : ITunnel, IDisposable
{
    private const string DownloadUrl =
        "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe";
    private const string ExeName = "cloudflared.exe";

    private readonly string _pluginDir;
    private Process?        _process;

    public string  Name      => "Cloudflare";
    public string  Status    { get; private set; } = string.Empty;
    public string? TunnelUrl { get; private set; }  // wss://xxx.trycloudflare.com
    public bool    IsReady   => TunnelUrl != null;
    public bool    IsRunning => _process is { HasExited: false };

    /// <summary>Fired (on background thread) when the tunnel URL becomes available.</summary>
    public event Action<string>? OnReady;

    private readonly System.Collections.Generic.Queue<string> _recent = new();
    private string LastOutput { get { lock (_recent) return string.Join(" | ", _recent); } }

    public string ExePath => Path.Combine(_pluginDir, ExeName);

    public CloudflaredHelper(string pluginDir) => _pluginDir = pluginDir;

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    public async Task StartAsync(int port, CancellationToken ct = default, bool watchdog = true)
    {
        TunnelUrl = null;

        if (!File.Exists(ExePath))
        {
            Status = "Downloading cloudflared (~30 MB)...";
            Plugin.Log.Info("[FFXIV-TV] cloudflared.exe not found — downloading");
            try
            {
                using var http = new HttpClient();
                http.Timeout   = TimeSpan.FromMinutes(3);
                var bytes      = await http.GetByteArrayAsync(DownloadUrl, ct);
                await File.WriteAllBytesAsync(ExePath, bytes, ct);
                Plugin.Log.Info($"[FFXIV-TV] cloudflared downloaded ({bytes.Length / 1024 / 1024} MB)");
            }
            catch (Exception ex)
            {
                Status = $"Download failed: {ex.Message}";
                Plugin.Log.Error($"[FFXIV-TV] cloudflared download failed: {ex.Message}");
                return;
            }
        }

        Status = "Starting tunnel...";
        StartProcess(port, null);
        if (!watchdog) return;

        // Watchdog: if no URL shows up, retry once over HTTP/2 (QUIC/UDP is blocked on some networks), then report why.
        _ = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < 25 && TunnelUrl == null; i++) await Task.Delay(1000, ct);
                if (TunnelUrl != null) return;
                Plugin.Log.Warning($"[FFXIV-TV] cloudflared gave no URL after 25 s ({LastOutput}) - retrying over HTTP/2");
                Status = "Retrying tunnel over HTTP/2...";
                KillProcess();
                StartProcess(port, "http2");
                for (int i = 0; i < 35 && TunnelUrl == null; i++) await Task.Delay(1000, ct);
                if (TunnelUrl == null)
                {
                    Status = "Tunnel did not open: " + (LastOutput.Length > 0 ? LastOutput : "no output from cloudflared (blocked by antivirus or firewall?)");
                    Plugin.Log.Error("[FFXIV-TV] " + Status);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Plugin.Log.Warning($"[FFXIV-TV] tunnel watchdog: {ex.Message}"); }
        }, ct);
    }

    private void KillProcess()
    {
        try { if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true); } catch { }
        try { _process?.Dispose(); } catch { }
        _process = null;
    }

    private void StartProcess(int port, string? protocol)
    {
        try
        {
            _process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName               = ExePath,
                    Arguments              = $"tunnel --url http://127.0.0.1:{port} --no-autoupdate" + (protocol != null ? $" --protocol {protocol}" : ""),
                    UseShellExecute        = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true,
                    CreateNoWindow         = true,
                },
                EnableRaisingEvents = true,
            };

            _process.OutputDataReceived += (_, e) => ParseLine(e.Data);
            _process.ErrorDataReceived  += (_, e) => ParseLine(e.Data);
            _process.Exited             += (_, _) =>
            {
                if (TunnelUrl != null)
                {
                    TunnelUrl = null;
                    Status    = "Tunnel closed";
                    Plugin.Log.Warning("[FFXIV-TV] cloudflared exited unexpectedly");
                }
            };

            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();

            Plugin.Log.Info($"[FFXIV-TV] cloudflared started (PID {_process.Id}), waiting for tunnel URL...");
        }
        catch (Exception ex)
        {
            Status = $"Failed to start: {ex.Message}";
            Plugin.Log.Error($"[FFXIV-TV] cloudflared start failed: {ex.Message}");
        }
    }

    public void Stop()
    {
        TunnelUrl = null;
        Status    = string.Empty;
        if (_process is { HasExited: false })
        {
            try { _process.Kill(entireProcessTree: true); }
            catch { }
            Plugin.Log.Info("[FFXIV-TV] cloudflared stopped");
        }
        _process?.Dispose();
        _process = null;
    }

    // ── URL parsing ───────────────────────────────────────────────────────────

    private static readonly Regex UrlRegex = new(
        @"https://[\w-]+\.trycloudflare\.com",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private void ParseLine(string? line)
    {
        if (line == null) return;
        if (TunnelUrl == null && line.Trim().Length > 0)
        {
            lock (_recent) { _recent.Enqueue(line.Length > 160 ? line[..160] : line); while (_recent.Count > 4) _recent.Dequeue(); }
            Plugin.Log.Debug($"[FFXIV-TV] cloudflared: {line}");
        }
        if (TunnelUrl != null) return;

        var match = UrlRegex.Match(line);
        if (!match.Success) return;

        // cloudflared gives https:// — convert to wss:// for our WebSocket client.
        TunnelUrl = match.Value.Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase);
        Status    = "Ready";
        Plugin.Log.Info($"[FFXIV-TV] Tunnel ready: {TunnelUrl}");
        OnReady?.Invoke(TunnelUrl);
    }

    public void Dispose() => Stop();
}
