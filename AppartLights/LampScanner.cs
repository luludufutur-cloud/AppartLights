using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using SceneDrawObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject;
using RenderLight = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Light;

namespace AppartLights;

public sealed class RoomPart
{
    public uint Key;
    public string Path = "";
    public Vector3 Pos;
    public bool HasGfx;
}

public sealed class Lamp
{
    public string Key = "";
    public string Name = "Lamp";
    public string NameDebug = "";
    public Vector3 Position;
    public float Distance;
    public List<nint> Lights = new();
    public List<nint> Vfx = new();
    public List<nint> Bg = new();
    public bool IsRoom;
    public int Index;
    public Dictionary<string, int> Types = new();
    public string Summary => string.Join(", ", Types.Select(kv => $"{kv.Key} x{kv.Value}"));
}

// ATTENTION : code non compile et non teste. Base : le plugin LightTester (valide en jeu sur des bougies).
public sealed unsafe class LampScanner
{
    private readonly Plugin plugin;
    public List<Lamp> Lamps { get; } = new();
    // Diagnostic : tous les objets de housing (meme sans lumiere). Actif seulement si CollectAll.
    public List<Lamp> All { get; } = new();
    public bool CollectAll;

    // Decor de la piece : pieces de modele (BgPart) du layout actif, que l'on peut cacher.
    public List<RoomPart> RoomParts { get; } = new();
    private readonly HashSet<uint> hiddenParts = new();
    private readonly HashSet<uint> partsHiddenByUs = new();

    // Meubles caches (cle = Lamp.Key) : on cache les BgPart de leur groupe.
    private readonly HashSet<string> hiddenObjs = new();
    private readonly HashSet<nint> objsHiddenByUs = new();
    private readonly HashSet<nint> lampBgHidden = new();
    private bool forceCollect;

    // Premiere valeur vue pour chaque lumiere (cle = adresse). Vide a chaque changement de zone.
    private readonly Dictionary<nint, (Vector3 color, float intensity)> originals = new();
    private readonly HashSet<nint> hiddenVfx = new();

    public LampScanner(Plugin plugin) { this.plugin = plugin; }

    public void Forget()
    {
        Lamps.Clear();
        All.Clear();
        RoomParts.Clear();
        originals.Clear();
        hiddenVfx.Clear();
        hiddenParts.Clear();
        partsHiddenByUs.Clear();
        hiddenObjs.Clear();
        objsHiddenByUs.Clear();
        lampBgHidden.Clear();
        movedLights.Clear();
        RoomLightParent = 0;
        RoomLightGfx = 0;
    }

    // EXPERIMENTAL : lumieres deplacees a la main (pointeur de lumiere -> (position voulue, position d'origine)).
    private readonly Dictionary<nint, (Vector3 pos, Vector3 orig)> movedLights = new();

    public bool IsMoved(Lamp l) => l.Lights.Any(movedLights.ContainsKey);

    // Deplace la lumiere (pas le modele) a une position du monde. Faux si le jeu ne donne pas de transform.
    public bool MoveLight(Lamp l, Vector3 pos)
    {
        var ok = false;
        foreach (var lp in l.Lights)
        {
            var rl = (RenderLight*)lp;
            if (rl->Transform == null) continue;
            var orig = movedLights.TryGetValue(lp, out var m) ? m.orig : (Vector3)rl->Transform->Position;
            movedLights[lp] = (pos, orig);
            rl->Transform->Position = pos;
            ok = true;
        }
        return ok;
    }

    public void UnmoveLight(Lamp l)
    {
        foreach (var lp in l.Lights)
        {
            if (!movedLights.Remove(lp, out var m)) continue;
            var rl = (RenderLight*)lp;
            if (rl->Transform != null) rl->Transform->Position = m.orig;
        }
    }

    // Retire les lumieres deplacees qui n'existent plus (pointeurs devenus invalides).
    private void PruneMoved()
    {
        if (movedLights.Count == 0) return;
        var alive = new HashSet<nint>();
        foreach (var l in Lamps) foreach (var lp in l.Lights) alive.Add(lp);
        foreach (var k in movedLights.Keys.ToList())
            if (!alive.Contains(k)) movedLights.Remove(k);
    }

    public Vector3 OriginalColor(Lamp l)
    {
        foreach (var lp in l.Lights)
            if (originals.TryGetValue(lp, out var o)) return o.color;
        return Vector3.One;
    }

