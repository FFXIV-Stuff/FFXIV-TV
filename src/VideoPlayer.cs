using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using LibVLCSharp.Shared;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace FFXIVTv;

/// <summary>
/// Decodes a local video file or network stream with LibVLC and provides decoded BGRA
/// frames as a D3D11 dynamic texture SRV for D3DRenderer to bind.
///
/// Threading model:
///   LibVLC decode thread → LockCallback provides pinned pixel buffer → UnlockCallback signals done
///                        → DisplayCallback marks _frameDirty = true
///   Render thread        → UploadFrame: if dirty and not being written, Map/memcpy/Unmap dynamic tex
///   Background tasks     → PlayFileAsync / PlayNetworkAsync; abort if _playVersion changed
///
/// Race condition guards:
///   _playVersion  — incremented on every Play() call. Async tasks capture it at start and
///                   abort before touching shared state if the version has since changed.
///                   Prevents stale tasks from calling StartPlayback() after a newer Play().
///   _vlcWriting   — set true by LockCallback, false by UnlockCallback. Stop() spin-waits
///                   until false after _player.Stop() rather than forcing it, so UploadFrame
///                   never reads a buffer that LibVLC is still writing to.
/// </summary>
public sealed class VideoPlayer : IDisposable
{
    // ── LibVLC ────────────────────────────────────────────────────────────────
    // Initialized lazily on first Play() call — keeps ~200 native VLC plugin DLLs
    // out of the process until video is actually used.
    private LibVLC?      _libVlc;
    private MediaPlayer? _player;
    private Media?       _media;

    // ── Pixel buffer (LibVLC writes decoded BGRA frames here) ─────────────────
    private byte[]?  _pixels;
    private GCHandle _pixelsHandle;
    private int      _pixelWidth;
    private int      _pixelHeight;

    private volatile bool _frameDirty;
    private volatile bool _vlcWriting;

    // ── Play versioning (stale-task guard) ────────────────────────────────────
    // Incremented atomically on every Play() call. Async tasks capture the version
    // at the point they are launched and abort before StartPlayback() if it changed.
    private volatile int _playVersion = 0;

    // ── yt-dlp / Deno auto-download ───────────────────────────────────────────
    // Started in constructor; awaited before first yt-dlp invocation.
    private readonly Task _ensureYtDlpTask;

    private const string YtDlpDownloadUrl =
        "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
    private const string DenoDownloadUrl =
        "https://github.com/denoland/deno/releases/download/v2.8.2/deno-x86_64-pc-windows-msvc.zip";
    private const string DenoExeName = "deno.exe";

    private string YtDlpExePath  => Path.Combine(_pluginDir, "yt-dlp.exe");
    private string DenoExePath   => Path.Combine(_pluginDir, DenoExeName);

    // ── yt-dlp pipe process (for video-only DASH streams, e.g. Reddit) ────────
    // When yt-dlp detects acodec=none (video-only), we pipe yt-dlp's merged
    // output to LibVLC via StreamMediaInput instead of passing a raw stream URL.
    private Process? _ytdlpProc;

    // ── Loop-transition guard ─────────────────────────────────────────────────
    // Set true in Play() before Stop() so HasTexture stays true during Stop→restart.
    // Set false when the first decoded frame of the new play arrives (DisplayCallback),
    // and also when Stop() is called externally so the gradient correctly appears.
    private volatile bool _transitioning = false;

    // ── Frame decode counter ──────────────────────────────────────────────────
    // Reset to 0 on each StartPlayback(); incremented by DisplayCallback().
    // SyncCoordinator checks this at EndReached: if 0, the stream was unplayable
    // and the loop should not retry (prevents infinite Resolving→Playing→Resolving spam).
    private int _framesDecoded = 0;
    public int FramesDecoded => _framesDecoded;

    // ── D3D11 resources ───────────────────────────────────────────────────────
    private ID3D11Device?             _device;
    private ID3D11Texture2D?          _dynTex;
    private ID3D11ShaderResourceView? _srv;
    private int _texWidth;
    private int _texHeight;

    private volatile bool _needsNewTexture;
    private int _pendingTexW;
    private int _pendingTexH;

    // ── Delegate fields (prevent GC collection) ───────────────────────────────
    private readonly MediaPlayer.LibVLCVideoLockCb    _lockCb;
    private readonly MediaPlayer.LibVLCVideoUnlockCb  _unlockCb;
    private readonly MediaPlayer.LibVLCVideoDisplayCb _displayCb;

    // ── Pending Volume/Mute (stored before VLC is initialized) ───────────────
    private int  _pendingVolume = 100;
    private bool _pendingMuted  = false;

    // ── Config ────────────────────────────────────────────────────────────────
    private readonly string _pluginDir;

    public string YtDlpPath { get; set; } = string.Empty;

    // Maximum video height to pick (0 = best available). Higher costs more CPU (software decode) and upload bandwidth.
    public int MaxQuality { get; set; } = 0;

    public string CookiesFile { get; set; } = string.Empty;

    public string CookiesBrowser { get; set; } = string.Empty;

    private static readonly string[] AllowedCookieBrowsers =
        { "chrome", "edge", "firefox", "brave", "opera", "vivaldi", "chromium", "safari", "whale" };

    // Inserts the cookie arguments (if configured) into a yt-dlp argument list. Values are
    // passed as separate arguments, never through a shell string.
    private List<string> WithCookieArgs(IEnumerable<string> beforeSeparator, bool skipBrowser = false)
    {
        var list = new List<string>(beforeSeparator);
        string file = CookiesFile?.Trim() ?? string.Empty;
        string browser = CookiesBrowser?.Trim().ToLowerInvariant() ?? string.Empty;
        if (file.Length > 0 && File.Exists(file)) { list.Add("--cookies"); list.Add(CookieCopy(file)); }
        else if (!skipBrowser && browser.Length > 0 && Array.IndexOf(AllowedCookieBrowsers, browser) >= 0)
        { list.Add("--cookies-from-browser"); list.Add(browser); }
        return list;
    }

    // yt-dlp rewrites the cookie file it is given, and YouTube rotates cookies on use, so the real
    // export would be overwritten with a logged-out jar. Give it a throwaway copy instead.
    private static string CookieCopy(string file)
    {
        try
        {
            string copy = Path.Combine(Path.GetTempPath(), "ffxivtv-ck-" + Guid.NewGuid().ToString("N") + ".txt");
            File.Copy(file, copy, true);
            _ = Task.Delay(TimeSpan.FromMinutes(3)).ContinueWith(_ => { try { File.Delete(copy); } catch { } });
            return copy;
        }
        catch { return file; }
    }

    public string VlcLog { get { lock (_vlcLog) return string.Join(" | ", _vlcLog); } }
    private readonly Queue<string> _vlcLog = new();

    public string VlcState => _player == null ? "NotInitialized" : _player.State.ToString();

