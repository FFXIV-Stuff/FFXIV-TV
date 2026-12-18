using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FFXIVTv;

// Tunnel through ngrok. Needs a free ngrok account: the auth token goes in through the environment, not the command line.
public sealed class NgrokHelper : ITunnel
{
    private const string DownloadUrl = "https://bin.equinox.io/c/bNyj1mQVY4c/ngrok-v3-stable-windows-amd64.zip";

    private readonly string _pluginDir;
    private readonly string _token;
    private Process? _process;
    private readonly Queue<string> _recent = new();

    public string  Name      => "ngrok";
    public string  Status    { get; private set; } = string.Empty;
    public string? TunnelUrl { get; private set; }

    private string ExePath => Path.Combine(_pluginDir, "ngrok.exe");

    private static readonly Regex UrlRegex = new(@"url=https://([a-z0-9.-]+\.ngrok[a-z0-9.-]*)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ErrRegex = new(@"err=""?([^""]+)", RegexOptions.Compiled);

    // People often paste the whole "ngrok config add-authtoken XXXX" line, so only the last word is kept.
    public NgrokHelper(string pluginDir, string token)
    {
        _pluginDir = pluginDir;
        var words = token.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        _token = words.Length > 0 ? words[^1].Trim('"', '\'') : "";
    }

    private string Recent() { lock (_recent) return string.Join(" | ", _recent); }

    public async Task StartAsync(int port, CancellationToken ct = default)
    {
        TunnelUrl = null;
        if (!File.Exists(ExePath))
        {
            Status = "Downloading ngrok (~12 MB)...";
            Plugin.Log.Info("[FFXIV-TV] ngrok.exe not found, downloading");
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
                var bytes = await http.GetByteArrayAsync(DownloadUrl, ct);
                using var zip = new ZipArchive(new MemoryStream(bytes));
                var entry = zip.GetEntry("ngrok.exe") ?? throw new FileNotFoundException("ngrok.exe is not in the download");
                entry.ExtractToFile(ExePath, overwrite: true);
            }
            catch (Exception ex)
            {
                Status = "ngrok download failed: " + ex.Message;
                Plugin.Log.Error("[FFXIV-TV] " + Status);
                return;
            }
        }

        Status = "Starting ngrok tunnel...";
        Plugin.Log.Info($"[FFXIV-TV] ngrok token length: {_token.Length}");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ExePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var a in new[] { "http", $"127.0.0.1:{port}", "--log", "stdout", "--log-format", "logfmt" }) psi.ArgumentList.Add(a);
            psi.Environment["NGROK_AUTHTOKEN"] = _token;

            _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _process.OutputDataReceived += (_, e) => ParseLine(e.Data);
            _process.ErrorDataReceived  += (_, e) => ParseLine(e.Data);
            _process.Exited += (_, _) =>
            {
                if (TunnelUrl != null) { TunnelUrl = null; Status = "Tunnel closed"; }
                else Status = "ngrok stopped: " + (Recent().Length > 0 ? Recent() : "no output");
            };
            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
            Plugin.Log.Info($"[FFXIV-TV] ngrok started (PID {_process.Id}), waiting for the address...");
        }
        catch (Exception ex)
        {
            Status = "Could not start ngrok: " + ex.Message;
            Plugin.Log.Error("[FFXIV-TV] " + Status);
        }
    }

    private void ParseLine(string? line)
    {
        if (line == null || TunnelUrl != null) return;
        if (line.Trim().Length == 0) return;
        Plugin.Log.Debug($"[FFXIV-TV] ngrok: {line}");

        var u = UrlRegex.Match(line);
        if (u.Success)
        {
            TunnelUrl = "wss://" + u.Groups[1].Value.ToLowerInvariant();
            Status = "Ready";
            Plugin.Log.Info($"[FFXIV-TV] Tunnel ready (ngrok): {TunnelUrl}");
            return;
        }

        var e = ErrRegex.Match(line);
        string msg = e.Success ? e.Groups[1].Value : line;
        if (e.Success || line.Contains("ERR_NGROK", StringComparison.OrdinalIgnoreCase))
            lock (_recent) { _recent.Enqueue(msg.Length > 160 ? msg[..160] : msg); while (_recent.Count > 3) _recent.Dequeue(); }
    }

    public void Dispose()
    {
        TunnelUrl = null; Status = string.Empty;
        try { if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true); } catch { }
        try { _process?.Dispose(); } catch { }
        _process = null;
    }
}
