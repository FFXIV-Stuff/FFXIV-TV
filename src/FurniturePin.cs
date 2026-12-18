using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Newtonsoft.Json;

namespace FFXIVTv;

[Serializable]
public sealed class FurniturePin
{
    public bool    Enabled      { get; set; } = false;
    public uint    AnchorBaseId { get; set; }
    public int     AnchorKind   { get; set; }
    public string  AnchorName   { get; set; } = "";
    public Vector3 AnchorLastPos { get; set; }

    public Vector3 Offset      { get; set; }
    public float   PitchOffset { get; set; }
    public float   YawOffset   { get; set; }
    public float   RollOffset  { get; set; }

    public FurniturePin Clone() => JsonConvert.DeserializeObject<FurniturePin>(JsonConvert.SerializeObject(this))!;
}

[Serializable]
public sealed class ScreenPreset
{
    public string Name        { get; set; } = "";
    public ushort TerritoryId { get; set; }
    // Where the preset was saved: data centre, world, district, ward, plot, apartment/chamber room. Empty on old presets.
    public string Location      { get; set; } = "";
    public string LocationLabel { get; set; } = "";
    public FurniturePin Pin   { get; set; } = new FurniturePin();

    public Vector3 Center { get; set; }
    public float   Yaw    { get; set; }
    public float   Pitch  { get; set; }
    public float   Roll   { get; set; }
    public float   Width  { get; set; } = 4f;
    public float   Height { get; set; } = 2.25f;
    public float   Depth  { get; set; } = 0.01f;
}

public readonly record struct AnchorPose(uint BaseId, int Kind, string Name, Vector3 Pos, float RotRad);
public readonly record struct NearbyObject(AnchorPose Anchor, float Distance);

// Must be called from the framework thread (Update), game memory / IObjectTable are not thread-safe.
public sealed unsafe class FurniturePinService : IDisposable
{
    public const int FurnitureKind = -1;

    private readonly Configuration  _config;
    private readonly IObjectTable   _objects;
    private readonly ITargetManager _targets;
    private readonly IClientState   _clientState;
    private readonly IDataManager   _data;
    private readonly Dictionary<uint, string> _nameCache = new();

    private int _cachedSlot = -1;
    private IGameObject? _cachedObj;
    private int _frame;
    private string? _lastLocation;
    private long _locationPoll;

    // Key of the place the player is in right now (null while housing data is still loading). Updated twice a second.
    public string? LocationNow { get; private set; }
    public string LocationLabelNow { get; private set; } = "";
    public bool InHousing => LocationNow != null && !LocationNow.StartsWith("t:");

    // Every place needs its own saved preset before the screen shows (unless the player turned the hiding off).
    public bool NeedsPreset => LocationNow != null;

    public string Status { get; private set; } = "Not pinned";

    public bool   AutoFitOnPin  { get; set; } = true;
    public int    FitFace       { get => _fitFace; set => _fitFace = Math.Clamp(value, 0, 3); }
    private int _fitFace = 0;
    public bool   FitFlip       { get; set; }
    public bool   FitCombine    { get; set; } = true;
    public bool   FitSameOnly   { get; set; }
    public float  FitTolerance  { get; set; } = 0.3f;
    public string FitMessage    { get; private set; } = "";

    // Casts collision rays only across the screen's own footprint (so mantles/frames outside it are
    // ignored) and uses the median hit, which makes it robust to small protrusions.
    // In layout mode the game keeps the selected/hovered item in a "housing layout" struct hanging off
    // LayoutWorld (same data RemakePlace reads). Offsets differ between game builds, so we scan for a
    // struct whose Hover/Active pointers lead to an object that matches a placed furniture position.

    public AnchorPose? LastSelectedFurniture { get; private set; }
    private double _lastSelectedAt;
    private static int _layoutOffset = -1;

    private AnchorPose? ReadSelectedFurniture()
    {
        var lw = FFXIVClientStructs.FFXIV.Client.LayoutEngine.LayoutWorld.Instance();
        if (lw == null) return null;
        List<NearbyObject>? furn = null;
        AnchorPose? Match(nint obj)
        {
            if (!Readable(obj + 0x50, 12)) return null;
            var pos = *(Vector3*)(obj + 0x50);
            if (!float.IsFinite(pos.X + pos.Y + pos.Z) || pos == Vector3.Zero) return null;
            furn ??= GetNearby(300f, 700, includeObjects: false);
            AnchorPose? best = null; float bd = 0.6f;
            foreach (var n in furn)
            {
                float d = Vector3.Distance(n.Anchor.Pos, pos);
                if (d < bd) { bd = d; best = n.Anchor; }
            }
            return best;
        }
        AnchorPose? TryOffset(int off)
        {
            nint hs = *(nint*)((nint)lw + off);
            if (!Readable(hs, 0x28)) return null;
            int mode = *(int*)hs;
            if (mode < 0 || mode > 8) return null;
            for (int pi = 0; pi < 2; pi++)
            {
                nint it = *(nint*)(hs + (pi == 0 ? 0x18 : 0x10));
                if (it == 0 || !Readable(it, 0x70)) continue;
                if (Match(it) is { } m) return m;
            }
            return null;
        }
        if (_layoutOffset >= 0 && Readable((nint)lw, _layoutOffset + 8) && TryOffset(_layoutOffset) is { } cached) return cached;
        for (int off = 0x20; off <= 0xA0; off += 8)
        {
            if (!Readable((nint)lw, off + 8)) break;
            if (TryOffset(off) is { } f) { _layoutOffset = off; return f; }
        }
        return null;
    }

