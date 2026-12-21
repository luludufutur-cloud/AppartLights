using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace AppartLights;

public sealed class RainbowFx
{
    public bool On;
    public float Period = 10f;
    public float Wave;
    public Vector3 Base = Vector3.One; // colour used when the effect is off (and what is saved / sent)
    public bool Off;                   // light switched off (intensity forced to 0)
    public float RealIntensity = 1f;   // intensity to restore / save while it is off
}

// Remembers the custom lights of each apartment and shares them with the other players of the sync room.
// - Snapshots the lights about once a second while you are inside; writes the config only when something changed.
// - Recreates them when you enter the apartment again.
// - Sends changed lights to the relay and applies the ones received (last change wins, like the furniture lamps).
// Nothing is read from the lights while changing zone (the game may already have freed them).
public sealed unsafe class LightStore
{
    private const int MaxRemote = 200;

    private readonly Plugin plugin;
    public readonly Dictionary<nint, string> Names = new();
    public readonly Dictionary<nint, RainbowFx> Fx = new();
    private readonly Dictionary<nint, string> ids = new();                           // live light -> shared id
    private readonly Dictionary<string, (string home, SavedLight light)> remote = new(); // latest version received for each id
    private readonly Dictionary<string, SavedLight> sent = new();                    // last version sent / received (to detect changes)
    public string Status { get; private set; } = "";
    private string restoredHome = "";
    private uint restoredTerritory;
    private string lastJson = "";

    public LightStore(Plugin plugin) => this.plugin = plugin;

    public RainbowFx FxOf(nint addr)
    {
        if (!Fx.TryGetValue(addr, out var f)) { f = new RainbowFx(); Fx[addr] = f; }
        return f;
    }

    public void SetRainbow(nint addr, bool on)
    {
        var f = FxOf(addr);
        if (on && !f.On && plugin.Custom.GetParams(addr, out var rgb, out _, out _, out _, out _)) f.Base = rgb;
        f.On = on;
        if (!on) plugin.Custom.SetColor(addr, f.Base);
    }

    // The user picked a colour by hand: the effect stops and that colour becomes the base.
    public void ColorPicked(nint addr, Vector3 rgb)
    {
        var f = FxOf(addr);
        f.On = false;
        f.Base = rgb;
    }

    public bool IsOn(nint addr) => !FxOf(addr).Off;

    public float IntensityOf(nint addr)
    {
        var f = FxOf(addr);
        if (f.Off) return f.RealIntensity;
        return plugin.Custom.GetParams(addr, out _, out var i, out _, out _, out _) ? i : 1f;
    }

    public void SetIntensity(nint addr, float v)
    {
        var f = FxOf(addr);
        f.RealIntensity = v;
        if (!f.Off) plugin.Custom.SetIntensity(addr, v);
    }

    public void SetOn(nint addr, bool on)
    {
        var f = FxOf(addr);
        if (on == !f.Off) return;
        if (!on)
        {
            f.RealIntensity = IntensityOf(addr);
            f.Off = true;
            plugin.Custom.SetIntensity(addr, 0f);
        }
        else
        {
            f.Off = false;
            plugin.Custom.SetIntensity(addr, f.RealIntensity);
        }
    }

    public void Forget(nint addr)
    {
        if (ids.TryGetValue(addr, out var id) && plugin.Config.LightCategory.Remove(id)) plugin.Save();
        Names.Remove(addr); Fx.Remove(addr); ids.Remove(addr);
    }

    // Folder of a custom light. A light without a (valid) folder is in the first folder.
    public string CategoryOf(nint addr)
    {
        var cfg = plugin.Config;
        if (cfg.LightCategory.TryGetValue(IdOf(addr), out var c) && cfg.Categories.Contains(c)) return c;
        return cfg.Categories.Count > 0 ? cfg.Categories[0] : "";
    }

    public void SetCategory(nint addr, string cat)
    {
        var cfg = plugin.Config;
        var id = IdOf(addr);
        if (cat.Length == 0) cfg.LightCategory.Remove(id); else cfg.LightCategory[id] = cat;
        plugin.Save();
    }
    public void ForgetAll() { Names.Clear(); Fx.Clear(); ids.Clear(); }

