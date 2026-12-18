using System;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace FFXIVTv;

// While a video plays inside a housing area, the estate's orchestrion (the furniture music) is stopped so only
// the video is heard. When the video stops, ends, or you leave the house, the estate playlist is started again.
internal sealed unsafe class EstateMusicMute
{
    private const long CheckMs = 500;
    private long _next;
    private bool _muted;
    private ushort _resumeTrack;
    private int _pluginSong;          // song the Orchestrion plugin was playing before the video (0 = none)
    private bool _pluginMuted;

    public string Status { get; private set; } = "";

    public void Update(bool videoActive, bool enabled)
    {
        long now = Environment.TickCount64;
        if (now < _next) return;
        _next = now + CheckMs;

        MuteOrchestrionPlugin(videoActive && enabled);

        try
        {
            var housing = HousingManager.Instance();
            bool inHouse = housing != null && housing->CurrentTerritory != null;
            var manager = OrchestrionManager.Instance();

            if (!inHouse || manager == null)
            {
                // Leaving the house: the game picks the music of the new area by itself.
                _muted = false;
                Status = "";
                return;
            }
            if (manager->IsExecutingCommand) return;

            if (videoActive && enabled)
            {
                if (manager->Mode != OrchestrionMode.Off)
                {
                    if (!_muted) _resumeTrack = FirstTrack(manager);
                    if (manager->Mode == OrchestrionMode.Sampling) OrchestrionManager.StopSample();
                    else OrchestrionManager.StopCurrentTrack();
                    _muted = true;
                    Status = "estate music paused while the video plays";
                }
                return;
            }

            if (_muted)
            {
                _muted = false;
                Status = "";
                if (manager->Mode == OrchestrionMode.Off && _resumeTrack != 0)
                {
                    OrchestrionManager.PlayTrack(_resumeTrack);
                    Plugin.Log.Info($"[FFXIV-TV] Estate music resumed with track {_resumeTrack}");
                }
            }
        }
        catch (Exception ex) { Status = "estate music: " + ex.Message; }
    }

    // The Orchestrion plugin (the one you pick songs in) plays its own song over the zone music. While a video is
    // active its song is switched to "None" (song 1, silence) and the previous song is put back afterwards.
    public static string PluginStatus { get; private set; } = "";

    private void MuteOrchestrionPlugin(bool mute)
    {
        try
        {
            if (mute)
            {
                int current = CurrentPluginSong();
                if (current > 1)
                {
                    // Remember the first song only; later hits are the plugin (playlist, repeat) starting something again.
                    if (!_pluginMuted) { _pluginSong = current; _pluginMuted = true; _noneTries = 0; }
                    if (_noneTries < 6)
                    {
                        // First try the IPC call, afterwards the plugin's own chat command, which is what its Play button does.
                        if (_noneTries % 2 == 0) PlayPluginSong(1, false); else PlayPluginSong(1, true);
                        _noneTries++;
                    }
                    PluginStatus = _noneTries >= 6 ? $"Orchestrion song {current} would not switch to None"
                                                    : $"Switching Orchestrion song {current} to None...";
                }
                else if (_pluginMuted) { PluginStatus = "Orchestrion is on None while the video plays"; _noneTries = 0; }
                else if (PluginStatus.Length == 0 || PluginStatus.StartsWith("Orchestrion")) PluginStatus = "Orchestrion plugin: no song playing";
            }
            else if (!mute && _pluginMuted)
            {
                _pluginMuted = false;
                int song = _pluginSong; _pluginSong = 0;
                if (song > 1) { PlayPluginSong(song); PluginStatus = $"Orchestrion song {song} restored"; }
            }
        }
        catch (Exception ex)
        {
            _pluginMuted = false;
            PluginStatus = "Orchestrion plugin: " + ex.Message;
            if (!_ipcWarned) { _ipcWarned = true; Plugin.Log.Warning($"[FFXIV-TV] Orchestrion plugin control failed: {ex.Message}"); }
        }
    }
    private bool _ipcWarned;
    private int _noneTries;

    private static int CurrentPluginSong()
    {
        // Orchestrion registers Orch.CurrentSong; the exact return type differs between versions.
        try { return Plugin.PluginInterface.GetIpcSubscriber<int>("Orch.CurrentSong").InvokeFunc(); } catch { }
        try { return (int)Plugin.PluginInterface.GetIpcSubscriber<uint>("Orch.CurrentSong").InvokeFunc(); } catch { }
        return Plugin.PluginInterface.GetIpcSubscriber<ushort>("Orch.CurrentSong").InvokeFunc();
    }

    private static void PlayPluginSong(int id, bool useCommand = false)
    {
        if (!useCommand)
        {
            try { Plugin.PluginInterface.GetIpcSubscriber<int, bool>("Orch.PlaySong").InvokeFunc(id); return; } catch { }
            try { Plugin.PluginInterface.GetIpcSubscriber<int, object>("Orch.PlaySong").InvokeAction(id); return; } catch { }
        }
        Plugin.CommandManager.ProcessCommand("/porch play " + id);
    }

    private static ushort FirstTrack(OrchestrionManager* manager)
    {
        foreach (ushort id in manager->Playlist) if (id != 0) return id;
        return 0;
    }
}
