using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FFXIVTv;

// Fallback tunnel through localhost.run, using the OpenSSH client that ships with Windows. No account and no
// download: ssh opens a reverse tunnel and the service answers with a public https address.
public sealed class SshTunnelHelper : ITunnel, IDisposable
{
    private Process? _process;
    private readonly Queue<string> _recent = new();

    public string  Name      => "localhost.run";
    public string  Status    { get; private set; } = string.Empty;
    public string? TunnelUrl { get; private set; }

    private static readonly Regex UrlRegex = new(@"https://([a-z0-9-]+(?:\.[a-z0-9-]+)*\.(?:lhr\.life|localhost\.run))", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string SshPath()
    {
        string sys = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        return File.Exists(sys) ? sys : "ssh";
    }

    private string Recent() { lock (_recent) return string.Join(" | ", _recent); }

    public Task StartAsync(int port, CancellationToken ct = default)
    {
        TunnelUrl = null;
        Status = "Starting localhost.run tunnel...";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = SshPath(),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var a in new[] { "-T", "-o", "StrictHostKeyChecking=accept-new", "-o", "BatchMode=yes", "-o", "ServerAliveInterval=30",
                                      "-o", "ExitOnForwardFailure=yes", "-R", $"80:127.0.0.1:{port}", "nokey@localhost.run" })
                psi.ArgumentList.Add(a);

            _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _process.OutputDataReceived += (_, e) => ParseLine(e.Data);
            _process.ErrorDataReceived  += (_, e) => ParseLine(e.Data);
            _process.Exited += (_, _) =>
            {
                if (TunnelUrl != null) { TunnelUrl = null; Status = "Tunnel closed"; }
                else if (Status.StartsWith("Starting")) Status = "localhost.run tunnel failed: " + (Recent().Length > 0 ? Recent() : "ssh exited");
            };
            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
            Plugin.Log.Info("[FFXIV-TV] ssh tunnel to localhost.run started, waiting for the address...");
        }
        catch (Exception ex)
        {
            Status = "Could not start ssh (is the Windows OpenSSH client installed?): " + ex.Message;
            Plugin.Log.Error("[FFXIV-TV] " + Status);
        }
        return Task.CompletedTask;
    }

    private void ParseLine(string? line)
    {
        if (line == null) return;
        if (TunnelUrl == null && line.Trim().Length > 0 && !line.Contains('\u001b'))
        {
            lock (_recent) { _recent.Enqueue(line.Length > 140 ? line[..140] : line); while (_recent.Count > 4) _recent.Dequeue(); }
            Plugin.Log.Debug($"[FFXIV-TV] localhost.run: {line}");
        }
        foreach (Match m in UrlRegex.Matches(line))
        {
            string host = m.Groups[1].Value.ToLowerInvariant();
            if (host is "admin.localhost.run" or "localhost.run" or "docs.localhost.run") continue;
            // The free service rotates the name now and then; keep the newest one so the invite shown stays current.
            if (TunnelUrl != null && TunnelUrl == "wss://" + host) return;
            TunnelUrl = "wss://" + host;
            Status = "Ready";
            Plugin.Log.Info($"[FFXIV-TV] Tunnel ready (localhost.run): {TunnelUrl}");
            return;
        }
    }

    public void SetFailed(string why) { Status = "localhost.run tunnel failed: " + (Recent().Length > 0 ? Recent() : why); Plugin.Log.Error("[FFXIV-TV] " + Status); }

    public void Dispose()
    {
        TunnelUrl = null; Status = string.Empty;
        try { if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true); } catch { }
        try { _process?.Dispose(); } catch { }
        _process = null;
    }
}