    public void Refresh()
    {
        Lamps.Clear();
        All.Clear();
        var hm = HousingManager.Instance();
        if (hm == null || hm->IndoorTerritory == null) { originals.Clear(); hiddenVfx.Clear(); return; }

        var indoor = hm->IndoorTerritory;
        ref var om = ref indoor->FurnitureManager.ObjectManager;
        var count = om.ObjectArray.ObjectCount;
        var playerPos = Plugin.ObjectTable.LocalPlayer?.Position ?? Vector3.Zero;

        for (var i = 0; i < count; i++)
        {
            var obj = om.ObjectArray.Objects[i].Value;
            if (obj == null) continue;
            var sg = obj->SharedGroupLayoutInstance;
            if (sg == null) continue;

            var lamp = new Lamp { Position = obj->Position, Index = i };
            Collect(sg, lamp, 0);
            var hasLight = lamp.Lights.Count > 0;

            lamp.Name = GetName(indoor, obj, out var rowId, out var dbg);
            lamp.NameDebug = dbg;
            lamp.Key = FormattableString.Invariant($"{rowId}@{lamp.Position.X:F1},{lamp.Position.Y:F1},{lamp.Position.Z:F1}");
            lamp.Distance = Vector3.Distance(playerPos, lamp.Position);

            var isExtra = plugin.Config.ExtraLamps.Contains(lamp.Key);
            var wantAll = CollectAll || forceCollect || hiddenObjs.Count > 0;
            if (!hasLight && !isExtra && !wantAll) continue;

            if (wantAll) All.Add(lamp);
            if (!hasLight && !isExtra) continue;

            foreach (var lp in lamp.Lights)
            {
                var rl = (RenderLight*)lp;
                originals.TryAdd(lp, (rl->Color, rl->Intensity));
            }
            Lamps.Add(lamp);
        }

        Lamps.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        All.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        AddRoomLights();
    }

    // Lumieres du decor de la piece (layout actif), hors meubles.
    public nint RoomLightParent;
    public nint RoomLightGfx;

    private void AddRoomLights()
    {
        var world = LayoutWorld.Instance();
        if (world == null || world->ActiveLayout == null) return;
        if (!world->ActiveLayout->InstancesByType.TryGetValuePointer(InstanceType.Light, out var mapPtr)
            || mapPtr == null || mapPtr->Value == null) return;

        var n = 0;
        foreach (var pair in *mapPtr->Value)
        {
            var inst = (LightLayoutInstance*)pair.Item2.Value;
            if (inst == null) continue;
            var gfx = inst->GraphicsObject;
            if (gfx == null || gfx->RenderLight == null) continue;
            var rl = gfx->RenderLight;
            if (RoomLightParent == 0 && gfx->ParentObject != null) RoomLightParent = (nint)gfx->ParentObject;
            if (RoomLightGfx == 0) RoomLightGfx = (nint)gfx;

            var lamp = new Lamp
            {
                IsRoom = true,
                Name = $"Room lighting #{++n}",
                Key = FormattableString.Invariant($"room@{((ILayoutInstance*)inst)->Id.InstanceKey}"),
                Position = rl->Transform != null ? rl->Transform->Position : Vector3.Zero,
                Distance = 9999f
            };
            lamp.Lights.Add((nint)rl);
            originals.TryAdd((nint)rl, (rl->Color, rl->Intensity));
            Lamps.Add(lamp);
        }
    }

    private static void Collect(SharedGroupLayoutInstance* sg, Lamp lamp, int depth)
    {
        if (sg == null || depth > 4) return;
        var vec = sg->Instances.Instances;
        for (var i = 0; i < vec.Count; i++)
        {
            var node = vec[i].Value;
            if (node == null || node->Instance == null) continue;
            var inst = node->Instance;
            var t = inst->Id.Type;
            lamp.Types[t.ToString()] = lamp.Types.GetValueOrDefault(t.ToString()) + 1;
            if (t == InstanceType.Light)
            {
                var li = (LightLayoutInstance*)inst;
                if (li->GraphicsObject != null && li->GraphicsObject->RenderLight != null)
                    lamp.Lights.Add((nint)li->GraphicsObject->RenderLight);
            }
            else if (t == InstanceType.BgPart)
            {
                var bp = (BgPartsLayoutInstance*)inst;
                if (bp->GraphicsObject != null) lamp.Bg.Add((nint)bp->GraphicsObject);
            }
            else if (t == InstanceType.Vfx)
            {
                var vi = (VfxLayoutInstance*)inst;
                if (vi->GraphicsObject != null) lamp.Vfx.Add((nint)vi->GraphicsObject);
            }
            else if (t == InstanceType.SharedGroup)
            {
                Collect((SharedGroupLayoutInstance*)inst, lamp, depth + 1);
            }
        }
    }