    private void TrackSelection()
    {
        try
        {
            if (ReadSelectedFurniture() is { } sel)
            {
                LastSelectedFurniture = sel;
                _lastSelectedAt = Environment.TickCount64 / 1000.0;
            }
        }
        catch (Exception ex) { if (!_selErr) { _selErr = true; Plugin.Log.Warning($"[FFXIV-TV] selection read failed: {ex.Message}"); } }
    }
    private bool _selErr;
    private string? _pinnedName;
    private string _pinnedText = "";
    private long _lastSelPoll;

    public AnchorPose? SelectedFurniture()
    {
        TrackSelection();
        if (LastSelectedFurniture is { } l && Environment.TickCount64 / 1000.0 - _lastSelectedAt < 60) return l;
        return null;
    }

    public bool SnapToSurface()
    {
        string m; bool ok = false;
        try
        {
            var pin = _config.Pin; var sc = _config.Screen;
            var anchor = pin.Enabled ? ResolveAnchor(pin) : null;
            if (anchor is not { } a) { m = "Pin the screen to a furniture piece first."; goto done; }

            float yr = sc.YawDegrees * MathF.PI / 180f;
            var n = new Vector3(MathF.Sin(yr), 0f, MathF.Cos(yr));
            var right = new Vector3(MathF.Cos(yr), 0f, -MathF.Sin(yr));
            var up = Vector3.UnitY;
            const float lead = 1.2f;
            var ss = new List<float>();
            int shots = 0;
            for (int iu = 0; iu < 9; iu++) for (int iv = 0; iv < 5; iv++)
            {
                float u = (iu / 8f - 0.5f) * 0.8f * sc.Width, v = (iv / 4f - 0.5f) * 0.8f * sc.Height;
                var origin = sc.Center + right * u + up * v + n * lead;
                shots++;
                FFXIVClientStructs.FFXIV.Common.Component.BGCollision.RaycastHit hit = default;
                if (!FFXIVClientStructs.FFXIV.Common.Component.BGCollision.BGCollisionModule.RaycastMaterialFilter(Cs(origin), Cs(-n), out hit, 2f * lead)) continue;
                var hp = new Vector3(hit.Point.X, hit.Point.Y, hit.Point.Z);
                if (!float.IsFinite(hp.X + hp.Y + hp.Z)) continue;
                float sdist = lead - Vector3.Distance(origin, hp);   // + = surface is in front of the screen centre plane
                if (sdist < -0.6f || sdist > 0.6f) continue;
                ss.Add(sdist);
            }
            if (ss.Count < 5) { m = $"Snap: only {ss.Count}/{shots} rays found a surface near the screen. Try the nudge buttons."; goto done; }
            ss.Sort();
            float med = ss[ss.Count / 2];
            float delta = med + 0.015f;
            var local = Vector3.Transform(n * delta, Matrix4x4.CreateRotationY(-a.RotRad));
            pin.Offset += local;
            _config.Save();
            ok = true;
            m = $"Snapped to surface: moved {(delta * 100f):0.0} cm ({ss.Count}/{shots} rays)";
        }
        catch (Exception ex) { m = $"Snap error: {ex.Message}"; Plugin.Log.Error(ex, "[FFXIV-TV] Snap threw"); }
        done:
        FitMessage = m;
        return ok;
    }

    public void Straighten()
    {
        var pin = _config.Pin;
        pin.PitchOffset = 0f;
        pin.RollOffset  = 0f;
        float y = MathF.Round(pin.YawOffset / 90f) * 90f;
        y = ((y + 180f) % 360f + 360f) % 360f - 180f;   // keep within -180..180 (+180 stays 180)
        if (y == -180f) y = 180f;
        pin.YawOffset = y;
        _config.Save();
        FitMessage = $"Straightened: pitch 0, roll 0, yaw {y:0}deg (relative to the furniture).";
    }

    public void SetMessage(string m) => FitMessage = m;

    public bool Fit()
    {
        bool ok;
        string m;
        try { ok = TryFitToFurniture(FitFace, FitFlip, FitCombine, FitTolerance, FitSameOnly, out m); }
        catch (Exception ex) { ok = false; m = $"Fit error: {ex.Message}"; Plugin.Log.Error(ex, "[FFXIV-TV] Fit threw"); }
        FitMessage = m;
        if (ok) Plugin.Log.Info($"[FFXIV-TV] {m}");
        return ok;
    }

