using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace FFXIVTv.Windows;

public sealed partial class MainWindow
{
    private SyncManager?         _watch;
    private FurniturePinService? _pin;

    private string _watchUrlBuffer   = string.Empty;
    private string _watchQueueBuffer = string.Empty;
    private string _watchJoinBuffer  = string.Empty;
    private string _watchInviteBuffer = string.Empty;
    private string? _watchVpnBuffer;
    private string? _watchNgrokBuffer;
    private bool _watchNgrokShow;
    private string? _watchServerBuffer;
    private float   _watchSeekDrag   = -1f;

    private string _presetNameBuffer = string.Empty;
    private int     _presetIndex     = -1;
    private string  _lastActivePreset = "";
    private bool    _lockAspect      = true;
    private float   _aspect          = 16f / 9f;
    private int     _nearbyIndex     = -1;
    private double  _nearbyRefreshAt;
    private System.Collections.Generic.List<NearbyObject> _nearby = new();

    public void SetWatch(SyncManager watch, FurniturePinService pin) { _watch = watch; _pin = pin; }


    private void DrawWatchTogetherTab()
    {
        if (_watch == null) return;
        var w = _watch;

        var statusColor = w.IsConnected ? new Vector4(0.3f, 0.9f, 0.3f, 1f)
                        : w.Enabled     ? new Vector4(0.95f, 0.75f, 0.2f, 1f)
                                        : new Vector4(0.7f, 0.7f, 0.7f, 1f);
        ImGui.TextColored(statusColor, "* " + w.Status);
        if (w.Enabled)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Disconnect##watch")) { w.Disconnect(); return; }
        }
        if (!string.IsNullOrEmpty(w.LastError))
            ImGui.TextColored(new Vector4(0.95f, 0.4f, 0.4f, 1f), w.LastError);

        ImGui.Separator();

        if (w.Role == WatchRole.None)
        {
            string[] modes = { "Internet tunnel (no setup)", "Direct (UPnP / port forward)", "VPN (Radmin / ZeroTier)" };
            int mode = Math.Clamp(_config.WatchHostMode, 0, 2);
            ImGui.SetNextItemWidth(260);
            if (ImGui.Combo("Connection##hostmode", ref mode, modes, modes.Length)) { _config.WatchHostMode = mode; _config.Save(); }
            if (mode == 0)
            {
                _watchNgrokBuffer ??= _config.NgrokAuthToken;
                ImGui.SetNextItemWidth(260);
                if (ImGui.InputText("ngrok token (optional)##ngroktoken", ref _watchNgrokBuffer, 200, _watchNgrokShow ? ImGuiInputTextFlags.None : ImGuiInputTextFlags.Password)) { _config.NgrokAuthToken = _watchNgrokBuffer.Trim(); _config.Save(); }
                ImGui.SameLine();
                ImGui.Checkbox("Show##ngrokshow", ref _watchNgrokShow);
                if (_config.NgrokAuthToken.Length > 0)
                {
                    var words = _config.NgrokAuthToken.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    string tok = words.Length > 0 ? words[^1] : "";
                    bool shaped = tok.Length is >= 30 and <= 90 && tok.Contains('_') && tok.All(ch => char.IsLetterOrDigit(ch) || ch == '_');
                    if (shaped) ImGui.TextColored(new System.Numerics.Vector4(0.4f, 1f, 0.4f, 1f), $"Token looks right ({tok.Length} characters).");
                    else ImGui.TextColored(new System.Numerics.Vector4(1f, 0.6f, 0.3f, 1f), $"This does not look like an ngrok authtoken ({tok.Length} characters). Copy it again from the Your Authtoken page.");
                }
                ImGui.TextDisabled("Free account at ngrok.com. With a token, ngrok is tried first; without one, localhost.run is used.");
            }
            if (mode == 2)
            {
                _watchVpnBuffer ??= _config.WatchVpnAddress;
                ImGui.SetNextItemWidth(160);
                if (ImGui.InputText("Your VPN IP##vpnip", ref _watchVpnBuffer, 45)) { _config.WatchVpnAddress = _watchVpnBuffer.Trim(); _config.Save(); }
            }
            if (mode != 0)
            {
                ImGui.SetNextItemWidth(100);
                int hp = _config.WatchHostPort;
                if (ImGui.InputInt("Port##hostport", ref hp, 0)) { _config.WatchHostPort = Math.Clamp(hp, 1024, 65535); _config.Save(); }
            }
            if (ImGui.Button("Host a room on this PC##watchhostlocal")) w.HostLocal();
            ImGui.TextDisabled(mode == 0 ? "Outbound tunnel (ngrok with a token, otherwise localhost.run): works anywhere, no port forwarding."
                             : mode == 1 ? "Tries UPnP on your router; if that fails, forward the TCP port yourself. The code contains your public IP."
                                         : "Everyone must be on the same VPN network. The code contains your VPN address.");

            ImGui.Spacing();
            ImGui.Text("Join with an invite code");
            ImGui.SetNextItemWidth(220);
            ImGui.InputText("##watchinvite", ref _watchInviteBuffer, 96);
            ImGui.SameLine();
            bool canJoin = _watchInviteBuffer.Trim().Length >= 9;
            if (!canJoin) ImGui.BeginDisabled();
            if (ImGui.Button("Join##watchjoininvite")) w.JoinInvite(_watchInviteBuffer);
            if (!canJoin) ImGui.EndDisabled();

            ImGui.Spacing();
            if (ImGui.CollapsingHeader("Advanced: use a relay server##watchadv"))
            {
                _watchServerBuffer ??= _config.WatchServerUrl;
                ImGui.SetNextItemWidth(320);
                if (ImGui.InputText("Server URL##watchsrv", ref _watchServerBuffer, 256))
                {
                    _config.WatchServerUrl = _watchServerBuffer.Trim();
                    _config.Save();
                }
                ImGui.TextDisabled("ws:// or wss:// (your own relay-server). Default ws://localhost:8080");
                if (!w.Enabled) { if (ImGui.SmallButton("Connect##watch")) w.Connect(); }
                if (w.IsConnected)
                {
                    if (ImGui.Button("Host Room##watch")) w.CreateRoom();
                    ImGui.SameLine();
                    ImGui.SetNextItemWidth(90);
                    ImGui.InputText("##watchjoin", ref _watchJoinBuffer, 8, ImGuiInputTextFlags.CharsUppercase);
                    ImGui.SameLine();
                    bool can = _watchJoinBuffer.Trim().Length > 0;
                    if (!can) ImGui.BeginDisabled();
                    if (ImGui.Button("Join Room##watch")) w.JoinRoom(_watchJoinBuffer);
                    if (!can) ImGui.EndDisabled();
                }
            }
            return;
        }