    // ── Status ────────────────────────────────────────────────────────────────
    private string _status = "Stopped";
    private long   _sizeCheckedAt;
    private uint   _sizeW, _sizeH;
    private string _sizeText = "";
    public string Status
    {
        get
        {
            if (_status == "Playing" && _player != null)
            {
                switch (_player.State)
                {
                    case VLCState.Opening:
                    case VLCState.Buffering:
                        if (_framesDecoded == 0 && Environment.TickCount64 - _startTicks > 45000)
                            return "Error: the stream did not start within 45 s" + LastVlcProblem();
                        return _player.State == VLCState.Opening ? "Opening stream..." : "Buffering...";
                    case VLCState.Error:     return "Error: LibVLC could not play this stream" + LastVlcProblem();
                    case VLCState.Stopped:
                    case VLCState.Ended:
                    case VLCState.NothingSpecial:
                        if (_framesDecoded == 0)
                        {
                            // VLC gave up without a frame: say why instead of showing "Starting..." forever.
                            string why = VlcFailureReason();
                            if (why.Length > 0) return "Error: " + why;
                            if (Environment.TickCount64 - _startTicks > 20000) return "Error: the stream did not start (no frames received)";
                            return "Starting...";
                        }
                        return "Stopped";
                }
            }
            if (_status == "Playing" && _player != null && _framesDecoded == 0
                && _proxy.LastError.Length > 0 && Environment.TickCount64 - _startTicks > 8000)
                return "Error: " + _proxy.LastError + " - the stream could not be read.";
            if (_status == "Playing" && _player != null && _framesDecoded > 0)
            {
                long now = Environment.TickCount64;
                if (now - _sizeCheckedAt > 1000 || _sizeText.Length == 0)
                {
                    _sizeCheckedAt = now;
                    uint w = 0, h = 0;
                    try { _player.Size(0, ref w, ref h); } catch { }
                    if (w > 0 && h > 0 && (w != _sizeW || h != _sizeH)) { _sizeW = w; _sizeH = h; _sizeText = $"Playing {w}x{h}"; }
                }
                if (_sizeText.Length > 0) return _sizeText;
            }
            return _status;
        }
    }

    private long _startTicks = Environment.TickCount64;

    private string VlcFailureReason()
    {
        if (_proxy.LastError.Length > 0) return _proxy.LastError + " - the stream could not be read.";
        string log = VlcLog;
        if (log.Length == 0) return "";
        string low = log.ToLowerInvariant();
        if (low.Contains("http 403")) return "the video server refused the connection (HTTP 403). Add your cookies in the Cookies section and try again.";
        if (low.Contains("http 404")) return "the stream was not found (HTTP 404).";
        if (low.Contains("http 410")) return "the stream link has expired - press Play again.";
        if (low.Contains("http 429")) return "too many requests (HTTP 429) - wait a moment and try again.";
        if (low.Contains("unable to open") || low.Contains("can't be opened") || low.Contains("connection error"))
            return "VLC could not open the stream (" + _vlcLog.LastOrDefault() + ")";
        return "";
    }

    private string LastVlcProblem()
    {
        lock (_vlcLog) return _vlcLog.Count > 0 ? " (" + _vlcLog.Last() + ")" : "";
    }

    public string CurrentPath { get; private set; } = string.Empty;

    public event Action? EndOfMedia;

    // ── Public API ────────────────────────────────────────────────────────────
    public ID3D11ShaderResourceView? FrameSrv => _srv;
    // True when there is a valid frame to display. Stays true during Stop→loop restarts
    // (_transitioning) so the last decoded frame holds on screen with no gradient flash.
    public bool HasTexture => _srv != null && _player != null && (_player.State != VLCState.Stopped || _transitioning);
    public bool IsPlaying  => _player?.IsPlaying ?? false;
    public bool IsPaused   => _player != null && _player.State == VLCState.Paused;

    /// <summary>Playback position as a fraction 0–1. Returns 0 when stopped.</summary>
    // _player is non-null when IsPlaying or IsPaused (both check _player != null first)
    public float Position => (IsPlaying || IsPaused) ? Math.Clamp(_player!.Position, 0f, 1f) : 0f;

    /// <summary>Current playback time in milliseconds. -1 when unknown.</summary>
    public long TimeMs => _player?.Time ?? -1;

    /// <summary>Total duration in milliseconds. -1 for live streams or unknown.</summary>
    public long LengthMs => _player?.Length ?? -1;

    /// <summary>Seek to a position in the media (0 = start, 1 = end).</summary>
    public void Seek(float position) { if (_player != null) _player.Position = Math.Clamp(position, 0f, 1f); }

    public void SetRate(float rate) { try { _player?.SetRate(rate); } catch { } }

    /// <summary>Current decoded frame texture dimensions (0×0 when no texture).</summary>
    public (int W, int H) TextureSize => (_texWidth, _texHeight);

    /// <summary>
    /// Samples a single pixel from the CPU-side decoded frame buffer at the given UV (0–1).
    /// Returns (B, G, R, A) in BGRA byte order. Safe to call from any thread — may read a
    /// partially-written frame under VLC decode, but that is acceptable for diagnostics.
    /// Returns (0,0,0,0) when no frame is available.
    /// </summary>
    public (byte B, byte G, byte R, byte A) SamplePixelBgra(float u, float v)
    {
        var px = _pixels;
        if (px == null || _pixelWidth <= 0 || _pixelHeight <= 0) return (0, 0, 0, 0);
        int x   = Math.Clamp((int)(u * _pixelWidth),  0, _pixelWidth  - 1);
        int y   = Math.Clamp((int)(v * _pixelHeight), 0, _pixelHeight - 1);
        int idx = (y * _pixelWidth + x) * 4;
        if (idx + 3 >= px.Length) return (0, 0, 0, 0);
        return (px[idx], px[idx + 1], px[idx + 2], px[idx + 3]);
    }

    public int Volume
    {
        get => _pendingVolumeSet ? _pendingVolume : (_player?.Volume ?? _pendingVolume);
        set
        {
            _pendingVolume = Math.Clamp(value, 0, 100);
            _pendingVolumeSet = true;
            if (_player == null) return;
            // Apply on a worker, coalescing rapid changes to the latest value, so dragging the slider never
            // blocks the game's UI thread on LibVLC's audio lock.
            if (Interlocked.Exchange(ref _volWorker, 1) == 1) return;
            Task.Run(() =>
            {
                try
                {
                    int last = -1;
                    while (true)
                    {
                        int v = _pendingVolume;
                        if (v != last) { last = v; try { var pl = _player; if (pl != null) { var sw = Stopwatch.StartNew(); pl.Volume = v; sw.Stop(); VolumeSetMs = sw.ElapsedMilliseconds; VolumeSetCount++; VolumeSetMsMax = Math.Max(VolumeSetMsMax, VolumeSetMs); } } catch { } }
                        else
                        {
                            Volatile.Write(ref _volWorker, 0);
                            if (_pendingVolume == last) break;
                            if (Interlocked.Exchange(ref _volWorker, 1) == 1) break;
                        }
                    }
                }
                catch { Volatile.Write(ref _volWorker, 0); }
            });
        }
    }
    public long VolumeSetMs, VolumeSetMsMax, VolumeSetCount;
    private bool _pendingVolumeSet;
    private int  _volWorker;

    public bool Muted
    {
        get => _player?.Mute ?? _pendingMuted;
        set { _pendingMuted = value; if (_player != null) _player.Mute = value; }
    }

    // ── A-B loop ──────────────────────────────────────────────────────────────
    private float _loopA       = 0f;
    private float _loopB       = 1f;
    private bool  _abLoopActive = false;

    public float LoopA        => _loopA;
    public float LoopB        => _loopB;
    public bool  AbLoopActive => _abLoopActive;