    public FurniturePinService(Configuration config, IObjectTable objects, ITargetManager targets,
                               IClientState clientState, IDataManager data)
    {
        _config = config; _objects = objects; _targets = targets; _clientState = clientState; _data = data;
        _clientState.TerritoryChanged += OnTerritoryChanged;
    }

    public void Dispose() => _clientState.TerritoryChanged -= OnTerritoryChanged;


    private static float YawDeg(float rad) => rad * (180f / MathF.PI);

    private static Vector3 LocalToWorld(Vector3 anchorPos, float anchorYawRad, Vector3 local) =>
        anchorPos + Vector3.Transform(local, Matrix4x4.CreateRotationY(anchorYawRad));

    private static Vector3 WorldToLocal(Vector3 anchorPos, float anchorYawRad, Vector3 world) =>
        Vector3.Transform(world - anchorPos, Matrix4x4.CreateRotationY(-anchorYawRad));


    private static HousingFurnitureManager* FurnitureManager()
    {
        var hm = HousingManager.Instance();
        if (hm == null || !hm->IsInside()) return null;
        return hm->GetFurnitureManager();
    }

    // Sheet row ids are offset (e.g. HousingFurniture rows start at 0x30000), while the in-game
    // furniture Id carries the entry in its low 16 bits. Index each sheet by (RowId & 0xFFFF).
    private Dictionary<uint, string>? _furnitureNames, _yardNames;

    private static Dictionary<uint, string> BuildNames<T>(Lumina.Excel.ExcelSheet<T> sheet, Func<T, string?> name)
        where T : struct, Lumina.Excel.IExcelRow<T>
    {
        var d = new Dictionary<uint, string>();
        foreach (var row in sheet)
        {
            string? n = null;
            try { n = name(row); } catch { }
            if (!string.IsNullOrWhiteSpace(n)) d[row.RowId & 0xFFFF] = n!;
        }
        return d;
    }

    // Furniture Id is a HousingObjectId: low 16 bits = entry, high 16 bits = type
    // (1 = indoor furniture -> HousingFurniture sheet, 2 = outdoor -> HousingYardObject sheet).
    private string FurnitureName(uint id)
    {
        if (_nameCache.TryGetValue(id, out var n)) return n;
        uint entry = id & 0xFFFF, type = id >> 16;
        try
        {
            if (type == 2)
            {
                _yardNames ??= BuildNames(_data.GetExcelSheet<Lumina.Excel.Sheets.HousingYardObject>()!, r => r.Item.ValueNullable?.Name.ToString());
                if (_yardNames.TryGetValue(entry, out var yn)) return _nameCache[id] = yn;
            }
            else
            {
                _furnitureNames ??= BuildNames(_data.GetExcelSheet<Lumina.Excel.Sheets.HousingFurniture>()!, r => r.Item.ValueNullable?.Name.ToString());
                if (_furnitureNames.TryGetValue(entry, out var fn)) return _nameCache[id] = fn;
            }
        }
        catch (Exception ex) { Plugin.Log.Warning($"[FFXIV-TV] furniture name lookup failed: {ex.Message}"); }
        return _nameCache[id] = $"Furniture #{id}";
    }

    public AnchorPose FromObject(IGameObject o) =>
        new(o.BaseId, (int)o.ObjectKind, string.IsNullOrWhiteSpace(o.Name.TextValue) ? $"(unnamed #{o.BaseId})" : o.Name.TextValue,
            o.Position, o.Rotation);


    public List<NearbyObject> GetNearby(float maxDistance = 40f, int max = 80, bool includeObjects = true)
    {
        var list = new List<NearbyObject>();
        var player = _objects.LocalPlayer;
        if (player == null) return list;
        var pp = player.Position;

        var fm = FurnitureManager();
        if (fm != null)
        {
            var mem = fm->FurnitureMemory;
            for (int i = 0; i < mem.Length; i++)
            {
                ref var f = ref mem[i];
                if (f.Id == 0) continue;
                float d = Vector3.Distance(f.Position, pp);
                if (d > maxDistance) continue;
                list.Add(new NearbyObject(new AnchorPose(f.Id, FurnitureKind, FurnitureName(f.Id), f.Position, f.Rotation), d));
            }
        }

        if (includeObjects)
        {
            foreach (var o in _objects)
            {
                if (o == null || o.ObjectKind != ObjectKind.EventObj) continue;
                float d = Vector3.Distance(o.Position, pp);
                if (d <= maxDistance) list.Add(new NearbyObject(FromObject(o), d));
            }
        }
        list.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        if (list.Count > max) list.RemoveRange(max, list.Count - max);
        return list;
    }

    public IGameObject? CurrentTarget => _targets.Target;