        if (w.HostingLocally)
        {
            string invite = w.InviteCode;
            if (invite.Length == 0)
            {
                string ts = w.LocalServer.TunnelStatus;
                ImGui.TextDisabled("Opening tunnel... " + ts);
            }
            else
            {
                ImGui.Text("Invite code:");
                ImGui.SameLine();
                ImGui.TextColored(new Vector4(0.4f, 0.85f, 1f, 1f), invite);
                ImGui.SameLine();
                if (ImGui.SmallButton("Copy##invite")) ImGui.SetClipboardText(invite);
                ImGui.TextDisabled("Works over the internet with no port forwarding. Your IP is not shared.");
            }
            ImGui.Separator();
        }

        bool host = w.Role == WatchRole.Host;
        ImGui.Text($"Room: {w.RoomCode}   Role: {(host ? "Host" : "Guest")}   Members: {w.Members}");
        ImGui.SameLine();
        if (ImGui.SmallButton("Copy Code##watch")) ImGui.SetClipboardText(w.RoomCode);
        ImGui.SameLine();
        if (ImGui.SmallButton("Leave##watch")) { w.LeaveRoom(); return; }

        ImGui.Separator();

        if (host)
        {
            ImGui.SetNextItemWidth(360);
            ImGui.InputText("##watchurl", ref _watchUrlBuffer, 1024);
            ImGui.SameLine();
            bool hasUrl = _watchUrlBuffer.StartsWith("http", StringComparison.OrdinalIgnoreCase);
            if (!hasUrl) ImGui.BeginDisabled();
            if (ImGui.Button("Load##watchload")) w.HostLoadUrl(_watchUrlBuffer.Trim());
            if (!hasUrl) ImGui.EndDisabled();

            if (_sync != null)
            {
                if (ImGui.Button(_sync.IsPlaying ? "Pause##watchpp" : "Play##watchpp"))
                    w.HostSetPlaying(!_sync.IsPlaying);
                ImGui.SameLine();
                if (ImGui.Button("Skip##watchskip")) w.HostSkip();

                long len = _sync.LengthMs;
                if (len > 0)
                {
                    float cur = _watchSeekDrag >= 0 ? _watchSeekDrag : (float)(_sync.TimeMs / 1000.0);
                    float max = len / 1000f;
                    ImGui.SetNextItemWidth(-1);
                    if (ImGui.SliderFloat("##watchseek", ref cur, 0f, max, FormatTime(cur) + " / " + FormatTime(max)))
                        _watchSeekDrag = cur;
                    if (ImGui.IsItemDeactivatedAfterEdit() && _watchSeekDrag >= 0)
                    {
                        w.HostSeekSeconds(_watchSeekDrag);
                        _watchSeekDrag = -1f;
                    }
                }
            }

            bool allow = w.AllowGuestQueue;
            if (ImGui.Checkbox("Allow Guests to Queue##watchallow", ref allow)) w.SetAllowGuestQueue(allow);
        }
        else
        {
            ImGui.TextDisabled("The host controls playback. Your player follows the room (drift > 3s is corrected).");
        }