    public void SetLoopA()     => _loopA = _player?.Position ?? 0f;
    public void SetLoopB()     => _loopB = _player?.Position ?? 1f;
    public void ToggleAbLoop() => _abLoopActive = !_abLoopActive;
    public void ClearAbLoop()  { _loopA = 0f; _loopB = 1f; _abLoopActive = false; }

    // ── Constructor ───────────────────────────────────────────────────────────
    /// <param name="pluginDir">Directory containing libvlc.dll (= devPlugins/FFXIV-TV/).</param>
    public VideoPlayer(string pluginDir)
    {
        _pluginDir = pluginDir;

        // LibVLC is NOT initialized here — deferred to first Play() call.
        // This prevents ~200 native VLC plugin DLLs from loading at plugin startup.

        _lockCb    = LockCallback;
        _unlockCb  = UnlockCallback;
        _displayCb = DisplayCallback;

        // Kick off yt-dlp + Deno download in background immediately at plugin load.
        // By the time the user clicks Play, both will already be on disk.
        _ensureYtDlpTask = Task.Run(EnsureYtDlpAndDenoAsync);
    }

    // ── yt-dlp + Deno auto-setup ──────────────────────────────────────────────

    private async Task EnsureYtDlpAndDenoAsync()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

        // Download yt-dlp.exe if missing
        if (!File.Exists(YtDlpExePath))
        {
            Plugin.Log.Info("[FFXIV-TV] yt-dlp.exe not found — downloading from GitHub");
            try
            {
                var bytes = await http.GetByteArrayAsync(YtDlpDownloadUrl);
                await File.WriteAllBytesAsync(YtDlpExePath, bytes);
                Plugin.Log.Info($"[FFXIV-TV] yt-dlp downloaded ({bytes.Length / 1024 / 1024} MB)");
            }
            catch (Exception ex)
            {
                Plugin.Log.Error($"[FFXIV-TV] yt-dlp download failed: {ex.Message}");
                return;
            }
        }

        // Download and extract Deno if missing (bundled JS runtime — no Node.js required)
        if (!File.Exists(DenoExePath))
        {
            Plugin.Log.Info("[FFXIV-TV] deno.exe not found — downloading from GitHub");
            try
            {
                var zipBytes = await http.GetByteArrayAsync(DenoDownloadUrl);
                using var ms  = new MemoryStream(zipBytes);
                using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
                var entry = zip.GetEntry(DenoExeName)
                    ?? zip.Entries.FirstOrDefault(e => e.Name.Equals(DenoExeName, StringComparison.OrdinalIgnoreCase));
                if (entry != null)
                {
                    using var entryStream = entry.Open();
                    using var outFile     = File.OpenWrite(DenoExePath);
                    await entryStream.CopyToAsync(outFile);
                    Plugin.Log.Info("[FFXIV-TV] deno.exe extracted");
                }
                else
                {
                    Plugin.Log.Error("[FFXIV-TV] deno.exe not found inside downloaded ZIP");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.Error($"[FFXIV-TV] Deno download failed: {ex.Message}");
            }
        }

        // Self-update yt-dlp so it stays current for new sites and format changes
        try
        {
            using var updProc = Process.Start(new ProcessStartInfo(YtDlpExePath, "-U")
            {
                UseShellExecute        = false,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                CreateNoWindow         = true,
            });
            if (updProc != null)
            {
                await updProc.WaitForExitAsync();
                Plugin.Log.Info("[FFXIV-TV] yt-dlp self-update complete");
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"[FFXIV-TV] yt-dlp self-update failed (non-fatal): {ex.Message}");
        }
    }

    private void EnsureVlcInitialized()
    {
        if (_libVlc != null) return;

        Core.Initialize(_pluginDir);
        // Disable hardware video acceleration so decoded frames are delivered via our
        // LockCallback/DisplayCallback in BGRA format. With HW accel enabled, VLC sends
        // video to the GPU directly and never calls our callbacks → audio plays, no video.
        _libVlc = new LibVLC(enableDebugLogs: false, "--avcodec-hw=none", "--network-caching=1000");
        _player = new MediaPlayer(_libVlc);
        _player.Volume = _pendingVolume;
        _player.Mute   = _pendingMuted;
        _player.EndReached += OnEndReached;
        _player.EncounteredError += (_, _) =>
        {
            _status = "Playing";
            Plugin.Log.Warning($"[FFXIV-TV] LibVLC EncounteredError. Recent: {VlcLog}");
            TryResumeEarlyEnd("failed");
        };
        _libVlc.Log += (_, e) =>
        {
            if (e.Level != LogLevel.Error && e.Level != LogLevel.Warning) return;
            lock (_vlcLog)
            {
                _vlcLog.Enqueue($"{e.Module}: {e.Message}");
                while (_vlcLog.Count > 12) _vlcLog.Dequeue();
            }
        };

        Plugin.Log.Info("[FFXIV-TV] VideoPlayer: LibVLC initialized (first Play call).");
    }

    public void SetDevice(ID3D11Device device) => _device = device;

    // ── Playback ──────────────────────────────────────────────────────────────

    private static bool IsNetworkUrl(string s) =>
        s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    public static bool IsSafeUrl(string s) =>
        s.Length <= 2048 && Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")
        && !s.Any(c => c == '"' || c == '\'' || char.IsWhiteSpace(c) || char.IsControl(c));

    private long _resumeMs;

    public bool ReloadAtCurrentPosition()
    {
        if (_player == null || string.IsNullOrEmpty(CurrentPath) || !IsNetworkUrl(CurrentPath)) return false;
        if (!IsPlaying && !IsPaused) return false;
        long t = Math.Max(0, _player.Time);
        Play(CurrentPath, forceRestart: true, resumeMs: t);
        return true;
    }

    /// <summary>
    /// Plays a local file path OR an HTTP/HTTPS URL (including YouTube).
    /// Cancels any in-flight Play() task before starting the new one.
    /// </summary>
    public void Play(string pathOrUrl, bool forceRestart = false, long resumeMs = 0)
    {
        // Reject URLs that could smuggle arguments/control characters into helper processes.
        if (IsNetworkUrl(pathOrUrl) && !IsSafeUrl(pathOrUrl))
        {
            _status = "Rejected unsafe URL";
            Plugin.Log.Warning("[FFXIV-TV] Rejected URL containing quotes/whitespace/control characters");
            return;
        }
        // Initialize LibVLC on first use (loads native VLC DLLs into the process).
        EnsureVlcInitialized();

        // If paused, resume rather than restart.
        if (IsPaused && !forceRestart)
        {
            _player!.Play();
            _status = "Playing";
            return;
        }

        // Set transitioning BEFORE Stop() so HasTexture stays true during Stop→restart.
        // The last decoded frame holds on screen instead of flashing the idle gradient.
        _transitioning = true;
        int version = Interlocked.Increment(ref _playVersion);
        Stop();
        CurrentPath = pathOrUrl;
        _resumeMs = resumeMs;
        _status = resumeMs > 0 ? "Reloading..." : "Loading...";

        bool isUrl = pathOrUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     pathOrUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        if (isUrl)
            Task.Run(() => PlayNetworkAsync(pathOrUrl, version));
        else
            Task.Run(() => PlayFileAsync(pathOrUrl, version));
    }

    public void TogglePause()
    {
        if (_player == null) return;
        if (_player.IsPlaying)
        {
            _player.Pause();
            _status = "Paused";
        }
        else
        {
            _player.Play();
            _status = "Playing";
        }
    }

