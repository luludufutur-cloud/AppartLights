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
    public string Name = "Lampe";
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

            var lamp = new Lamp
            {
                IsRoom = true,
                Name = $"Eclairage de la piece #{++n}",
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
                    dbg += $" ligne=0x{c:X} item={row.Item.RowId} nom='{n}'";
                    if (!string.IsNullOrEmpty(n)) { nameCache[rowId] = n; return n; }
                }
                dbg += $" aucune ligne (feuille: {sheet.Count} lignes, 1re=0x{sheet.FirstOrDefault().RowId:X})";
            }
        }
        catch (Exception e) { Plugin.Log.Warning(e, "GetName"); }
        return "Lampe";
    }

    public void ApplyAll()
    {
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
            rl->Color = s.UseColor ? new Vector3(s.R, s.G, s.B) : o.color;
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
        foreach (var l in Lamps) Restore(l);
        hiddenParts.Clear();
        ApplyParts();
        ApplyObjects();
        forceCollect = false;
    }
}