    private static readonly Dictionary<uint, string> nameCache = new();

    private static string GetName(IndoorTerritory* indoor, GameObject* obj, out uint rowId, out string dbg)
    {
        rowId = 0;
        dbg = "";
        try
        {
            var idx = ((HousingObject*)obj)->HousingFurnitureIndex;
            dbg = $"idx={idx}";
            if (idx >= 0 && idx < 1461)
            {
                var id = indoor->FurnitureManager.FurnitureMemory[idx].Id;
                rowId = id & 0xFFFF;
                dbg = $"idx={idx} id=0x{id:X} row={rowId}";
                if (nameCache.TryGetValue(rowId, out var cached)) return cached;
                var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.HousingFurniture>();
                var cands = new uint[] { id & 0xFFFF, id, id | 0x20000, id & 0xFFFF | 0x20000, id & 0xFFFF | 0x10000 };
                foreach (var c in cands)
                {
                    if (!sheet.TryGetRow(c, out var row)) continue;
                    var n = row.Item.Value.Name.ToString();
                    dbg += $" row=0x{c:X} item={row.Item.RowId} name='{n}'";
                    if (!string.IsNullOrEmpty(n)) { nameCache[rowId] = n; return n; }
                }
                dbg += $" no row (sheet: {sheet.Count} rows, first=0x{sheet.FirstOrDefault().RowId:X})";
            }
        }
        catch (Exception e) { Plugin.Log.Warning(e, "GetName"); }
        return "Lamp";
    }

    public void ApplyAll()
    {
        PruneMoved();
        foreach (var l in Lamps) Apply(l);
        ApplyParts();
        ApplyObjects();
    }

    public bool IsObjectHidden(string key) => hiddenObjs.Contains(key);

    public void SetObjectHidden(string key, bool hidden)
    {
        if (hidden) hiddenObjs.Add(key); else hiddenObjs.Remove(key);
        ApplyObjects();
    }

    // Cache / remontre les meubles coches (parmi ceux trouves au dernier Refresh).
    private void ApplyObjects()
    {
        foreach (var o in All)
        {
            var hide = hiddenObjs.Contains(o.Key);
            foreach (var bp in o.Bg.Concat(o.Vfx))
            {
                var d = (SceneDrawObject*)bp;
                if (hide) { d->IsVisible = false; objsHiddenByUs.Add(bp); }
                else if (objsHiddenByUs.Remove(bp)) d->IsVisible = true;
            }
        }
    }

    public bool IsPartHidden(uint key) => hiddenParts.Contains(key);

    public void SetPartHidden(uint key, bool hidden)
    {
        if (hidden) hiddenParts.Add(key); else hiddenParts.Remove(key);
        ApplyParts();
    }

    public void ScanRoomParts()
    {
        RoomParts.Clear();
        var world = LayoutWorld.Instance();
        if (world == null || world->ActiveLayout == null) return;
        if (!world->ActiveLayout->InstancesByType.TryGetValuePointer(InstanceType.BgPart, out var mapPtr)
            || mapPtr == null || mapPtr->Value == null) return;

        foreach (var pair in *mapPtr->Value)
        {
            var inst = pair.Item2.Value;
            if (inst == null) continue;
            var gfx = ((BgPartsLayoutInstance*)inst)->GraphicsObject;
            var path = "";
            try { path = inst->GetPrimaryPath().ToString() ?? ""; } catch { }
            RoomParts.Add(new RoomPart
            {
                Key = inst->Id.InstanceKey,
                Path = path,
                HasGfx = gfx != null,
                Pos = gfx != null ? ((SceneObject*)gfx)->Position : Vector3.Zero
            });
        }
    }

    // Cache / remontre les pieces de decor cochees. Reapplique chaque seconde si besoin.
    private void ApplyParts()
    {
        if (hiddenParts.Count == 0 && partsHiddenByUs.Count == 0) return;
        var world = LayoutWorld.Instance();
        if (world == null || world->ActiveLayout == null) return;
        if (!world->ActiveLayout->InstancesByType.TryGetValuePointer(InstanceType.BgPart, out var mapPtr)
            || mapPtr == null || mapPtr->Value == null) return;

        foreach (var pair in *mapPtr->Value)
        {
            var inst = pair.Item2.Value;
            if (inst == null) continue;
            var gfx = ((BgPartsLayoutInstance*)inst)->GraphicsObject;
            if (gfx == null) continue;
            var key = inst->Id.InstanceKey;
            var d = (SceneDrawObject*)gfx;
            if (hiddenParts.Contains(key)) { d->IsVisible = false; partsHiddenByUs.Add(key); }
            else if (partsHiddenByUs.Remove(key)) d->IsVisible = true;
        }
    }