    private string IdOf(nint addr)
    {
        if (!ids.TryGetValue(addr, out var id)) { id = Guid.NewGuid().ToString("N"); ids[addr] = id; }
        return id;
    }

    private nint AddrOf(string id)
    {
        foreach (var kv in ids)
            if (kv.Value == id && plugin.Custom.Created.Contains(kv.Key)) return kv.Key;
        return 0;
    }

    // Called every frame: scrolls the colour of lights that are in rainbow mode (same formula as the furniture lamps).
    public void ApplyEffects()
    {
        if (Fx.Count == 0) return;
        var t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        foreach (var (addr, f) in Fx)
        {
            if (!f.On || !plugin.Custom.Created.Contains(addr)) continue;
            plugin.Custom.GetTransform(addr, out var pos, out _, out _);
            var h = t / Math.Clamp(f.Period, 1f, 600f) + f.Wave * (pos.X + pos.Z) / 10.0;
            h -= Math.Floor(h);
            plugin.Custom.SetColor(addr, LampScanner.HsvToRgb((float)h));
        }
    }

    // First "Light N" not already used by one of the current lights.
    public string NewName()
    {
        var used = new HashSet<string>(Names.Values);
        var i = 1;
        while (used.Contains("Light " + i)) i++;
        return "Light " + i;
    }
    public string NameOf(nint addr) => Names.TryGetValue(addr, out var n) ? n : "Light";

    // Apartment a light belongs to (null if unknown).
    public string? HomeOfLight(string id)
    {
        if (remote.TryGetValue(id, out var r)) return r.home;
        foreach (var kv in plugin.Config.HomeLights)
            if (kv.Value.Any(s => s.Id == id)) return kv.Key;
        return null;
    }

    public static string CurrentHome()
    {
        var hm = HousingManager.Instance();
        if (hm == null || hm->IndoorTerritory == null) return "";
        return $"{Plugin.ClientState.TerritoryType}:{hm->GetCurrentWard()}:{hm->GetCurrentDivision()}:{hm->GetCurrentPlot()}:{hm->GetCurrentRoom()}";
    }

    // Called once a second from the game thread.
    public void Tick()
    {
        var home = CurrentHome();
        if (home.Length == 0) return;
        var terr = Plugin.ClientState.TerritoryType;

        if (restoredHome != home)
        {
            // Wait until the room has been scanned (lights need a parent object to be shown).
            if (!plugin.Custom.Ready || plugin.Scanner.RoomLightParent == 0) return;
            Restore(home);
            restoredHome = home;
            restoredTerritory = terr;
            return;
        }
        if (terr != restoredTerritory) return;
        Snapshot(home);
    }

    // Zone change: the game removes the lights, forget them without touching their memory.
    public void Left()
    {
        restoredHome = "";
        lastJson = "";
        Names.Clear();
        Fx.Clear();
        ids.Clear();
        sent.Clear();
    }

    public void SaveNow()
    {
        if (restoredHome.Length == 0 || Plugin.ClientState.TerritoryType != restoredTerritory) return;
        Snapshot(restoredHome);
    }

    // The relay sent its state (we just connected): send everything again so the room gets our lights.
    public void ResetSent() => sent.Clear();

    private void Restore(string home)
    {
        Names.Clear();
        Fx.Clear();
        ids.Clear();
        sent.Clear();
        lastJson = "";
        var c = plugin.Custom;
        if (c.Created.Count > 0) return;

        // Saved lights of this apartment, then whatever the other players have in the room for this apartment (theirs wins).
        var all = new Dictionary<string, SavedLight>();
        if (plugin.Config.HomeLights.TryGetValue(home, out var list))
            foreach (var s in list)
            {
                if (string.IsNullOrEmpty(s.Id)) s.Id = Guid.NewGuid().ToString("N");
                all[s.Id] = s;
            }
        foreach (var (id, r) in remote)
            if (r.home == home) all[id] = r.light;

        var n = 0;
        foreach (var (id, s) in all)
            if (ApplyLive(id, s)) n++;
        MakeNamesUnique();
        Status = n + " light(s) restored.";
    }