        ImGui.Separator();
        ImGui.Text($"Queue ({w.Queue.Count})");
        for (int i = 0; i < w.Queue.Count; i++)
        {
            ImGui.PushID(i);
            if (host && ImGui.SmallButton("x")) { w.QueueRemove(i); ImGui.PopID(); break; }
            if (host) ImGui.SameLine();
            ImGui.TextUnformatted($"{i + 1}. {w.Queue[i]}");
            ImGui.PopID();
        }

        if (host || w.AllowGuestQueue)
        {
            ImGui.SetNextItemWidth(360);
            ImGui.InputText("##watchqueue", ref _watchQueueBuffer, 1024);
            ImGui.SameLine();
            bool ok = _watchQueueBuffer.StartsWith("http", StringComparison.OrdinalIgnoreCase);
            if (!ok) ImGui.BeginDisabled();
            if (ImGui.Button("Add to Queue##watchqadd")) { w.QueueAdd(_watchQueueBuffer.Trim()); _watchQueueBuffer = ""; }
            if (!ok) ImGui.EndDisabled();
        }
    }

    private static string FormatTime(float seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }


    private void DrawFurnitureTab()
    {
        if (_pin == null) return;
        var pin = _config.Pin;
        var screen = _config.Screen;
        bool changed = false;

        ImGui.TextWrapped(pin.Enabled ? _pin.Status : "Not pinned. Pick a nearby housing object (or target one) to attach the screen to it.");

        if (_pin.FitMessage.Length > 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.95f, 0.8f, 0.3f, 1f));
            ImGui.TextWrapped(_pin.FitMessage);
            ImGui.PopStyleColor();
        }

        double now = ImGui.GetTime();
        if (now >= _nearbyRefreshAt) { _nearby = _pin.GetNearby(); _nearbyRefreshAt = now + 0.5; }

        string preview = _nearbyIndex >= 0 && _nearbyIndex < _nearby.Count
            ? $"{_nearby[_nearbyIndex].Anchor.Name} ({_nearby[_nearbyIndex].Distance:F1}y)" : "Select nearby furniture...";
        ImGui.SetNextItemWidth(320);
        if (ImGui.BeginCombo("##nearby", preview))
        {
            for (int i = 0; i < _nearby.Count; i++)
            {
                var n = _nearby[i];
                if (ImGui.Selectable($"{n.Anchor.Name}  -  {n.Distance:F1}y##n{i}", i == _nearbyIndex)) _nearbyIndex = i;
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        bool canPin = _nearbyIndex >= 0 && _nearbyIndex < _nearby.Count;
        if (!canPin) ImGui.BeginDisabled();
        if (ImGui.Button("Pin##furnpin")) _pin.PinTo(_nearby[_nearbyIndex].Anchor);
        if (!canPin) ImGui.EndDisabled();

        var target = _pin.CurrentTarget;
        if (ImGui.Button("Pin to Selected / Targeted##furntarget"))
        {
            if (_pin.SelectedFurniture() is { } sel) _pin.PinTo(sel);
            else if (target != null) _pin.PinTo(_pin.FromObject(target));
            else _pin.SetMessage("Nothing selected: click a furniture piece in housing edit mode first, or target an object.");
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("In housing edit mode, click a piece to select it, then press this.");
        ImGui.SameLine();
        if (!pin.Enabled) ImGui.BeginDisabled();
        if (ImGui.Button("Unpin##furnunpin")) _pin.Unpin();
        if (!pin.Enabled) ImGui.EndDisabled();
        ImGui.TextDisabled("Lists placed furniture when you are inside a house, plus nearby interactable objects. Indoor furniture only.");

        bool placePreview = _config.PlacementPreview;
        if (ImGui.Checkbox("Show screen as white while placing##placeprev", ref placePreview)) { _config.PlacementPreview = placePreview; _config.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("The screen is black when idle. Turn this on to see it clearly while you position it, then turn it off.");

        if (pin.Enabled && pin.AnchorKind == FurniturePinService.FurnitureKind)
        {
            ImGui.Separator();
            ImGui.Text("Snap to furniture surface (exact size)");
            bool autoFit = _pin.AutoFitOnPin;
            if (ImGui.Checkbox("Auto-fit when pinning##autofit", ref autoFit)) _pin.AutoFitOnPin = autoFit;
            int face = _pin.FitFace;
            ImGui.SetNextItemWidth(160);
            if (ImGui.Combo("Face##fitface", ref face, FurniturePinService.FaceNames, FurniturePinService.FaceNames.Length)) _pin.FitFace = face;
            ImGui.SameLine();
            bool flip = _pin.FitFlip;
            if (ImGui.Checkbox("Flip##fitflip", ref flip)) _pin.FitFlip = flip;
            ImGui.SameLine();
            if (ImGui.Button("Fit to furniture##fit")) { _pin.Fit(); _lockAspect = false; }
            bool comb = _pin.FitCombine;
            if (ImGui.Checkbox("Combine touching pieces##fitcomb", ref comb)) _pin.FitCombine = comb;
            if (comb)
            {
                ImGui.SameLine();
                bool same = _pin.FitSameOnly;
                if (ImGui.Checkbox("Same item only##fitsame", ref same)) _pin.FitSameOnly = same;
                float tol = _pin.FitTolerance;
                ImGui.SetNextItemWidth(160);
                if (ImGui.SliderFloat("Max gap (y)##fittol", ref tol, 0f, 2f)) _pin.FitTolerance = tol;
            }
        }

        ImGui.Separator();
        ImGui.Text("Offset from furniture (anchor-local)");
        if (!pin.Enabled) ImGui.BeginDisabled();
        var off = pin.Offset;
        if (ImGui.DragFloat3("Offset X/Y/Z##pinoff", ref off, 0.005f)) { pin.Offset = off; changed = true; }
        float pitch = pin.PitchOffset, yaw = pin.YawOffset, roll = pin.RollOffset;
        if (ImGui.SliderFloat("Pitch##pin", ref pitch, -90f, 90f)) { pin.PitchOffset = pitch; changed = true; }
        if (ImGui.SliderFloat("Yaw##pin",   ref yaw, -180f, 180f)) { pin.YawOffset   = yaw;   changed = true; }
        if (ImGui.SliderFloat("Roll##pin",  ref roll, -180f, 180f)) { pin.RollOffset = roll;  changed = true; }
        if (ImGui.Button("Straighten##pinstraight")) { _pin?.Straighten(); }
        ImGui.SameLine();
        if (ImGui.Button("Snap to surface##pinsnap")) { _pin?.SnapToSurface(); }
        ImGui.SameLine();
        ImGui.Text("Distance from surface:");
        float[] steps = { -0.10f, -0.02f, -0.005f, 0.005f, 0.02f, 0.10f };
        string[] labels = { "-10cm", "-2cm", "-5mm", "+5mm", "+2cm", "+10cm" };
        for (int i = 0; i < steps.Length; i++)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton(labels[i] + "##pinnudge"))
            {
                // Move along the screen's own normal (+ = toward the viewer / away from the furniture).
                float yr = pin.YawOffset * MathF.PI / 180f;
                pin.Offset += new Vector3(MathF.Sin(yr), 0f, MathF.Cos(yr)) * steps[i];
                changed = true;
            }
        }
        if (!pin.Enabled) ImGui.EndDisabled();
        if (!pin.Enabled) ImGui.TextDisabled("Unpinned: use the Placement tab to move the screen in world space.");

        ImGui.Separator();
        ImGui.Text("Size");
        float w = screen.Width, h = screen.Height;
        if (ImGui.Checkbox("Lock aspect##aspect", ref _lockAspect) && _lockAspect && h > 0.001f) _aspect = w / h;
        ImGui.SameLine();
        if (ImGui.SmallButton("16:9")) { _aspect = 16f / 9f; screen.Height = screen.Width / _aspect; changed = true; }
        ImGui.SameLine();
        if (ImGui.SmallButton("21:9")) { _aspect = 21f / 9f; screen.Height = screen.Width / _aspect; changed = true; }
        ImGui.SameLine();
        if (ImGui.SmallButton("4:3"))  { _aspect = 4f / 3f;  screen.Height = screen.Width / _aspect; changed = true; }
        if (ImGui.DragFloat("Width##pinw", ref w, 0.01f, 0.1f, 30f))
        {
            screen.Width = w;
            if (_lockAspect) screen.Height = w / _aspect;
            changed = true;
        }
        if (ImGui.DragFloat("Height##pinh", ref h, 0.01f, 0.1f, 20f))
        {
            screen.Height = h;
            if (_lockAspect && h > 0.001f) screen.Width = h * _aspect; else if (h > 0.001f) _aspect = screen.Width / h;
            changed = true;
        }
        float depthCm = screen.Depth * 100f;
        if (ImGui.DragFloat("Depth (cm)##pind", ref depthCm, 0.1f, 0.1f, 200f))
        {
            float newD = Math.Max(depthCm / 100f, 0.001f);
            if (pin.Enabled)
            {
                // Keep the front face where it was: the box is centred, so shift by half the change (backwards).
                float yr = pin.YawOffset * MathF.PI / 180f;
                pin.Offset -= new Vector3(MathF.Sin(yr), 0f, MathF.Cos(yr)) * ((newD - screen.Depth) * 0.5f);
            }
            screen.Depth = newD;
            changed = true;
        }
        ImGui.TextDisabled("Depth = thickness of the screen. The front face stays put; the box grows backwards into the furniture.");
        ImGui.TextDisabled("Tip: nudge Offset Z by ~0.005-0.01 toward the viewer to avoid z-fighting with a frame.");

        ImGui.Separator();
        ImGui.Text("Housing presets (saved per house, apartment or chamber room)");
        if (_pin.LocationLabelNow.Length > 0) ImGui.TextDisabled("You are in: " + _pin.LocationLabelNow);
        string[] names = _config.Presets.Select(p => $"{p.Name}  [{(p.LocationLabel.Length > 0 ? p.LocationLabel : "zone " + p.TerritoryId)}]").ToArray();
        if (_presetIndex >= names.Length) _presetIndex = -1;
        string active = _config.ActivePresetName;
        int activeIdx = string.IsNullOrEmpty(active) ? -1 : _config.Presets.FindIndex(p => p.Name == active);
        if (active != _lastActivePreset) { _lastActivePreset = active; _presetIndex = activeIdx; }
        if (activeIdx >= 0)
            ImGui.TextColored(new Vector4(0.3f, 0.9f, 0.3f, 1f), $"Current preset: {_config.Presets[activeIdx].Name}  [{(_config.Presets[activeIdx].LocationLabel.Length > 0 ? _config.Presets[activeIdx].LocationLabel : "zone " + _config.Presets[activeIdx].TerritoryId)}]");
        else
            ImGui.TextColored(new Vector4(0.95f, 0.75f, 0.2f, 1f), "Current preset: none (settings not saved as a preset)");
        ImGui.SetNextItemWidth(320);
        ImGui.Combo("##presets", ref _presetIndex, names, names.Length);
        bool hasSel = _presetIndex >= 0 && _presetIndex < _config.Presets.Count;
        ImGui.SameLine();
        if (!hasSel) ImGui.BeginDisabled();
        if (ImGui.Button("Load##preset")) _pin.LoadPreset(_config.Presets[_presetIndex]);
        ImGui.SameLine();
        if (ImGui.Button("Delete##preset")) { _pin.DeletePreset(_config.Presets[_presetIndex]); _presetIndex = -1; }
        if (!hasSel) ImGui.EndDisabled();

        ImGui.SetNextItemWidth(220);
        ImGui.InputText("Name##presetname", ref _presetNameBuffer, 64);
        ImGui.SameLine();
        if (_presetNameBuffer.Trim().Length == 0) ImGui.BeginDisabled();
        if (ImGui.Button("Save current##preset")) { _pin.SavePreset(_presetNameBuffer); _presetNameBuffer = string.Empty; }
        if (_presetNameBuffer.Trim().Length == 0) ImGui.EndDisabled();

        bool auto = _config.AutoLoadPreset;
        if (ImGui.Checkbox("Auto-load matching preset on zone entry##autopreset", ref auto))
        {
            _config.AutoLoadPreset = auto;
            changed = true;
        }

        bool hideNoPreset = _config.HideScreenWithoutPreset;
        if (ImGui.Checkbox("Hide the screen anywhere that has no saved preset##hidenopreset", ref hideNoPreset))
        {
            _config.HideScreenWithoutPreset = hideNoPreset;
            changed = true;
        }
        ImGui.TextDisabled("Always shown while hosting or joined to a Watch Together room. Turn this off to place a new screen, or save a preset to keep it here.");

        if (changed) _config.Save();
    }
}