    public void PinTo(AnchorPose a)
    {
        var s = _config.Screen;
        var pin = _config.Pin;
        pin.AnchorBaseId  = a.BaseId;
        pin.AnchorKind    = a.Kind;
        pin.AnchorName    = a.Name;
        pin.AnchorLastPos = a.Pos;
        pin.Offset        = WorldToLocal(a.Pos, a.RotRad, s.Center);
        pin.YawOffset     = s.YawDegrees - YawDeg(a.RotRad);
        pin.PitchOffset   = s.PitchDegrees;
        pin.RollOffset    = s.RollDegrees;
        pin.Enabled       = true;
        _cachedSlot = -1; _cachedObj = null;
        _config.Save();
        // Furniture pins snap onto the piece (and any touching pieces) straight away.
        if (AutoFitOnPin && a.Kind == FurnitureKind) Fit();
    }

    public void Unpin()
    {
        _config.Pin.Enabled = false;
        _cachedSlot = -1; _cachedObj = null;
        Status = "Not pinned";
        _config.Save();
    }


    public static readonly string[] FaceNames =
        { "Front (+Z)", "Back (-Z)", "Right (+X)", "Left (-X)" };

    private Vector3? ViewerPosition()
    {
        var cm = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if (cm != null && cm->CurrentCamera != null) return cm->CurrentCamera->Position;
        return _objects.LocalPlayer?.Position;
    }

    private struct Box { public Vector3 Center; public Vector3[] Ax; public Vector3 Half; public uint BaseId; }