    // Lights saved with the same name (e.g. two "Light 1") get distinct names.
    private void MakeNamesUnique()
    {
        var seen = new HashSet<string>();
        foreach (var addr in plugin.Custom.Created.ToArray())
        {
            var nm = NameOf(addr);
            if (seen.Add(nm)) continue;
            string nn;
            if (nm.StartsWith("Light ") && int.TryParse(nm.AsSpan(6), out _)) nn = NewName();
            else
            {
                var k = 2;
                do { nn = $"{nm} {k++}"; } while (seen.Contains(nn) || Names.ContainsValue(nn));
            }
            Names[addr] = nn;
            seen.Add(nn);
        }
    }

    // Creates or updates the live light for a shared id. Returns false if the game refused.
    private bool ApplyLive(string id, SavedLight l)
    {
        var c = plugin.Custom;
        if (!c.Ready || plugin.Scanner.RoomLightParent == 0) return false;
        var pos = new Vector3(l.X, l.Y, l.Z);
        var rgb = new Vector3(l.R, l.G, l.B);
        var addr = AddrOf(id);
        if (addr != 0 && c.GetRender(addr, out var shape, out _) && shape != l.Shape)
        {
            c.Destroy(addr);
            Forget(addr);
            addr = 0;
        }
        if (addr == 0)
        {
            addr = c.Create(pos, rgb, l.On ? l.Intensity : 0f, l.Range, plugin.Scanner.RoomLightParent, l.Shape, l.Length, 0f, 0f, l.FalloffType, l.Falloff);
            if (addr == 0) return false;
            ids[addr] = id;
        }
        else
            c.Update(addr, rgb, l.On ? l.Intensity : 0f, l.Range, l.Length, 0f, 0f, l.FalloffType, l.Falloff);
        c.SetTransform(addr, pos, new Quaternion(l.QX, l.QY, l.QZ, l.QW), new Vector3(l.Length, 1f, 1f));
        Names[addr] = l.Name;
        Fx[addr] = new RainbowFx { On = l.RainbowOn, Period = l.RainbowPeriod, Wave = l.RainbowWave, Base = rgb, Off = !l.On, RealIntensity = l.Intensity };
        l.Id = id;
        sent[id] = l; // what we just applied is what the others have: do not send it back
        return true;
    }

    // ---------- from the relay (game thread) ----------

    public void ApplyRemote(string id, string home, SavedLight l)
    {
        if (!Sanitize(l)) return;
        if (!remote.ContainsKey(id) && remote.Count >= MaxRemote) return;
        l.Id = id;
        remote[id] = (home, l);
        if (restoredHome.Length > 0 && home == restoredHome && Plugin.ClientState.TerritoryType == restoredTerritory)
            ApplyLive(id, l);
    }

    public void RemoveRemote(string id)
    {
        remote.Remove(id);
        sent.Remove(id);
        var addr = AddrOf(id);
        if (addr != 0)
        {
            plugin.Custom.Destroy(addr);
            Forget(addr);
        }
        // also forget it in the saved apartments, otherwise it would come back and be sent again
        var changed = false;
        foreach (var list in plugin.Config.HomeLights.Values)
            changed |= list.RemoveAll(s => s.Id == id) > 0;
        if (changed) plugin.Save();
    }

    private static bool Fin(float v) => float.IsFinite(v);