    public void Apply(Lamp l)
    {
        if (!plugin.Config.Lamps.TryGetValue(l.Key, out var s)) return;

        foreach (var lp in l.Lights)
        {
            if (!originals.TryGetValue(lp, out var o)) continue;
            var rl = (RenderLight*)lp;
            rl->Intensity = s.On ? o.intensity * s.Intensity : 0f;
            rl->Color = s.Rainbow && s.On ? RainbowColor(s, l) : s.UseColor ? new Vector3(s.R, s.G, s.B) : o.color;
        }

        foreach (var vp in l.Vfx)
        {
            var d = (SceneDrawObject*)vp;
            if (!s.On) { d->IsVisible = false; hiddenVfx.Add(vp); }
            else if (hiddenVfx.Remove(vp)) d->IsVisible = true;
        }

        // Eteint : on cache le modele si l'objet n'a pas de lumiere reglable, ou si l'option est cochee.
        var hideBg = !s.On && (l.Lights.Count == 0 || s.HideModel);
        foreach (var bp in l.Bg)
        {
            var d = (SceneDrawObject*)bp;
            if (hideBg) { d->IsVisible = false; lampBgHidden.Add(bp); }
            else if (lampBgHidden.Remove(bp)) d->IsVisible = true;
        }
    }

    // Couleur arc-en-ciel a l'instant present : depend de l'heure (donc pareille chez tous les joueurs) et de la position (vague).
    private static Vector3 RainbowColor(LampSetting s, Lamp l)
    {
        var period = Math.Clamp(s.RainbowPeriod, 1f, 600f);
        var t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        var h = t / period + s.RainbowWave * (l.Position.X + l.Position.Z) / 10.0;
        h -= Math.Floor(h);
        return HsvToRgb((float)h);
    }

    internal static Vector3 HsvToRgb(float h)
    {
        var x = h * 6f;
        var i = (int)MathF.Floor(x) % 6;
        var f = x - MathF.Floor(x);
        return i switch
        {
            0 => new Vector3(1f, f, 0f),
            1 => new Vector3(1f - f, 1f, 0f),
            2 => new Vector3(0f, 1f, f),
            3 => new Vector3(0f, 1f - f, 1f),
            4 => new Vector3(f, 0f, 1f),
            _ => new Vector3(1f, 0f, 1f - f),
        };
    }

    // Appele a chaque image : fait defiler la couleur des lampes en mode arc-en-ciel.
    public void ApplyEffects()
    {
        if (Lamps.Count == 0) return;
        if (movedLights.Count > 0)
            foreach (var l in Lamps)
                foreach (var lp in l.Lights)
                    if (movedLights.TryGetValue(lp, out var m))
                    {
                        var rl = (RenderLight*)lp;
                        if (rl->Transform != null) rl->Transform->Position = m.pos;
                    }
        foreach (var l in Lamps)
        {
            if (!plugin.Config.Lamps.TryGetValue(l.Key, out var s) || !s.Rainbow || !s.On) continue;
            var c = RainbowColor(s, l);
            foreach (var lp in l.Lights)
            {
                if (!originals.ContainsKey(lp)) continue;
                ((RenderLight*)lp)->Color = c;
            }
        }
    }

    public void Restore(Lamp l)
    {
        foreach (var lp in l.Lights)
        {
            if (!originals.TryGetValue(lp, out var o)) continue;
            var rl = (RenderLight*)lp;
            rl->Color = o.color;
            rl->Intensity = o.intensity;
        }
        foreach (var vp in l.Vfx)
            if (hiddenVfx.Remove(vp)) ((SceneDrawObject*)vp)->IsVisible = true;
        foreach (var bp in l.Bg)
            if (lampBgHidden.Remove(bp)) ((SceneDrawObject*)bp)->IsVisible = true;
    }

    // Appele au dechargement du plugin : remet les lampes dans leur etat d'origine.
    public void RestoreAll()
    {
        forceCollect = hiddenObjs.Count > 0 || objsHiddenByUs.Count > 0;
        hiddenObjs.Clear();
        Refresh();
        foreach (var l in Lamps) { UnmoveLight(l); Restore(l); }
        hiddenParts.Clear();
        ApplyParts();
        ApplyObjects();
        forceCollect = false;
    }
}