    // The DrawObject pointer offset inside housing objects has moved between game builds
    // (ClientStructs: 0x100, ReMakePlace: 0x108). Try the standard field/method first, then a few
    // nearby slots. A candidate is only used if its memory is readable and its scene position
    // (offset 0x50) matches the game object's position, so a wrong guess cannot crash the game.

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MemInfo
    {
        public nint BaseAddress, AllocationBase; public uint AllocationProtect, Pad1;
        public nuint RegionSize; public uint State, Protect, Type, Pad2;
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern nuint VirtualQuery(nint address, out MemInfo info, nuint length);

    private static bool Readable(nint addr, int size)
    {
        if (addr < 0x10000) return false;
        if (VirtualQuery(addr, out var mi, (nuint)System.Runtime.InteropServices.Marshal.SizeOf<MemInfo>()) == 0) return false;
        const uint Commit = 0x1000, NoAccess = 0x01, Guard = 0x100;
        if (mi.State != Commit || (mi.Protect & (NoAccess | Guard)) != 0) return false;
        return (long)addr + size <= (long)mi.BaseAddress + (long)mi.RegionSize;
    }

    private static int _drawOffset = -1;

    private static FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject* FindDrawObject(
        FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject* o)
    {
        bool Plausible(nint p)
        {
            if (!Readable(p, 0x70)) return false;
            var pos = *(Vector3*)(p + 0x50);
            return float.IsFinite(pos.X + pos.Y + pos.Z)
                   && new Vector2(pos.X - o->Position.X, pos.Z - o->Position.Z).Length() < 1.5f;
        }

        var d = o->DrawObject;
        if (d != null && Plausible((nint)d)) return d;

        if (_drawOffset >= 0 && Readable((nint)o + _drawOffset, 8))
        {
            var p = *(nint*)((nint)o + _drawOffset);
            if (Plausible(p)) return (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)p;
        }
        foreach (int off in new[] { 0x100, 0x108, 0xF8, 0x110, 0x118, 0xF0 })
        {
            if (!Readable((nint)o + off, 8)) continue;
            var p = *(nint*)((nint)o + off);
            if (Plausible(p)) { _drawOffset = off; return (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)p; }
        }
        return null;
    }

    private static int _dbgNoDraw, _dbgNoSphere, _dbgProbed, _dbgProbeFail;
    private static string _dbgSample = "";

    private struct Cand { public nint O; public Vector3 C; public float R; public float Dxz; public uint BaseId; }

    // Bounding sphere of a furniture piece's draw object. In this game build the slot that
    // ClientStructs names ComputeAxisAlignedBounds returns a sphere (centre xyz, radius w).
    private static bool TrySphere(FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject* o, out Vector3 c, out float r)
    {
        c = default; r = 0;
        if (o == null) return false;
        var draw = FindDrawObject(o);
        if (draw == null) { _dbgNoDraw++; return false; }
        float* buf = stackalloc float[48];
        for (int k = 0; k < 48; k++) buf[k] = 0;
        draw->ComputeAxisAlignedBounds((FFXIVClientStructs.FFXIV.Common.Math.AxisAlignedBounds*)buf);
        c = new Vector3(buf[0], buf[1], buf[2]); r = buf[3];
        var p = new Vector3(o->Position.X, o->Position.Y, o->Position.Z);
        if (!(r > 0.05f && r < 50f) || !float.IsFinite(c.X + c.Y + c.Z) || Vector3.Distance(c, p) > r + 2f)
        { _dbgNoSphere++; return false; }
        return true;
    }

    private static FFXIVClientStructs.FFXIV.Common.Math.Vector3 Cs(Vector3 v) => new(v.X, v.Y, v.Z);

    // Measures a piece with the game's collision raycast: a grid of rays fired from outside the piece's
    // bounding sphere along its own axes. The outermost hit on each side is that side's surface, so the
    // result follows the real collision silhouette. Sides with no hit fall back to the sphere.
    private static bool ProbeBox(FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject* o, Vector3 c, float r, out Box box, out string note)
    {
        box = default; note = "";
        var fw = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance();
        var bg = fw == null ? null : fw->BGCollisionModule;
        if (bg == null) { note = "no collision module"; return false; }

        var rot = Matrix4x4.CreateRotationY(o->Rotation);
        var axs = new[] { Vector3.Transform(Vector3.UnitX, rot), Vector3.UnitY, Vector3.Transform(Vector3.UnitZ, rot) };
        var mn = new float[3]; var mx = new float[3];
        var hasMn = new bool[3]; var hasMx = new bool[3];
        const int N = 9;
        float span = r * 0.95f;
        int hits = 0, shots = 0;
        for (int a = 0; a < 3; a++)
        {
            int u = (a + 1) % 3, v = (a + 2) % 3;
            for (int sg = -1; sg <= 1; sg += 2)
            {
                var d = axs[a] * sg;
                for (int iu = 0; iu < N; iu++) for (int iv = 0; iv < N; iv++)
                {
                    float ou = (iu / (float)(N - 1) * 2f - 1f) * span, ov = (iv / (float)(N - 1) * 2f - 1f) * span;
                    var origin = c + d * (r + 0.3f) + axs[u] * ou + axs[v] * ov;
                    shots++;
                    FFXIVClientStructs.FFXIV.Common.Component.BGCollision.RaycastHit hit = default;
                    if (!FFXIVClientStructs.FFXIV.Common.Component.BGCollision.BGCollisionModule.RaycastMaterialFilter(Cs(origin), Cs(-d), out hit, 2f * r + 0.6f)) continue;
                    var hp = new Vector3(hit.Point.X, hit.Point.Y, hit.Point.Z);
                    if (!float.IsFinite(hp.X + hp.Y + hp.Z) || Vector3.Distance(hp, c) > r + 0.15f) continue;
                    hits++;
                    float t = Vector3.Dot(hp - c, axs[a]);
                    if (sg > 0) { if (!hasMx[a] || t > mx[a]) { mx[a] = t; hasMx[a] = true; } }
                    else        { if (!hasMn[a] || t < mn[a]) { mn[a] = t; hasMn[a] = true; } }
                }
            }
        }
        int fallbacks = 0;
        for (int a = 0; a < 3; a++)
        {
            if (!hasMx[a]) { mx[a] = r; fallbacks++; }
            if (!hasMn[a])
            {
                // Base of a piece usually sits at its origin height.
                mn[a] = a == 1 ? Math.Min(-0.05f, o->Position.Y - c.Y) : -r;
                fallbacks++;
            }
        }
        note = $"hits {hits}/{shots}, fallbackSides={fallbacks}, ext=({mn[0]:F2}..{mx[0]:F2}, {mn[1]:F2}..{mx[1]:F2}, {mn[2]:F2}..{mx[2]:F2})";
        if (hits < 4) return false;
        if (mx[0] - mn[0] < 0.02f || mx[1] - mn[1] < 0.02f || mx[2] - mn[2] < 0.02f) return false;

        var mid = new Vector3((mn[0] + mx[0]) * 0.5f, (mn[1] + mx[1]) * 0.5f, (mn[2] + mx[2]) * 0.5f);
        box = new Box
        {
            Center = c + axs[0] * mid.X + axs[1] * mid.Y + axs[2] * mid.Z,
            Ax = axs,
            Half = new Vector3((mx[0] - mn[0]) * 0.5f, (mx[1] - mn[1]) * 0.5f, (mx[2] - mn[2]) * 0.5f),
            BaseId = o->BaseId,
        };
        return true;
    }

    private static void Project(in Box frame, in Box b, out Vector3 min, out Vector3 max)
    {
        min = new Vector3(float.MaxValue); max = new Vector3(float.MinValue);
        for (int sx = -1; sx <= 1; sx += 2) for (int sy = -1; sy <= 1; sy += 2) for (int sz = -1; sz <= 1; sz += 2)
        {
            var corner = b.Center + b.Ax[0] * (sx * b.Half.X) + b.Ax[1] * (sy * b.Half.Y) + b.Ax[2] * (sz * b.Half.Z) - frame.Center;
            var l = new Vector3(Vector3.Dot(corner, frame.Ax[0]), Vector3.Dot(corner, frame.Ax[1]), Vector3.Dot(corner, frame.Ax[2]));
            min = Vector3.Min(min, l); max = Vector3.Max(max, l);
        }
    }

    // Merges pieces within the tolerance of the anchor (chained) into one box first.
    // Use FitFace if the picture ends up facing into the furniture.
    public bool TryFitToFurniture(int face, bool flip, bool combine, float tolerance, bool sameItemOnly, out string message)
    {
        message = "";
        var pin = _config.Pin;
        if (!pin.Enabled || pin.AnchorKind != FurnitureKind) { message = "Pin the screen to a furniture piece first."; return false; }
        var fm = FurnitureManager();
        if (fm == null) { message = "Not inside a house."; return false; }
        if (ResolveFurniture(pin) is not { } a) { message = "Anchor not found."; return false; }

        var objs = fm->ObjectManager.ObjectArray.Objects;
        var cands = new List<Cand>();
        int nonNull = 0; float nearest = float.MaxValue;
        _dbgNoDraw = _dbgNoSphere = _dbgProbed = _dbgProbeFail = 0; _dbgSample = "";
        int anchorIdx = -1; float bestD = 1.5f;
        for (int i = 0; i < objs.Length; i++)
        {
            var o = objs[i].Value;
            if (o == null) continue;
            nonNull++;
            // Horizontal distance: the object's origin and the stored furniture position can differ in height.
            float dxz = new Vector2(o->Position.X - a.Pos.X, o->Position.Z - a.Pos.Z).Length();
            nearest = Math.Min(nearest, dxz);
            if (dxz > 12f) continue;
            if (!TrySphere(o, out var sc, out var sr)) continue;
            cands.Add(new Cand { O = (nint)o, C = sc, R = sr, Dxz = dxz, BaseId = o->BaseId });
            if (dxz < bestD) { bestD = dxz; anchorIdx = cands.Count - 1; }
        }
        if (anchorIdx < 0)
        {
            message = $"No bounding sphere: {nonNull} live objects, nearest {(nearest == float.MaxValue ? "n/a" : nearest.ToString("F2"))}y. noDraw={_dbgNoDraw} badSphere={_dbgNoSphere}";
            Plugin.Log.Warning($"[FFXIV-TV] Fit failed: {message}");
            return false;
        }

        var probed = new Dictionary<nint, Box?>();
        Box? Probe(Cand c)
        {
            if (probed.TryGetValue(c.O, out var cached)) return cached;
            _dbgProbed++;
            var ok = ProbeBox((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)c.O, c.C, c.R, out var bx, out var note);
            if (c.Dxz < 1.5f && _dbgSample.Length < 400) _dbgSample += " " + note;
            if (!ok) _dbgProbeFail++;
            return probed[c.O] = ok ? bx : null;
        }

        var ac = cands[anchorIdx];
        if (Probe(ac) is not { } anchorBox)
        {
            message = $"Collision probe failed for the piece: {_dbgSample}";
            Plugin.Log.Warning($"[FFXIV-TV] Fit failed: {message}");
            return false;
        }

        var frame = anchorBox;
        Project(frame, anchorBox, out var umin, out var umax);
        int merged = 1;
        if (combine)
        {
            var used = new HashSet<nint> { ac.O };
            bool grew = true;
            while (grew)
            {
                grew = false;
                var ucenter = frame.Center + frame.Ax[0] * ((umin.X + umax.X) * 0.5f) + frame.Ax[1] * ((umin.Y + umax.Y) * 0.5f) + frame.Ax[2] * ((umin.Z + umax.Z) * 0.5f);
                float urad = (umax - umin).Length() * 0.5f;
                foreach (var c in cands)
                {
                    if (used.Contains(c.O)) continue;
                    if (sameItemOnly && c.BaseId != ac.BaseId) continue;
                    if (Vector3.Distance(c.C, ucenter) > c.R + urad + tolerance + 0.2f) continue;
                    if (Probe(c) is not { } b) { used.Add(c.O); continue; }
                    Project(frame, b, out var bmin, out var bmax);
                    var gap = Vector3.Max(Vector3.Zero, Vector3.Max(bmin - umax, umin - bmax));
                    used.Add(c.O);
                    if (gap.Length() <= tolerance)
                    {
                        umin = Vector3.Min(umin, bmin); umax = Vector3.Max(umax, bmax);
                        merged++; grew = true;
                        break;
                    }
                }
            }
        }

        var mid  = (umin + umax) * 0.5f;
        var half = (umax - umin) * 0.5f;
        var center = frame.Center + frame.Ax[0] * mid.X + frame.Ax[1] * mid.Y + frame.Ax[2] * mid.Z;

        // The facing direction comes only from the furniture itself (never the player or camera).
        if (face < 0 || face > 3) face = 0;

        int n = face < 2 ? 2 : 0, t = face < 2 ? 0 : 2;
        float sign = (face % 2 == 0) ? 1f : -1f;
        float hn = n == 0 ? half.X : half.Z, ht = t == 0 ? half.X : half.Z;
        var normal = frame.Ax[n] * sign;
        var pos = center + normal * (hn + 0.012f);   // 12mm off the surface: avoids clipping into the furniture
        float width = 2f * ht, height = 2f * half.Y;
        float yawDeg = MathF.Atan2(normal.X, normal.Z) * (180f / MathF.PI) + (flip ? 180f : 0f);

        pin.Offset      = WorldToLocal(a.Pos, a.RotRad, pos);
        pin.YawOffset   = yawDeg - YawDeg(a.RotRad);
        pin.PitchOffset = 0f;
        pin.RollOffset  = 0f;
        _config.Screen.Width  = width;
        _config.Screen.Height = height;
        _config.Save();
        message = $"Fitted to {FaceNames[face]} of {merged} piece(s): {width:F2} x {height:F2} yalms" + $" [collision probe: {_dbgProbed} piece(s)]";
        return true;
    }


    // Housing: data centre, world, district, ward, plot, division, room and interior type, so every house, apartment
    // and chamber room gets its own key. Anywhere else the territory alone is the key.
    private string? ComputeLocation(out string label)
    {
        label = "";
        ushort zone = (ushort)_clientState.TerritoryType;
        var hm = FFXIVClientStructs.FFXIV.Client.Game.HousingManager.Instance();
        if (hm == null || hm->CurrentTerritory == null) { label = $"zone {zone}"; return $"t:{zone}"; }

        int ward, plot, division, room; ushort district, world; bool apartment = false;
        if (hm->IsInside())
        {
            var id = hm->GetCurrentIndoorHouseId();
            ward = id.WardIndex; plot = id.PlotIndex; division = id.ApartmentDivision; room = id.RoomNumber;
            district = id.TerritoryTypeId; world = id.WorldId; apartment = id.IsApartment;
        }
        else
        {
            ward = hm->GetCurrentWard(); plot = hm->GetCurrentPlot(); division = hm->GetCurrentDivision(); room = hm->GetCurrentRoom();
            district = zone; world = 0;
        }
        if (ward < 0 || ward > 60) return null;    // housing data not loaded yet
        var player = _objects.LocalPlayer;
        if (world == 0 && player != null) world = (ushort)player.CurrentWorld.RowId;
        if (world == 0) return null;

        uint dc = 0; string worldName = "world " + world;
        var row = _data.GetExcelSheet<Lumina.Excel.Sheets.World>()?.GetRowOrDefault(world);
        if (row is { } w) { dc = w.DataCenter.RowId; worldName = w.Name.ToString(); }

        string districtName = district == 0 ? "unknown district" : "district " + district;
        var terr = district == 0 ? null : _data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()?.GetRowOrDefault(district);
        if (terr is { } tr && tr.PlaceName.ValueNullable is { } pn) districtName = pn.Name.ToString();

        string where = $"{worldName}, {districtName}, ward {ward + 1}";
        label = apartment ? $"{where}, apartment {room}"
              : room > 0 ? $"{where}, plot {plot + 1}, room {room}"
              : $"{where}, plot {plot + 1}";
        return $"{dc}:{world}:{district}:{ward}:{(apartment ? -1 : plot)}:{division}:{room}:{zone}";
    }

    public ScreenPreset? FindPreset(string location)
    {
        bool housing = !location.StartsWith("t:");
        ushort zone = (ushort)_clientState.TerritoryType;
        foreach (var p in _config.Presets)
        {
            if (p.Location.Length > 0) { if (p.Location == location) return p; }
            else if (!housing && p.TerritoryId == zone) return p;      // old preset: only for non-housing zones
        }
        return null;
    }

    private void RefreshLocation()
    {
        try { LocationNow = ComputeLocation(out var label); LocationLabelNow = label; }
        catch { LocationNow = null; }
    }

    public void SavePreset(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        var s = _config.Screen;
        var preset = new ScreenPreset
        {
            Name = name.Trim(), TerritoryId = (ushort)_clientState.TerritoryType, Pin = _config.Pin.Clone(),
            Location = LocationNow ?? "", LocationLabel = LocationLabelNow,
            Center = s.Center, Yaw = s.YawDegrees, Pitch = s.PitchDegrees, Roll = s.RollDegrees,
            Width = s.Width, Height = s.Height, Depth = s.Depth,
        };
        // Same place replaces the preset; an old preset (no location) with the same name is adopted by this place.
        int i = _config.Presets.FindIndex(p => (preset.Location.Length > 0 && p.Location == preset.Location)
                                             || (p.Location.Length == 0 && p.Name.Equals(preset.Name, StringComparison.OrdinalIgnoreCase)));
        if (i >= 0) _config.Presets[i] = preset; else _config.Presets.Add(preset);
        _config.ActivePresetName = preset.Name;
        _config.Save();
    }

    public void LoadPreset(ScreenPreset p)
    {
        var s = _config.Screen;
        s.Center = p.Center; s.YawDegrees = p.Yaw; s.PitchDegrees = p.Pitch; s.RollDegrees = p.Roll;
        s.Width = p.Width; s.Height = p.Height; s.Depth = p.Depth > 0 ? p.Depth : 0.01f;
        _config.ActivePresetName = p.Name;
        _config.Pin = p.Pin.Clone();
        _cachedSlot = -1; _cachedObj = null;
        _config.Save();
    }

    public void DeletePreset(ScreenPreset p)
    {
        _config.Presets.Remove(p);
        if (_config.ActivePresetName == p.Name) _config.ActivePresetName = "";
        _config.Save();
    }

    private void OnTerritoryChanged(uint territory)
    {
        _cachedSlot = -1; _cachedObj = null;
        _lastLocation = null; LocationNow = null;   // re-read the place once the new area has loaded
    }


    public void Update()
    {
        _frame++;

        if (Environment.TickCount64 - _locationPoll > 500)
        {
            _locationPoll = Environment.TickCount64;
            RefreshLocation();
            if (LocationNow is { } loc && loc != _lastLocation && _objects.LocalPlayer != null)
            {
                _lastLocation = loc;
                if (_config.AutoLoadPreset)
                {
                    var preset = FindPreset(loc);
                    if (preset != null)
                    {
                        LoadPreset(preset);
                        Plugin.Log.Info($"[FFXIV-TV] Auto-loaded preset '{preset.Name}' for {LocationLabelNow}");
                    }
                    else _config.ActivePresetName = "";
                }
            }
        }

        if (Environment.TickCount64 - _lastSelPoll > 100) { _lastSelPoll = Environment.TickCount64; TrackSelection(); }

        var pin = _config.Pin;
        if (!pin.Enabled) return;

        var anchor = ResolveAnchor(pin);
        if (anchor is not { } a)
        {
            Status = $"Anchor '{pin.AnchorName}' not found  -  using fallback position";
            return;
        }

        var s = _config.Screen;
        s.Center       = LocalToWorld(a.Pos, a.RotRad, pin.Offset);
        s.YawDegrees   = YawDeg(a.RotRad) + pin.YawOffset;
        s.PitchDegrees = pin.PitchOffset;
        s.RollDegrees  = pin.RollOffset;
        pin.AnchorLastPos = a.Pos;
        if (!ReferenceEquals(_pinnedName, pin.AnchorName)) { _pinnedName = pin.AnchorName; _pinnedText = $"Pinned to {pin.AnchorName}"; }
        Status = _pinnedText;
    }

    private AnchorPose? ResolveAnchor(FurniturePin pin)
    {
        if (pin.AnchorKind == FurnitureKind) return ResolveFurniture(pin);

        if (_cachedObj != null && _cachedObj.IsValid() && _cachedObj.BaseId == pin.AnchorBaseId
            && (int)_cachedObj.ObjectKind == pin.AnchorKind)
            return FromObject(_cachedObj);

        _cachedObj = null;
        if (_frame % 30 != 0 && Status.StartsWith("Anchor")) return null;
        float best = float.MaxValue;
        foreach (var o in _objects)
        {
            if (o == null || o.BaseId != pin.AnchorBaseId || (int)o.ObjectKind != pin.AnchorKind) continue;
            float d = Vector3.DistanceSquared(o.Position, pin.AnchorLastPos);
            if (d < best) { best = d; _cachedObj = o; }
        }
        return _cachedObj != null ? FromObject(_cachedObj) : null;
    }

    private AnchorPose? ResolveFurniture(FurniturePin pin)
    {
        var fm = FurnitureManager();
        if (fm == null) { _cachedSlot = -1; return null; }
        var mem = fm->FurnitureMemory;

        // Fast path: same memory slot still holds the same piece (also true while it is being moved).
        if (_cachedSlot >= 0 && _cachedSlot < mem.Length && mem[_cachedSlot].Id == pin.AnchorBaseId)
            return new AnchorPose(pin.AnchorBaseId, FurnitureKind, pin.AnchorName, mem[_cachedSlot].Position, mem[_cachedSlot].Rotation);

        _cachedSlot = -1;
        if (_frame % 15 != 0 && Status.StartsWith("Anchor")) return null;
        float best = float.MaxValue;
        for (int i = 0; i < mem.Length; i++)
        {
            if (mem[i].Id != pin.AnchorBaseId) continue;
            float d = Vector3.DistanceSquared(mem[i].Position, pin.AnchorLastPos);
            if (d < best) { best = d; _cachedSlot = i; }
        }
        return _cachedSlot >= 0
            ? new AnchorPose(pin.AnchorBaseId, FurnitureKind, pin.AnchorName, mem[_cachedSlot].Position, mem[_cachedSlot].Rotation)
            : null;
    }
}