    public void Stop()
    {
        // Kill any yt-dlp pipe process first so its stdout closes before LibVLC stops.
        var pipeProc = Interlocked.Exchange(ref _ytdlpProc, null);
        try { pipeProc?.Kill(entireProcessTree: true); pipeProc?.Dispose(); } catch { }

        if (_player == null)
        {
            _frameDirty    = false;
            _transitioning = false;
            _status        = "Stopped";
            return;
        }

        _player.Stop();

        // _player.Stop() is synchronous and waits for LibVLC to finish its decode loop,
        // but the current LockCallback invocation may still be in-flight on the decode
        // thread. Spin-wait until _vlcWriting clears so we never free the pinned pixel
        // buffer while LibVLC holds a pointer to it.
        var sw = Stopwatch.StartNew();
        while (_vlcWriting && sw.ElapsedMilliseconds < 500)
            Thread.SpinWait(100);

        // Do NOT forcefully set _vlcWriting = false here — it is owned by the LibVLC
        // callbacks. After Stop() + spin-wait it is already false.

        _media?.Dispose();
        _media         = null;
        _frameDirty    = false;
        _transitioning = false; // explicit Stop — gradient should appear
        _status        = "Stopped";
    }

    // ── Render-thread upload ──────────────────────────────────────────────────