    // Received values are never trusted: bounded and checked before they reach the game.
    private static bool Sanitize(SavedLight l)
    {
        if (!(Fin(l.X) && Fin(l.Y) && Fin(l.Z) && Fin(l.QX) && Fin(l.QY) && Fin(l.QZ) && Fin(l.QW) && Fin(l.Length)
              && Fin(l.R) && Fin(l.G) && Fin(l.B) && Fin(l.Intensity) && Fin(l.Range) && Fin(l.Falloff)
              && Fin(l.RainbowPeriod) && Fin(l.RainbowWave))) return false;
        if (l.Shape < 2 || l.Shape > 5) return false;
        l.X = Math.Clamp(l.X, -10000f, 10000f); l.Y = Math.Clamp(l.Y, -10000f, 10000f); l.Z = Math.Clamp(l.Z, -10000f, 10000f);
        var q = new Quaternion(l.QX, l.QY, l.QZ, l.QW);
        q = q.Length() < 1e-3f ? Quaternion.Identity : Quaternion.Normalize(q);
        l.QX = q.X; l.QY = q.Y; l.QZ = q.Z; l.QW = q.W;
        l.Length = Math.Clamp(l.Length, 0.01f, 100f);
        l.R = Math.Clamp(l.R, 0f, 1f); l.G = Math.Clamp(l.G, 0f, 1f); l.B = Math.Clamp(l.B, 0f, 1f);
        l.Intensity = Math.Clamp(l.Intensity, 0f, 10f);
        l.Range = Math.Clamp(l.Range, 0.1f, 200f);
        l.FalloffType = Math.Min(l.FalloffType, 3u);
        l.Falloff = Math.Clamp(l.Falloff, 0f, 20f);
        l.RainbowPeriod = Math.Clamp(l.RainbowPeriod, 1f, 600f);
        l.RainbowWave = Math.Clamp(l.RainbowWave, 0f, 1f);
        if (l.Name.Length > 40) l.Name = l.Name[..40];
        return true;
    }

    private static bool Near(float a, float b) => MathF.Abs(a - b) < 1e-3f;

    private static bool Same(SavedLight a, SavedLight b) =>
        a.Name == b.Name && a.On == b.On && a.Shape == b.Shape && a.FalloffType == b.FalloffType && a.RainbowOn == b.RainbowOn
        && Near(a.X, b.X) && Near(a.Y, b.Y) && Near(a.Z, b.Z)
        && Near(a.QX, b.QX) && Near(a.QY, b.QY) && Near(a.QZ, b.QZ) && Near(a.QW, b.QW)
        && Near(a.Length, b.Length) && Near(a.R, b.R) && Near(a.G, b.G) && Near(a.B, b.B)
        && Near(a.Intensity, b.Intensity) && Near(a.Range, b.Range) && Near(a.Falloff, b.Falloff)
        && Near(a.RainbowPeriod, b.RainbowPeriod) && Near(a.RainbowWave, b.RainbowWave);

    // ---------- save + send ----------

    private void Snapshot(string home)
    {
        var c = plugin.Custom;
        var list = new List<SavedLight>();
        foreach (var addr in c.Created.ToArray())
        {
            if (!c.GetRender(addr, out var shape, out _)) continue;
            if (!c.GetParams(addr, out var rgb, out var inten, out var range, out var ft, out var fo)) continue;
            c.GetTransform(addr, out var pos, out var rot, out var scale);
            Fx.TryGetValue(addr, out var fx);
            if (fx is { On: true }) rgb = fx.Base; // the live colour changes every frame in rainbow mode
            if (fx is { Off: true }) inten = fx.RealIntensity; // the live value is 0 while it is off
            list.Add(new SavedLight
            {
                Id = IdOf(addr),
                Name = NameOf(addr), Shape = shape, On = !(fx?.Off ?? false),
                X = pos.X, Y = pos.Y, Z = pos.Z,
                QX = rot.X, QY = rot.Y, QZ = rot.Z, QW = rot.W,
                Length = scale.X,
                R = rgb.X, G = rgb.Y, B = rgb.Z,
                Intensity = inten, Range = range, FalloffType = ft, Falloff = fo,
                RainbowOn = fx?.On ?? false, RainbowPeriod = fx?.Period ?? 10f, RainbowWave = fx?.Wave ?? 0f,
            });
        }

        // Share what changed (or is new) and what was deleted.
        var live = new HashSet<string>();
        foreach (var l in list)
        {
            live.Add(l.Id);
            if (!sent.TryGetValue(l.Id, out var prev) || !Same(prev, l))
            {
                sent[l.Id] = l;
                plugin.Sync.SendLight(home, l);
            }
        }
        foreach (var id in sent.Keys.Where(k => !live.Contains(k)).ToList())
        {
            sent.Remove(id);
            plugin.Sync.SendLightDel(id);
        }

        var json = JsonSerializer.Serialize(list);
        var cfg = plugin.Config;
        var had = cfg.HomeLights.ContainsKey(home);
        if (json == lastJson && had) return;
        lastJson = json;
        if (!had && list.Count == 0) return;
        cfg.HomeLights[home] = list;
        plugin.Save();
    }
}