    public void UploadFrame(ID3D11DeviceContext ctx)
    {
        if (_needsNewTexture)
        {
            _needsNewTexture = false;
            EnsureTexture(_pendingTexW, _pendingTexH);
            // Zero-initialize to black immediately after creation.
            // Dynamic textures are NOT guaranteed zero-filled — they contain whatever was in
            // that VRAM page before (often bright/white from previous scene data), which gets
            // amplified to pure white by FFXIV's bloom before any video frame arrives.
            if (_dynTex != null)
            {
                ctx.Map(_dynTex, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None, out var zeroMap);
                unsafe
                {
                    long bytes = (long)zeroMap.RowPitch * _texHeight;
                    new System.Span<byte>((void*)zeroMap.DataPointer, (int)bytes).Clear();
                }
                ctx.Unmap(_dynTex, 0);
            }
        }

        if (!_frameDirty || _vlcWriting || _pixels == null || _dynTex == null) return;
        _frameDirty = false;

        try
        {
            ctx.Map(_dynTex, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None, out var mapped);
            int srcStride = _pixelWidth * 4;
            unsafe
            {
                byte* dst = (byte*)mapped.DataPointer;
                fixed (byte* src = _pixels)
                {
                    if ((int)mapped.RowPitch == srcStride)
                    {
                        // Tightly packed: one copy instead of one per row (2160 calls at 4K).
                        long total = (long)srcStride * _pixelHeight;
                        Buffer.MemoryCopy(src, dst, total, total);
                    }
                    else
                    for (int y = 0; y < _pixelHeight; y++)
                        Buffer.MemoryCopy(
                            src + (long)y * srcStride,
                            dst + (long)y * (int)mapped.RowPitch,
                            srcStride, srcStride);
                }
            }
            ctx.Unmap(_dynTex, 0);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"[FFXIV-TV] VideoPlayer.UploadFrame failed: {ex.Message}");
        }
    }

    // ── Internal playback helpers ─────────────────────────────────────────────

    private async Task PlayFileAsync(string path, int version)
    {
        try
        {
            if (!File.Exists(path))
            {
                _status = "File not found";
                Plugin.Log.Warning($"[FFXIV-TV] VideoPlayer: file not found: '{path}'");
                return;
            }

            var media = new Media(_libVlc!, new Uri(path));
            await media.Parse(MediaParseOptions.ParseLocal);

            // Abort if a newer Play() was called while we were parsing.
            if (_playVersion != version) { media.Dispose(); return; }

            uint vw = 1920, vh = 1080;
            foreach (var track in media.Tracks)
            {
                if (track.TrackType == TrackType.Video)
                {
                    if (track.Data.Video.Width  > 0) vw = track.Data.Video.Width;
                    if (track.Data.Video.Height > 0) vh = track.Data.Video.Height;
                    break;
                }
            }

            Plugin.Log.Info($"[FFXIV-TV] VideoPlayer: {vw}x{vh} — '{Path.GetFileName(path)}'");
            StartPlayback(media, vw, vh, version);
        }
        catch (Exception ex)
        {
            _status = $"Error: {ex.Message}";
            Plugin.Log.Error($"[FFXIV-TV] VideoPlayer.PlayFileAsync failed: {ex.Message}");
        }
    }

    // Extensions that LibVLC can open directly without yt-dlp extraction.
    private static readonly string[] DirectMediaExtensions =
        { ".mp4", ".mkv", ".webm", ".avi", ".mov", ".flv", ".m3u8", ".ts", ".wmv", ".ogg" };

    private static bool IsDirectMediaUrl(string url)
    {
        try
        {
            var path = new Uri(url).AbsolutePath;
            foreach (var ext in DirectMediaExtensions)
                if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch { /* malformed URI — let yt-dlp handle it */ }
        return false;
    }

    private async Task PlayNetworkAsync(string url, int version)
    {
        try
        {
            string streamUrl = url;
            Dictionary<string, string>? headers = null;
            string? audioUrl = null;
            uint vw = 1920, vh = 1080;
            bool proxied = false;

            if (!IsDirectMediaUrl(url))
            {
                _status = "Resolving URL...";
                var resolved = await ResolveWithYtDlpAsync(url);

                // Abort if a newer Play() was called while yt-dlp was running.
                if (_playVersion != version) return;

                if (resolved.HasValue)
                {
                    Plugin.Log.Info($"[FFXIV-TV] VideoPlayer: yt-dlp resolved stream URL");

                    if (resolved.Value.VideoOnly)
                    {
                        // Video-only stream (e.g. Reddit DASH with separate audio track).
                        // LibVLC can't merge separate DASH A/V; pipe through yt-dlp instead.
                        if (_playVersion != version) return;
                        string? pipePath = FindYtDlp();
                        if (pipePath != null)
                        {
                            await PlayViaPipeAsync(url, pipePath, version);
                            return;
                        }
                        // yt-dlp disappeared — fall through and let LibVLC try the URL directly.
                        Plugin.Log.Warning("[FFXIV-TV] VideoPlayer: yt-dlp not found for pipe fallback — trying LibVLC directly (likely no audio).");
                    }

                    var rv = resolved.Value;
                    var vProbe = await ProbeStreamAsync(rv.Url, rv.Headers);
                    var aProbe = rv.AudioUrl != null ? await ProbeStreamAsync(rv.AudioUrl, rv.Headers) : (true, "n/a");
                    if (!vProbe.Ok || !aProbe.Item1)
                    {
                        string probeWhy = $"video {vProbe.Why}, audio {aProbe.Item2}, ip family {StreamHttp.FamilyFor(rv.Url)}";
                        if (_playVersion != version) return;
                        Plugin.Log.Warning("[FFXIV-TV] Direct stream was refused (HTTP 403 for non-browser clients) - trying a compatible YouTube client.");
                        StreamInfo = $"chosen stream refused by the server ({probeWhy}) -> fallback client (360p)";
                        _status = "Resolving URL...";
                        var alt = await ResolveWithYtDlpAsync(url, allowSplit: false, playerClient: "tv_simply");
                        if (_playVersion != version) return;
                        if (alt.HasValue && !alt.Value.VideoOnly && (await ProbeStreamAsync(alt.Value.Url, alt.Value.Headers)).Ok)
                        {
                            Plugin.Log.Info("[FFXIV-TV] Using the compatible client's stream (lower quality).");
                            resolved = alt;
                        }
                        else
                        {
                            string? pipePath2 = FindYtDlp();
                            if (pipePath2 != null)
                            {
                                Plugin.Log.Info("[FFXIV-TV] Falling back to yt-dlp pipe (YouTube blocks direct streaming for this video).");
                                StreamInfo = "all direct streams refused -> yt-dlp pipe";
                                await PlayViaPipeAsync(url, pipePath2, version);
                                return;
                            }
                            _status = "Error: YouTube refused the stream (HTTP 403) and yt-dlp was not found for the fallback";
                            return;
                        }
                    }

                    streamUrl = resolved.Value.Url;
                    headers   = resolved.Value.Headers;
                    audioUrl  = resolved.Value.AudioUrl;
                    if (resolved.Value.Width >= 160 && resolved.Value.Height >= 90)
                    {
                        // Frame buffer matches the video (even sizes, capped at 4K) so no quality is lost to rescaling.
                        vw = (uint)Math.Min(resolved.Value.Width,  3840) & ~1u;
                        vh = (uint)Math.Min(resolved.Value.Height, 2160) & ~1u;
                    }

                    // YouTube stream URLs: serve them to VLC through the local proxy (VLC's own HTTP client is
                    // refused with 403 for many videos). The proxy adds the headers and chunked ranges itself.
                    if (IsGoogleVideoUrl(streamUrl))
                    {
                        _proxy.Clear();
                        StreamInfo += " via local proxy";
                        streamUrl = _proxy.Register(streamUrl, headers);
                        if (!string.IsNullOrEmpty(audioUrl)) audioUrl = _proxy.Register(audioUrl, headers);
                        headers = null;
                        proxied = true;
                    }
                }
                else if (_lastResolveUnsupported || _status == "Resolving URL...")
                {
                    Plugin.Log.Warning("[FFXIV-TV] VideoPlayer: yt-dlp could not resolve this URL  -  trying LibVLC directly.");
                }
                else
                {
                    // yt-dlp reported a real error (cookies needed, private video, ...): keep the message
                    // visible instead of feeding a web page URL to LibVLC and spinning forever.
                    Plugin.Log.Warning($"[FFXIV-TV] VideoPlayer: {_status}");
                    return;
                }
            }

            if (_playVersion != version) return;

            _status = "Connecting...";
            Plugin.Log.Info($"[FFXIV-TV] VideoPlayer: opening network stream");
            var media = new Media(_libVlc!, new Uri(streamUrl));

            // Pass HTTP headers so CDN streams that require Referer/User-Agent/Origin succeed.
            if (headers != null)
            {
                if (headers.TryGetValue("Referer", out var referer) && !string.IsNullOrEmpty(referer))
                    media.AddOption($":http-referrer={referer}");
                if (headers.TryGetValue("User-Agent", out var ua) && !string.IsNullOrEmpty(ua))
                    media.AddOption($":http-user-agent={ua}");
                if (headers.TryGetValue("Origin", out var origin) && !string.IsNullOrEmpty(origin))
                    media.AddOption($":http-referrer={origin}"); // LibVLC uses referrer for origin too
            }

            if (!string.IsNullOrEmpty(audioUrl))
                media.AddOption($":input-slave={audioUrl}");

            // Generous network buffer — CDN streams can spike in latency.
            long resumeAt = Interlocked.Exchange(ref _resumeMs, 0);
            if (resumeAt > 1000) media.AddOption($":start-time={resumeAt / 1000.0:F1}");

            // LibVLC applies volume to audio when it is decoded, so the buffer length is also the delay before a
            // volume change is heard. Streams served by the local proxy are stable, so use a short buffer
            // (changes are heard in about a second); other remote streams keep the long buffer for jittery CDNs.
            media.AddOption(proxied ? ":network-caching=1000" : ":network-caching=5000");

            StartPlayback(media, vw, vh, version);
        }
        catch (Exception ex)
        {
            _status = $"Error: {ex.Message}";
            Plugin.Log.Error($"[FFXIV-TV] VideoPlayer.PlayNetworkAsync failed: {ex.Message}");
        }
    }

    private void StartPlayback(Media media, uint vw, uint vh, int version)
    {
        // Final version check immediately before touching shared state.
        // Guards against the window between the last async check and this call.
        _startTicks = Environment.TickCount64;
        if (_playVersion != version)
        {
            media.Dispose();
            return;
        }

        _framesDecoded   = 0;
        _sizeText = ""; _sizeW = _sizeH = 0;
        AllocatePixelBuffer((int)vw, (int)vh);
        _pendingTexW     = (int)vw;
        _pendingTexH     = (int)vh;
        _needsNewTexture = true;

        // _player is guaranteed non-null here: EnsureVlcInitialized() ran in Play() before
        // Task.Run, and all async tasks abort early if _playVersion changes.
        _player!.SetVideoFormat("BGRA", vw, vh, vw * 4);
        _player.SetVideoCallbacks(_lockCb, _unlockCb, _displayCb);

        _media        = media;
        _player.Media = media;
        _player.Play();
        _status = "Playing";
    }

    // ── yt-dlp integration ────────────────────────────────────────────────────

    private readonly struct ResolvedStream
    {
        public readonly string                      Url;
        public readonly Dictionary<string, string>? Headers;
        public readonly bool                        VideoOnly;
        public readonly string?                     AudioUrl;
        public readonly int                         Width, Height;
        public ResolvedStream(string url, Dictionary<string, string>? headers, bool videoOnly = false,
                              string? audioUrl = null, int width = 0, int height = 0)
        { Url = url; Headers = headers; VideoOnly = videoOnly; AudioUrl = audioUrl; Width = width; Height = height; }
    }

    private static double AudioScore(JToken f)
    {
        double score = f["abr"]?.Value<double?>() ?? f["tbr"]?.Value<double?>() ?? 0;
        string note = (f["format_note"]?.ToString() ?? "") + " " + (f["format_id"]?.ToString() ?? "");
        // Never prefer YouTube's AI-dubbed / translated tracks: original language wins.
        if (note.Contains("dubbed", StringComparison.OrdinalIgnoreCase)) score -= 100000;
        if (note.Contains("original", StringComparison.OrdinalIgnoreCase)) score += 50000;
        if ((f["language_preference"]?.Value<double?>() ?? 0) > 0) score += 20000;
        if (note.Contains("drc", StringComparison.OrdinalIgnoreCase)) score -= 1000;
        return score;
    }

    private static bool IsHttpFormat(JToken f)
    {
        string? proto = f["protocol"]?.ToString();
        return (proto == "https" || proto == "http") && !string.IsNullOrEmpty(f["url"]?.ToString());
    }

    private static int CodecRank(string? vcodec) =>
        vcodec == null ? 0 : vcodec.StartsWith("avc", StringComparison.OrdinalIgnoreCase) ? 3
        : vcodec.StartsWith("vp9", StringComparison.OrdinalIgnoreCase) || vcodec.StartsWith("vp09", StringComparison.OrdinalIgnoreCase) ? 2 : 1;

    private ResolvedStream? PickBestAdaptive(JObject obj)
    {
        if (obj["formats"] is not JArray formats) return null;
        int cap = MaxQuality;
        JToken? bestV = null, bestA = null, bestMuxed = null;
        // HDR streams look washed out on an SDR screen texture, so SDR wins at the same height.
        static double Score(JToken f) => (f["height"]?.Value<double?>() ?? 0) * 100000 + CodecRank(f["vcodec"]?.ToString()) * 10000 + (f["tbr"]?.Value<double?>() ?? 0)
            - (((f["format_note"]?.ToString() ?? "").Contains("HDR", StringComparison.OrdinalIgnoreCase) || (f["dynamic_range"]?.ToString() ?? "SDR") != "SDR") ? 9000 : 0);
        foreach (var f in formats)
        {
            if (!IsHttpFormat(f)) continue;
            if ((f["format_note"]?.ToString() ?? "").Contains("dubbed", StringComparison.OrdinalIgnoreCase)) continue;
            string? vc = f["vcodec"]?.ToString(), ac = f["acodec"]?.ToString();
            bool hasV = !string.IsNullOrEmpty(vc) && vc != "none", hasA = !string.IsNullOrEmpty(ac) && ac != "none";
            int h = f["height"]?.Value<int?>() ?? 0;
            if (hasV && cap > 0 && h > cap) continue;
            if (hasV && hasA) { if (bestMuxed == null || Score(f) > Score(bestMuxed)) bestMuxed = f; }
            else if (hasV)    { if (bestV == null || Score(f) > Score(bestV)) bestV = f; }
            else if (hasA)    { if (bestA == null || AudioScore(f) > AudioScore(bestA)) bestA = f; }
        }

        int hv = bestV?["height"]?.Value<int?>() ?? 0, hm = bestMuxed?["height"]?.Value<int?>() ?? 0;
        JToken? chosen; string? audio = null;
        if (bestV != null && bestA != null && (bestMuxed == null || hv > hm))
        {
            chosen = bestV; audio = bestA["url"]?.ToString();
            if (audio != null && (audio.Contains('#') || audio.Any(char.IsWhiteSpace))) audio = null;
            if (audio == null) chosen = bestMuxed;
        }
        else chosen = bestMuxed;
        if (chosen == null) return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (chosen["http_headers"] is JObject hj)
            foreach (var prop in hj.Children<JProperty>()) headers[prop.Name] = prop.Value.ToString();

        int w = chosen["width"]?.Value<int?>() ?? 0, hh = chosen["height"]?.Value<int?>() ?? 0;
        StreamInfo = $"yt-dlp picked {w}x{hh} {chosen["vcodec"]} (cap {(cap > 0 ? cap + "p" : "none")})" + (audio != null ? $" + audio {bestA?["format_id"]}" : " (combined audio)");
        return new ResolvedStream(chosen["url"]!.ToString(), headers.Count > 0 ? headers : null, false, audio, w, hh);
    }

    public async Task<string> ResolveForBroadcastAsync(string url)
    {
        if (IsDirectMediaUrl(url)) return url;
        var resolved = await ResolveWithYtDlpAsync(url, allowSplit: false);
        return resolved?.Url ?? url;
    }

    private static readonly HttpClient ProbeHttp = new() { Timeout = TimeSpan.FromSeconds(15) };

    // Asks the stream server for the first 2 bytes. Some YouTube stream URLs only answer a Chrome-looking
    // TLS client and return 403 to everything else (VLC included), so we test before handing them to VLC.
    private static async Task<(bool Ok, string Why)> ProbeStreamAsync(string url, Dictionary<string, string>? headers)
    {
        // One retry for timeouts / server errors (a slow first connection must not downgrade the quality).
        var first = await ProbeOnceAsync(url, headers);
        if (first.Ok || first.Why == "HTTP 403" || first.Why == "HTTP 404" || first.Why == "HTTP 410") return first;
        await Task.Delay(800);
        var second = await ProbeOnceAsync(url, headers);
        return second.Ok ? second : (false, second.Why + " (after retry)");
    }

    private static async Task<(bool Ok, string Why)> ProbeOnceAsync(string url, Dictionary<string, string>? headers)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (headers != null)
                foreach (var kv in headers)
                    if (!kv.Key.Equals("Range", StringComparison.OrdinalIgnoreCase) && !kv.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                        req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            req.Headers.TryAddWithoutValidation("Range", "bytes=0-1");
            using var probeClient = StreamHttp.Create(url, TimeSpan.FromSeconds(15));
            using var resp = await probeClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            int code = (int)resp.StatusCode;
            return (code is 200 or 206, "HTTP " + code);
        }
        catch (Exception ex) { return (false, ex.GetType().Name + ": " + (ex.InnerException?.Message ?? ex.Message)); }
    }

    private readonly StreamProxy _proxy = new();

    public string StreamInfo { get; private set; } = string.Empty;

    private static bool IsGoogleVideoUrl(string url)
    {
        try { return new Uri(url).Host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private volatile bool _lastResolveUnsupported;

    private static string FriendlyYtDlpError(string stderr)
    {
        string? err = null;
        foreach (var raw in stderr.Split('\n'))
        {
            var l = raw.Trim();
            if (l.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase)) err = l[6..].Trim();
        }
        err ??= stderr.Split('\n').Select(x => x.Trim()).LastOrDefault(x => x.Length > 0);
        if (string.IsNullOrEmpty(err)) return "Error: yt-dlp returned no output";
        err = System.Text.RegularExpressions.Regex.Replace(err, @"^\[[^\]]+\]\s*[\w-]+:\s*", "");
        if (err.Length > 300) err = err[..300] + "...";
        string low = err.ToLowerInvariant();
        string hint = "";
        if (low.Contains("not a bot") || low.Contains("sign in") || low.Contains("cookies") || low.Contains("age") && low.Contains("confirm")
            || low.Contains("login") || low.Contains("members-only") || low.Contains("private video"))
            hint = "  ->  Add your cookies in the Player tab (Cookies section).";
        else if (low.Contains("could not copy") && low.Contains("cookie"))
            hint = "  ->  Close the browser, use Firefox, or export a cookies.txt instead.";
        return "Error: " + err + hint;
    }

    private async Task<ResolvedStream?> ResolveWithYtDlpAsync(string url, bool allowSplit = true, bool skipBrowserCookies = false, string? playerClient = null)
    {
        _lastResolveUnsupported = false;
        // Wait for auto-download to complete before first use
        await _ensureYtDlpTask;

        string? ytdlp = FindYtDlp();
        if (ytdlp == null)
        {
            Plugin.Log.Warning("[FFXIV-TV] yt-dlp not found even after auto-download attempt.");
            _status = "Error: yt-dlp not found";
            return null;
        }

        // Build common args: impersonate Chrome (bot-detection bypass), bundled Deno JS runtime,
        // socket timeout so stalled connections don't hang forever.
        string jsRuntime = File.Exists(DenoExePath) ? $"deno:{DenoExePath}" : "node";
        string commonArgs = $"--impersonate chrome --js-runtimes \"{jsRuntime}\" --socket-timeout 30";

        try
        {
            // -j dumps JSON including url, manifest_url, and http_headers.
            // No -f flag: let yt-dlp pick the best available format per site.
            // "-f best" was broken for DASH-only sites (Reddit) — it selected a non-existent
            // pre-merged format and returned nothing. Without -f, yt-dlp picks correctly.
            var psi = new ProcessStartInfo(ytdlp)
            {
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true,
            };
            // ArgumentList (not a string) so a hostile URL cannot inject yt-dlp flags such as --exec.
            foreach (var a in WithCookieArgs(new[] { "--impersonate", "chrome", "--js-runtimes", jsRuntime, "--socket-timeout", "30", "-j", "--no-playlist" }.Concat(playerClient != null ? new[] { "--extractor-args", "youtube:player_client=" + playerClient } : Array.Empty<string>()), skipBrowserCookies).Append("--").Append(url))
                psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc == null) { _status = "Error: could not start yt-dlp"; return null; }

            // Read both stdout (JSON) and stderr (error messages) concurrently, with a time limit so a
            // stalled site check can never leave the player stuck on "Resolving...".
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90)))
            {
                try { await proc.WaitForExitAsync(cts.Token); }
                catch (OperationCanceledException)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    _status = "Error: yt-dlp timed out after 90 s (the site did not answer)";
                    return null;
                }
            }
            string json   = await stdoutTask;
            string stderr = await stderrTask;

            // Surface JS-runtime warning — means deno.exe failed to load or is corrupted.
            if (stderr.Contains("No supported JavaScript runtime"))
                Plugin.Log.Warning($"[FFXIV-TV] yt-dlp: JS runtime unavailable (deno path: {DenoExePath}, exists: {File.Exists(DenoExePath)}). Try deleting deno.exe from the plugin folder to re-download. stderr: {stderr.Trim()}");

            if (string.IsNullOrWhiteSpace(json))
            {
                // Chromium browsers (Chrome/Edge/Vivaldi/...) often cannot share their cookie database.
                // Most videos do not need cookies, so retry once without them before reporting an error.
                if (!skipBrowserCookies && string.IsNullOrWhiteSpace(CookiesFile) && !string.IsNullOrWhiteSpace(CookiesBrowser)
                    && stderr.Contains("cookie", StringComparison.OrdinalIgnoreCase)
                    && (stderr.Contains("Could not copy", StringComparison.OrdinalIgnoreCase)
                        || stderr.Contains("Failed to decrypt", StringComparison.OrdinalIgnoreCase)
                        || stderr.Contains("database is locked", StringComparison.OrdinalIgnoreCase)))
                {
                    Plugin.Log.Warning("[FFXIV-TV] yt-dlp could not read browser cookies - retrying without them.");
                    return await ResolveWithYtDlpAsync(url, allowSplit, skipBrowserCookies: true, playerClient: playerClient);
                }
                _status = FriendlyYtDlpError(stderr);
                if (skipBrowserCookies && string.IsNullOrWhiteSpace(CookiesFile) && !string.IsNullOrWhiteSpace(CookiesBrowser))
                    _status += "  (Your " + CookiesBrowser + " cookies could not be read, so this ran without them. Close " + CookiesBrowser + " fully and try again.)";
                _lastResolveUnsupported = stderr.Contains("Unsupported URL", StringComparison.OrdinalIgnoreCase);
                Plugin.Log.Warning($"[FFXIV-TV] yt-dlp returned no JSON. stderr: {stderr.Trim()}");
                return null;
            }

            var obj = JObject.Parse(json);

            // Best quality: pick the highest separate video stream (up to MaxQuality) plus the best audio
            // stream. LibVLC plays the audio as an input-slave, so no ffmpeg merge is needed.
            if (allowSplit && string.IsNullOrEmpty(obj["manifest_url"]?.ToString())
                && PickBestAdaptive(obj) is { } adaptive)
            {
                Plugin.Log.Info($"[FFXIV-TV] yt-dlp best streams: {adaptive.Width}x{adaptive.Height}, separateAudio={adaptive.AudioUrl != null}");
                return adaptive;
            }

            if (allowSplit) StreamInfo = "no split streams usable - using yt-dlp's default single stream";

            // Prefer manifest_url (DASH/HLS playlist) over url — it includes audio+video
            // for sites like Reddit that serve separate streams. LibVLC plays DASH natively.
            string? streamUrl = obj["manifest_url"]?.ToString();
            if (string.IsNullOrEmpty(streamUrl))
                streamUrl = obj["url"]?.ToString();

            // YouTube (and some other sites) don't hoist the URL to the top level — they put
            // per-format URLs inside the formats[] array. Fall back to the best merged format.
            JObject? selectedFormat = null;
            if (string.IsNullOrEmpty(streamUrl))
            {
                var formats = obj["formats"] as JArray;
                if (formats != null)
                {
                    // Pick the last format that has both audio and video and a non-empty url.
                    foreach (var fmt in formats)
                    {
                        string? fAcodec = fmt["acodec"]?.ToString();
                        string? fVcodec = fmt["vcodec"]?.ToString();
                        string? fUrl    = fmt["url"]?.ToString();
                        if (!string.IsNullOrEmpty(fUrl)
                            && !string.Equals(fAcodec, "none", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(fVcodec, "none", StringComparison.OrdinalIgnoreCase))
                        {
                            streamUrl      = fUrl;
                            selectedFormat = fmt as JObject;
                        }
                    }
                }
            }

            if (string.IsNullOrEmpty(streamUrl))
            {
                Plugin.Log.Warning("[FFXIV-TV] yt-dlp JSON has no 'url' or 'manifest_url' field.");
                return null;
            }

            // HTTP headers: prefer format-level headers, fall back to top-level.
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var httpHeaders = (selectedFormat?["http_headers"] ?? obj["http_headers"]) as JObject;
            if (httpHeaders != null)
            {
                foreach (var prop in httpHeaders.Children<JProperty>())
                    headers[prop.Name] = prop.Value.ToString();
            }

            // acodec=none means yt-dlp selected a video-only format (e.g. Reddit DASH).
            // Caller will use PlayViaPipeAsync to let yt-dlp mux audio+video before handing to LibVLC.
            var acodecSource = selectedFormat ?? obj;
            bool videoOnly = string.Equals(
                acodecSource["acodec"]?.ToString(), "none", StringComparison.OrdinalIgnoreCase);

            Plugin.Log.Info($"[FFXIV-TV] yt-dlp resolved: {streamUrl[..Math.Min(80, streamUrl.Length)]}... (videoOnly={videoOnly})");
            return new ResolvedStream(streamUrl, headers.Count > 0 ? headers : null, videoOnly);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error($"[FFXIV-TV] yt-dlp process failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Streams URL through a yt-dlp subprocess piped into LibVLC via StreamMediaInput.
    /// Used for sites like Reddit that serve separate DASH audio+video tracks — yt-dlp
    /// merges them in-process and outputs a single MP4/webm stream to stdout.
    /// </summary>
    private async Task PlayViaPipeAsync(string url, string ytdlpPath, int version)
    {
        Plugin.Log.Info("[FFXIV-TV] VideoPlayer: piping through yt-dlp (video-only DASH → merged A/V stream)");
        _status = "Loading (yt-dlp pipe)...";

        // bestvideo+bestaudio: yt-dlp merges the best video and audio tracks.
        // /best: fallback to a single combined format if merging is impossible.
        string jsRuntime = File.Exists(DenoExePath) ? $"deno:{DenoExePath}" : "node";
        string commonArgs = $"--impersonate chrome --js-runtimes \"{jsRuntime}\" --socket-timeout 30";
        var psi = new ProcessStartInfo(ytdlpPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true,
        };
        foreach (var a in WithCookieArgs(new[] { "--impersonate", "chrome", "--js-runtimes", jsRuntime, "--socket-timeout", "30",
                                  "-f", "bestvideo+bestaudio/best", "-o", "-", "--no-playlist" }).Append("--").Append(url))
            psi.ArgumentList.Add(a);

        Process? proc;
        try { proc = Process.Start(psi); }
        catch (Exception ex)
        {
            _status = $"Error: {ex.Message}";
            Plugin.Log.Error($"[FFXIV-TV] VideoPlayer: yt-dlp pipe failed to start: {ex.Message}");
            return;
        }

        if (proc == null) { _status = "Error: yt-dlp pipe failed to start"; return; }

        // Drain stderr in background — prevents the pipe buffer from filling and blocking yt-dlp.
        _ = proc.StandardError.ReadToEndAsync();

        // Kill any previous pipe process, store the new one.
        var old = Interlocked.Exchange(ref _ytdlpProc, proc);
        try { old?.Kill(entireProcessTree: true); old?.Dispose(); } catch { }

        // Version check: abort if a newer Play() was called while we set up the process.
        if (_playVersion != version)
        {
            try { proc.Kill(entireProcessTree: true); proc.Dispose(); } catch { }
            Interlocked.CompareExchange(ref _ytdlpProc, null, proc);
            return;
        }

        _status = "Connecting...";
        Plugin.Log.Info("[FFXIV-TV] VideoPlayer: yt-dlp pipe ready — streaming to LibVLC");

        var media = new Media(_libVlc!, new StreamMediaInput(proc.StandardOutput.BaseStream));
        StartPlayback(media, 1920, 1080, version);
    }

    private string? FindYtDlp()
    {
        if (!string.IsNullOrEmpty(YtDlpPath) && File.Exists(YtDlpPath))
            return YtDlpPath;

        string pluginDirPath = Path.Combine(_pluginDir, "yt-dlp.exe");
        if (File.Exists(pluginDirPath))
            return pluginDirPath;

        try
        {
            using var proc = Process.Start(new ProcessStartInfo("where", "yt-dlp")
            {
                RedirectStandardOutput = true,
                UseShellExecute        = false,
                CreateNoWindow         = true,
            });
            if (proc != null)
            {
                string result = proc.StandardOutput.ReadLine() ?? string.Empty;
                proc.WaitForExit();
                if (!string.IsNullOrEmpty(result) && File.Exists(result.Trim()))
                    return result.Trim();
            }
        }
        catch { }

        return null;
    }

    // ── Internal helpers ──────────────────────────────────────────────────────

    private void AllocatePixelBuffer(int w, int h)
    {
        if (_pixelsHandle.IsAllocated) _pixelsHandle.Free();
        _pixels       = new byte[w * h * 4];
        _pixelsHandle = GCHandle.Alloc(_pixels, GCHandleType.Pinned);
        _pixelWidth   = w;
        _pixelHeight  = h;
    }

    private void EnsureTexture(int w, int h)
    {
        if (_device == null) return;
        if (_dynTex != null && _texWidth == w && _texHeight == h) return;

        _srv?.Dispose();    _srv    = null;
        _dynTex?.Dispose(); _dynTex = null;

        var desc = new Texture2DDescription
        {
            Width             = (uint)w,
            Height            = (uint)h,
            MipLevels         = 1,
            ArraySize         = 1,
            Format            = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage             = ResourceUsage.Dynamic,
            BindFlags         = BindFlags.ShaderResource,
            CPUAccessFlags    = CpuAccessFlags.Write,
        };

        _dynTex    = _device.CreateTexture2D(desc);
        _srv       = _device.CreateShaderResourceView(_dynTex);
        _texWidth  = w;
        _texHeight = h;
        Plugin.Log.Info($"[FFXIV-TV] VideoPlayer: created {w}x{h} dynamic texture.");
    }

    // ── LibVLC callbacks (decode thread) ──────────────────────────────────────

    private IntPtr LockCallback(IntPtr opaque, IntPtr planes)
    {
        try
        {
            _vlcWriting = true;
            Marshal.WriteIntPtr(planes,
                _pixelsHandle.IsAllocated ? _pixelsHandle.AddrOfPinnedObject() : IntPtr.Zero);
        }
        catch { _vlcWriting = false; }
        return IntPtr.Zero;
    }

    private void UnlockCallback(IntPtr opaque, IntPtr picture, IntPtr planes)
    {
        _vlcWriting = false;
    }

    private void DisplayCallback(IntPtr opaque, IntPtr picture)
    {
        try
        {
            _frameDirty    = true;
            if (_transitioning) _transitioning = false;
            if (!ReferenceEquals(_status, "Playing")) _status = "Playing";
            _framesDecoded++;

            // A-B loop: when position reaches B, jump back to A.
            // Dispatched via Task.Run to avoid re-entering LibVLC from its own callback.
            // Capture _playVersion so the seek is cancelled if Play() is called before it fires.
            if (_abLoopActive && _loopA < _loopB && _player != null && _player.Position >= _loopB)
            {
                int v = _playVersion;
                Task.Run(() => { if (_playVersion == v && _player != null) _player.Position = _loopA; });
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"[FFXIV-TV] DisplayCallback exception (suppressed): {ex.Message}");
        }
    }

    private int  _earlyEndRetries;
    private long _earlyEndWindowTicks;

    // True when the stream stopped far before its real end and a reload at the same spot was started.
    private bool TryResumeEarlyEnd(string why)
    {
        try
        {
            long len = _player?.Length ?? 0, at = _player?.Time ?? 0;
            string path = CurrentPath;
            if (len > 30000 && at > 1000 && at < len - 10000 && !string.IsNullOrEmpty(path) && IsNetworkUrl(path))
            {
                long now = Environment.TickCount64;
                if (now - _earlyEndWindowTicks > 120000) { _earlyEndWindowTicks = now; _earlyEndRetries = 0; }
                if (_earlyEndRetries < 3)
                {
                    _earlyEndRetries++;
                    Plugin.Log.Warning($"[FFXIV-TV] The stream {why} at {at / 1000}s of {len / 1000}s, reloading at the same spot ({_earlyEndRetries}/3)");
                    _ = Task.Run(() => Play(path, forceRestart: true, resumeMs: at));
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private void OnEndReached(object? sender, EventArgs e)
    {
        if (TryResumeEarlyEnd("ended early")) return;
        // Fire EndOfMedia on a background thread to get off LibVLC's callback thread.
        // The subscriber (SyncCoordinator) decides whether to loop, advance playlist, etc.
        _ = Task.Run(() => EndOfMedia?.Invoke());
    }

    // ── Dispose ───────────────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_player != null) _player.EndReached -= OnEndReached;
        Interlocked.Increment(ref _playVersion); // cancel any in-flight tasks
        Stop();
        _proxy.Dispose();
        _player?.Dispose();
        _media?.Dispose();
        if (_pixelsHandle.IsAllocated) _pixelsHandle.Free();
        _pixels = null;
        _srv?.Dispose();    _srv    = null;
        _dynTex?.Dispose(); _dynTex = null;
        _libVlc?.Dispose();
    }
}
