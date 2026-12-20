using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace AppartLights;

public sealed class MainWindow : Window
{
    private readonly Plugin plugin;
    private string pinnedKey = "";
    private float partsHeight = 220f;
    private float diagHeight = 150f;
    private float mainHeight = 320f;
    private string diagSearch = "";

    // Barre a tirer vers le bas / le haut pour changer la hauteur d'une liste.
    private static void Splitter(string id, ref float height)
    {
        ImGui.Button($"##split{id}", new Vector2(-1f, 8f));
        if (ImGui.IsItemActive())
            height = Math.Clamp(height + ImGui.GetIO().MouseDelta.Y, 60f, 900f);
    }

    public MainWindow(Plugin plugin) : base("Apartment lights##AppartLights")
    {
        this.plugin = plugin;
        Size = new Vector2(680, 680);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    private static string ShortName(string path)
    {
        var i = path.LastIndexOf('/');
        return i >= 0 ? path[(i + 1)..] : path;
    }

    private static void DrawPartMarker(RoomPart part)
    {
        if (!part.HasGfx || !Plugin.GameGui.WorldToScreen(part.Pos, out var psp)) return;
        var pdl = ImGui.GetBackgroundDrawList();
        var pcol = ImGui.GetColorU32(new Vector4(1f, 0.3f, 0.3f, 1f));
        pdl.AddCircle(psp, 16f, pcol, 24, 3f);
    }

    private nint customSel;
    private Vector3 customRgb = new(1f, 0.3f, 0.8f);
    private float customInt = 1f, customRange = 8f, customH = 1.5f;
    private string customMsg = "";
    private int customShape = 2;
    private int customFalloffType = 2;
    private float customFalloff = 1.1f;
    private float customLen = 3f, customYaw, customPitch;

    private void SelectLight(nint addr)
    {
        customSel = addr;
        var c = plugin.Custom;
        if (c.GetParams(addr, out var rgb, out var inten, out var range, out var ft, out var fo))
        {
            customRgb = rgb; customInt = plugin.Store.IntensityOf(addr); customRange = range; customFalloffType = (int)ft; customFalloff = fo;
        }
        if (c.GetRender(addr, out var shape, out _)) customShape = (int)shape;
        c.GetTransform(addr, out _, out var rot, out var sc);
        var fwd = Vector3.Transform(Vector3.UnitZ, rot);
        customYaw = MathF.Atan2(fwd.X, fwd.Z) * 180f / MathF.PI;
        customPitch = MathF.Asin(Math.Clamp(-fwd.Y, -1f, 1f)) * 180f / MathF.PI;
        customLen = sc.X;
    }

    // ---------- custom lights: add / edit ----------

    private bool editing;
    private bool choosingType;

    private void BeginEdit(nint addr)
    {
        SelectLight(addr);
        editing = true;
        choosingType = false;
        var g = plugin.Gizmo;
        g.Enabled = true;
        g.Outline = true;
        g.Target = addr;
    }

    private void EndEdit()
    {
        editing = false;
        choosingType = false;
        customSel = 0;
        var g = plugin.Gizmo;
        g.Enabled = false;
        g.Outline = false;
        g.Target = 0;
    }

    public override void OnClose() => EndEdit();

    private void SpawnLight(int shape)
    {
        var c = plugin.Custom;
        customShape = shape;
        customRgb = Vector3.One; customInt = 1f; customRange = 8f; customFalloffType = 2; customFalloff = 1.1f;
        customLen = 3f; customYaw = 0f; customPitch = 0f;
        var pp = Plugin.ObjectTable.LocalPlayer?.Position ?? default;
        var addr = c.Create(pp + new Vector3(0f, customH, 0f), customRgb, customInt, customRange, plugin.Scanner.RoomLightParent, (uint)customShape, customLen, customYaw, customPitch, (uint)customFalloffType, customFalloff);
        if (addr == 0) { customMsg = "Failed: " + c.Status; choosingType = false; return; }
        plugin.Store.Names[addr] = plugin.Store.NewName();
        openGroups.Add("__mylights");
        customMsg = "";
        BeginEdit(addr);
    }

    // "Add light" button at the top of the Lights tab.
    private void DrawAddLight()
    {
        var c = plugin.Custom;
        if (!c.Ready) { ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), "Custom lights unavailable: " + c.Status); return; }
        if (editing) return;
        if (!choosingType)
        {
            if (ImGui.Button("Add light")) choosingType = true;
            if (customMsg.Length > 0) { ImGui.SameLine(); ImGui.TextDisabled(customMsg); }
            return;
        }
        ImGui.TextUnformatted("Which type of light?");
        if (ImGui.Button("Round")) SpawnLight(2);
        ImGui.SameLine();
        if (ImGui.Button("Spot")) SpawnLight(3);
        ImGui.SameLine();
        if (ImGui.Button("Panel")) SpawnLight(4);
        ImGui.SameLine();
        if (ImGui.Button("LED strip")) SpawnLight(5);
        ImGui.SameLine();
        if (ImGui.Button("Cancel##addc")) choosingType = false;
    }

    // Settings of the light being added / edited. The gizmo and the outline only exist while this is open.
    private void DrawLightEditor()
    {
        var c = plugin.Custom;
        var store = plugin.Store;
        var g = plugin.Gizmo;
        if (customSel == 0 || !c.Created.Contains(customSel)) { EndEdit(); return; }
        g.Enabled = true;
        g.Outline = true;
        g.Target = customSel;

        ImGui.TextColored(new Vector4(0.4f, 0.9f, 1f, 1f), "Editing a light: place it with the gizmo, set it up, then click Done.");
        if (ImGui.Button("Done##ed")) { EndEdit(); return; }
        ImGui.SameLine();
        var selOn = store.IsOn(customSel);
        if (ImGui.Checkbox("On##edon", ref selOn)) store.SetOn(customSel, selOn);
        ImGui.SameLine();
        if (ImGui.Button("Delete this light##eddel")) { c.Destroy(customSel); store.Forget(customSel); EndEdit(); return; }

        var nm = store.NameOf(customSel);
        ImGui.SetNextItemWidth(200f);
        if (ImGui.InputText("Name##edn", ref nm, 40)) store.Names[customSel] = nm;

        var shapeNames = new[] { "Round (point)", "Spot (cone)", "Flat (panel)", "Line (LED strip)" };
        var shapeIdx = customShape - 2;
        ImGui.SetNextItemWidth(200f);
        if (ImGui.Combo("Type##cs", ref shapeIdx, shapeNames, shapeNames.Length))
        {
            customShape = shapeIdx + 2;
            // changing the type = the light is recreated at the same place
            var pos = c.GetPosition(customSel);
            var keepName = store.NameOf(customSel);
            var keepFx = store.FxOf(customSel);
            store.Forget(customSel);
            c.Destroy(customSel);
            customSel = c.Create(pos, customRgb, customInt, customRange, plugin.Scanner.RoomLightParent, (uint)customShape, customLen, customYaw, customPitch, (uint)customFalloffType, customFalloff);
            if (customSel == 0) { EndEdit(); return; }
            store.Names[customSel] = keepName;
            store.Fx[customSel] = keepFx;
            if (keepFx.Off) c.SetIntensity(customSel, 0f);
            g.Target = customSel;
        }

        if (g.Changed)
        {
            g.Changed = false;
            c.GetTransform(customSel, out _, out var gr, out var gs);
            var fwd = Vector3.Transform(Vector3.UnitZ, gr);
            customYaw = MathF.Atan2(fwd.X, fwd.Z) * 180f / MathF.PI;
            customPitch = MathF.Asin(Math.Clamp(-fwd.Y, -1f, 1f)) * 180f / MathF.PI;
            customLen = gs.X;
        }

        if (ImGui.RadioButton("Move##gt", g.Op == ImGuizmoOperation.Translate)) g.Op = ImGuizmoOperation.Translate;
        ImGui.SameLine();
        if (ImGui.RadioButton("Rotate##gr", g.Op == ImGuizmoOperation.Rotate)) g.Op = ImGuizmoOperation.Rotate;
        if (customShape == 5)
        {
            ImGui.SameLine();
            if (ImGui.RadioButton("Length##gs", g.Op == ImGuizmoOperation.ScaleX)) g.Op = ImGuizmoOperation.ScaleX;
        }
        else if (g.Op == ImGuizmoOperation.ScaleX) g.Op = ImGuizmoOperation.Translate;
        ImGui.SameLine();
        if (ImGui.Button("Bring it here##edhere"))
        {
            var pp = Plugin.ObjectTable.LocalPlayer?.Position ?? default;
            c.SetPosition(customSel, pp + new Vector3(0f, customH, 0f));
        }

        var colorChanged = ImGui.ColorEdit3("Color##cc", ref customRgb, ImGuiColorEditFlags.NoInputs);
        var changed = colorChanged;
        if (colorChanged) store.ColorPicked(customSel, customRgb);
        var fx = store.FxOf(customSel);
        var rgbOn = fx.On;
        ImGui.SameLine();
        if (ImGui.Checkbox("RGB##crgb", ref rgbOn)) store.SetRainbow(customSel, rgbOn);
        if (fx.On)
        {
            var per = fx.Period;
            ImGui.SetNextItemWidth(160f);
            if (ImGui.SliderFloat("Cycle duration##crp", ref per, 1f, 60f, "%.0f s")) fx.Period = per;
            var wav = fx.Wave;
            ImGui.SetNextItemWidth(160f);
            if (ImGui.SliderFloat("Wave##crw", ref wav, 0f, 1f, "%.2f")) fx.Wave = wav;
        }
        var fallNames = new[] { "Linear (soft)", "Quadratic", "Cubic (sharp)" };
        ImGui.SetNextItemWidth(200f);
        changed |= ImGui.Combo("Light falloff##cf", ref customFalloffType, fallNames, fallNames.Length);
        ImGui.SetNextItemWidth(200f);
        changed |= ImGui.SliderFloat("Falloff hardness##cd", ref customFalloff, 0.1f, 8f, "%.1f");
        if (customShape == 5)
        {
            ImGui.SetNextItemWidth(200f);
            changed |= ImGui.SliderFloat("Length##cl", ref customLen, 0.2f, 20f, "%.1f m");
        }
        ImGui.SetNextItemWidth(200f);
        changed |= ImGui.SliderFloat("Orientation (rotate)##cy", ref customYaw, -180f, 180f, "%.0f deg");
        ImGui.SetNextItemWidth(200f);
        changed |= ImGui.SliderFloat("Tilt##cp", ref customPitch, -90f, 90f, "%.0f deg");
        ImGui.SetNextItemWidth(200f);
        changed |= ImGui.SliderFloat("Intensity##ci", ref customInt, 0f, 10f, "%.2f");
        ImGui.SetNextItemWidth(200f);
        changed |= ImGui.SliderFloat("Range (glow thickness)##cr", ref customRange, 0.2f, 50f, "%.1f m");
        if (changed)
        {
            var offNow = !store.IsOn(customSel);
            if (offNow) store.FxOf(customSel).RealIntensity = customInt;
            c.Update(customSel, customRgb, offNow ? 0f : customInt, customRange, customLen, customYaw, customPitch, (uint)customFalloffType, customFalloff);
        }

        if (ImGui.CollapsingHeader("Display (LED bar, outline)##eddisp"))
        {
            var pOn = g.PictoBar;
            if (ImGui.Checkbox("LED bars (3D, hidden by walls)##gpc", ref pOn)) g.PictoBar = pOn;
            if (g.PictoBar)
            {
                var pw = g.PictoHideBehindWalls;
                if (ImGui.Checkbox("Hide behind walls##gpw", ref pw)) g.PictoHideBehindWalls = pw;
                var ph = g.PictoHalfWidth;
                ImGui.SetNextItemWidth(200f);
                if (ImGui.SliderFloat("Half-width (m)##gph", ref ph, 0f, 0.2f, "%.3f")) g.PictoHalfWidth = ph;
                var pp2 = g.PictoPx;
                ImGui.SetNextItemWidth(200f);
                if (ImGui.SliderFloat("Thickness (px)##gpp", ref pp2, 1f, 30f, "%.1f")) g.PictoPx = pp2;
            }
        }
        if (store.Status.Length > 0) ImGui.TextDisabled(store.Status);
    }

    private void DrawDiagnostic()
    {
        ImGui.TextWrapped("Hide parts of the room and furniture. Room decor: tick a row to hide that model part (hover to see where it is). Drag the grey bar under the list to enlarge it.");
        if (ImGui.Button("Scan the room")) plugin.Scanner.ScanRoomParts();
        using (var partsChild = ImRaii.Child("##parts", new Vector2(0, partsHeight), true))
        {
            if (partsChild.Success)
            {
                foreach (var g in plugin.Scanner.RoomParts.GroupBy(p => ShortName(p.Path)).OrderBy(g => g.Key))
                {
                    var items = g.ToList();
                    var gid = "part:" + g.Key;
                    var open = openGroups.Contains(gid);
                    if (ImGui.SmallButton($"{(open ? "v" : ">")}##pg{g.Key}"))
                    {
                        if (open) openGroups.Remove(gid); else openGroups.Add(gid);
                    }
                    ImGui.SameLine();
                    var allHidden = items.All(p => plugin.Scanner.IsPartHidden(p.Key));
                    if (ImGui.Checkbox($"##pgh{g.Key}", ref allHidden))
                        foreach (var p in items) plugin.Scanner.SetPartHidden(p.Key, allHidden);
                    ImGui.SameLine();
                    ImGui.TextUnformatted($"{g.Key}  x{items.Count}");
                    if (ImGui.IsItemHovered())
                    {
                        ImGui.SetTooltip(items[0].Path);
                        foreach (var p in items) DrawPartMarker(p);
                    }

                    if (!open) continue;
                    ImGui.Indent(24f);
                    foreach (var part in items)
                    {
                        var hidden = plugin.Scanner.IsPartHidden(part.Key);
                        if (ImGui.Checkbox($"##p{part.Key}", ref hidden)) plugin.Scanner.SetPartHidden(part.Key, hidden);
                        ImGui.SameLine();
                        ImGui.TextUnformatted($"({part.Pos.X:F1}, {part.Pos.Y:F1}, {part.Pos.Z:F1}){(part.HasGfx ? "" : "  [no graphic object]")}");
                        if (ImGui.IsItemHovered()) DrawPartMarker(part);
                    }
                    ImGui.Unindent(24f);
                }
            }
        }
        Splitter("parts", ref partsHeight);
        ImGui.Separator();

        var dbg = plugin.Scanner.CollectAll;
        if (ImGui.Checkbox("List all objects and show their number on screen", ref dbg))
            plugin.Scanner.CollectAll = dbg;
        if (!dbg) return;

        ImGui.SetNextItemWidth(160f);
        ImGui.InputTextWithHint("##recherche", "Search: number or name", ref diagSearch, 64);
        var q = diagSearch.Trim().TrimStart('#');
        var all = plugin.Scanner.All;
        if (q.Length > 0)
            all = all.Where(o => o.Index.ToString(CultureInfo.InvariantCulture).Contains(q, StringComparison.Ordinal)
                              || o.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        ImGui.TextWrapped($"{all.Count} object(s) sorted by distance. Tick a row to hide that furniture (its model parts). Hover a row to see where it is.");

        var dl = ImGui.GetBackgroundDrawList();
        var col = ImGui.GetColorU32(new Vector4(0.3f, 0.9f, 1f, 1f));
        foreach (var o in all)
            if (Plugin.GameGui.WorldToScreen(o.Position, out var sp))
                dl.AddText(sp, col, $"#{o.Index}");

        using (var child = ImRaii.Child("##diag", new Vector2(0, diagHeight), true))
        {
            if (child.Success)
                foreach (var o in all)
                {
                    var h = plugin.Scanner.IsObjectHidden(o.Key);
                    if (ImGui.Checkbox($"##o{o.Index}", ref h)) plugin.Scanner.SetObjectHidden(o.Key, h);
                    ImGui.SameLine();
                    var isLamp = plugin.Config.ExtraLamps.Contains(o.Key);
                    if (ImGui.SmallButton($"{(isLamp ? "- lamp" : "+ lamp")}##x{o.Index}"))
                    {
                        if (isLamp) plugin.Config.ExtraLamps.Remove(o.Key); else plugin.Config.ExtraLamps.Add(o.Key);
                        plugin.Save();
                    }
                    ImGui.SameLine();
                    ImGui.TextUnformatted($"#{o.Index}  {o.Name}  ({o.Distance:F1} m)  [{o.Summary}]");
                    if (ImGui.IsItemHovered()) DrawMarker(o);
                }
        }
        Splitter("diag", ref diagHeight);
    }

    private static void DrawMarker(Lamp? l)
    {
        if (l == null || l.IsRoom) return;
        if (!Plugin.GameGui.WorldToScreen(l.Position + new Vector3(0f, 0.2f, 0f), out var sp)) return;

        var dl = ImGui.GetBackgroundDrawList();
        var t = (float)ImGui.GetTime();
        var r = 18f + 6f * MathF.Sin(t * 5f);
        var col = ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.1f, 1f));
        dl.AddCircle(sp, r, col, 32, 3f);
        dl.AddCircleFilled(sp, 4f, col, 12);
        dl.AddText(sp + new Vector2(r + 6f, -8f), col, l.Name);
    }

    private string search = "";
    private readonly HashSet<string> openGroups = new();
    private bool naming;
    private string newPresetName = "";

    private LampSetting Edit(Lamp l)
    {
        if (!plugin.Config.Lamps.TryGetValue(l.Key, out var s))
        {
            s = new LampSetting();
            plugin.Config.Lamps[l.Key] = s;
        }
        return s;
    }

    private void Commit(Lamp l)
    {
        plugin.Save();
        plugin.Scanner.Apply(l);
        plugin.Sync.QueueSet(l.Key);
    }

    private void Bulk(IEnumerable<Lamp> targets, Action<LampSetting> act)
    {
        foreach (var l in targets)
        {
            act(Edit(l));
            plugin.Scanner.Apply(l);
            plugin.Sync.QueueSet(l.Key);
        }
        plugin.Save();
    }

    private void DrawSync()
    {
        var cfg = plugin.Config;
        var sync = plugin.Sync;
        ImGui.TextWrapped("Other players must have this plugin and join the same room (same code). Settings are passed through a relay server.");
        var room = cfg.SyncRoom;
        ImGui.SetNextItemWidth(360f);
        if (ImGui.InputTextWithHint("Room code", "at least 6 characters, share it with your friends", ref room, 64, ImGuiInputTextFlags.Password)) { cfg.SyncRoom = room; plugin.Save(); }

        if (!sync.Running)
        {
            if (ImGui.Button("Connect")) { cfg.SyncEnabled = true; plugin.Save(); sync.Start(); }
        }
        else
        {
            if (ImGui.Button("Disconnect")) { cfg.SyncEnabled = false; plugin.Save(); sync.Stop(); }
        }
        ImGui.SameLine();
        ImGui.TextUnformatted($"{sync.Status}" + (sync.Running ? $"  -  {sync.Peers} player(s) in the room" : ""));
        ImGui.TextDisabled("The server only receives the hash of the code and the settings (no player names).");
    }

    private static LampSetting Clone(LampSetting s) => new()
    {
        On = s.On, Intensity = s.Intensity, UseColor = s.UseColor, HideModel = s.HideModel, R = s.R, G = s.G, B = s.B,
        Rainbow = s.Rainbow, RainbowPeriod = s.RainbowPeriod, RainbowWave = s.RainbowWave,
    };

    private bool IsOn(Lamp l) => !plugin.Config.Lamps.TryGetValue(l.Key, out var s) || s.On;

    private void SavePreset(string name, IEnumerable<Lamp> lamps)
    {
        var cfg = plugin.Config;
        var p = cfg.Presets.FirstOrDefault(x => x.Name == name);
        if (p == null) { p = new Preset { Name = name }; cfg.Presets.Add(p); }
        p.Lamps = new Dictionary<string, LampSetting>();
        foreach (var l in lamps)
            p.Lamps[l.Key] = cfg.Lamps.TryGetValue(l.Key, out var s) ? Clone(s) : new LampSetting();
        plugin.Save();
    }

    private void ApplyPreset(Preset p, IEnumerable<Lamp> lamps)
    {
        foreach (var l in lamps)
        {
            if (!p.Lamps.TryGetValue(l.Key, out var s)) continue;
            plugin.Config.Lamps[l.Key] = Clone(s);
            plugin.Scanner.Apply(l);
            plugin.Sync.QueueSet(l.Key);
        }
        plugin.Save();
    }

    private void DrawPresets(List<Lamp> lamps)
    {
        var cfg = plugin.Config;
        ImGui.TextDisabled("Presets (right-click a preset: update / delete)");

        Preset? toDelete = null;
        for (var i = 0; i < cfg.Presets.Count; i++)
        {
            var p = cfg.Presets[i];
            var w = ImGui.CalcTextSize(p.Name).X + 24f;
            if (i > 0)
            {
                ImGui.SameLine();
                if (ImGui.GetContentRegionAvail().X < w) ImGui.NewLine();
            }
            if (ImGui.Button($"{p.Name}##pre{i}")) ApplyPreset(p, lamps);
            if (ImGui.BeginPopupContextItem($"##prectx{i}"))
            {
                if (ImGui.Selectable($"Update with current state##u{i}")) SavePreset(p.Name, lamps);
                if (ImGui.Selectable($"Delete##d{i}")) toDelete = p;
                ImGui.EndPopup();
            }
        }
        if (toDelete != null) { cfg.Presets.Remove(toDelete); plugin.Save(); }

        if (cfg.Presets.Count > 0) ImGui.SameLine();
        if (!naming)
        {
            if (ImGui.Button("+ Save the current setup as a preset")) { naming = true; newPresetName = ""; }
        }
        else
        {
            ImGui.SetNextItemWidth(180f);
            ImGui.InputTextWithHint("##newpreset", "Name (e.g. Evening)", ref newPresetName, 40);
            ImGui.SameLine();
            if (ImGui.Button("OK##np") && newPresetName.Trim().Length > 0)
            {
                SavePreset(newPresetName.Trim(), lamps);
                naming = false;
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel##np")) naming = false;
        }

        if (ImGui.SmallButton("All on")) { Bulk(lamps, s => s.On = true); foreach (var a in plugin.Custom.Created.ToArray()) plugin.Store.SetOn(a, true); }
        ImGui.SameLine();
        if (ImGui.SmallButton("All off")) { Bulk(lamps, s => s.On = false); foreach (var a in plugin.Custom.Created.ToArray()) plugin.Store.SetOn(a, false); }
        ImGui.SameLine();
        if (ImGui.SmallButton("All RGB")) { Bulk(lamps.Where(l => l.Lights.Count > 0), s => { s.On = true; s.Rainbow = true; }); foreach (var a in plugin.Custom.Created.ToArray()) { plugin.Store.SetOn(a, true); plugin.Store.SetRainbow(a, true); } }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Rainbow on every lamp that has a light");
        ImGui.SameLine();
        if (ImGui.SmallButton("Stop RGB")) { Bulk(lamps.Where(l => l.Lights.Count > 0), s => s.Rainbow = false); foreach (var a in plugin.Custom.Created.ToArray()) plugin.Store.SetRainbow(a, false); }
        ImGui.SameLine();
        if (ImGui.SmallButton("Reset everything"))
        {
            foreach (var l in lamps)
            {
                plugin.Config.Lamps.Remove(l.Key);
                plugin.Scanner.Restore(l);
                plugin.Sync.QueueReset(l.Key);
            }
            plugin.Save();
        }
    }

    // The lights you created yourself, controlled like the furniture lamps (on / off, colour, RGB, intensity).
    private void DrawCustomGroup()
    {
        var c = plugin.Custom;
        var st = plugin.Store;
        var addrs = c.Created.ToArray();
        if (addrs.Length == 0) return;
        const string gid = "__mylights";
        var open = openGroups.Contains(gid);
        if (ImGui.SmallButton($"{(open ? "v" : ">")}##gomy"))
        {
            if (open) openGroups.Remove(gid); else openGroups.Add(gid);
        }
        ImGui.SameLine();
        var gon = addrs.All(st.IsOn);
        if (ImGui.Checkbox("##gonmy", ref gon)) foreach (var a in addrs) st.SetOn(a, gon);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Turn all your lights on / off");
        ImGui.SameLine();
        if (ImGui.Selectable($"My lights  ({addrs.Length})##gnmy", false, ImGuiSelectableFlags.None, new Vector2(250f, 0f)))
        {
            if (open) openGroups.Remove(gid); else openGroups.Add(gid);
        }
        ImGui.SameLine();
        var first = addrs[0];
        var gcol = st.FxOf(first).On ? st.FxOf(first).Base : c.GetColor(first);
        if (ImGui.ColorEdit3("##gcolmy", ref gcol, ImGuiColorEditFlags.NoInputs))
            foreach (var a in addrs) { st.ColorPicked(a, gcol); c.SetColor(a, gcol); }
        ImGui.SameLine();
        var grgb = addrs.All(a => st.FxOf(a).On);
        if (ImGui.Checkbox("RGB##grgbmy", ref grgb)) foreach (var a in addrs) st.SetRainbow(a, grgb);
        if (!open) return;

        ImGui.Indent(24f);
        foreach (var a in addrs)
        {
            var on = st.IsOn(a);
            if (ImGui.Checkbox($"##mon{a}", ref on)) st.SetOn(a, on);
            ImGui.SameLine();
            if (ImGui.Selectable($"{st.NameOf(a)}##mname{a}", editing && customSel == a, ImGuiSelectableFlags.None, new Vector2(150f, 0f))) BeginEdit(a);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Click to edit this light");
            ImGui.SameLine(190f);
            var inten = st.IntensityOf(a);
            ImGui.SetNextItemWidth(110f);
            if (ImGui.SliderFloat($"##mint{a}", ref inten, 0f, 10f, "%.2f")) st.SetIntensity(a, inten);
            ImGui.SameLine();
            var fx = st.FxOf(a);
            var col = fx.On ? fx.Base : c.GetColor(a);
            if (ImGui.ColorEdit3($"##mcol{a}", ref col, ImGuiColorEditFlags.NoInputs)) { st.ColorPicked(a, col); c.SetColor(a, col); }
            ImGui.SameLine();
            var rgb = fx.On;
            if (ImGui.Checkbox($"RGB##mrgb{a}", ref rgb)) st.SetRainbow(a, rgb);
        }
        ImGui.TextDisabled("Click a light's name to edit its position, shape and settings.");
        ImGui.Unindent(24f);
        ImGui.Spacing();
    }

    private void DrawLights(List<Lamp> lamps)
    {
        var cfg = plugin.Config;
        DrawPresets(lamps);
        ImGui.Separator();

        ImGui.SetNextItemWidth(220f);
        ImGui.InputTextWithHint("##cherche", "Search a lamp type", ref search, 64);
        ImGui.SameLine();
        ImGui.TextDisabled($"{lamps.Count} lamp(s)" + (plugin.Custom.Created.Count > 0 ? $" + {plugin.Custom.Created.Count} of yours" : ""));

        var q = search.Trim();
        var view = q.Length == 0
            ? lamps.ToList()
            : lamps.Where(l => l.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        var groups = view
            .GroupBy(l => l.Name)
            .Select(g => (Name: g.Key, Items: g.OrderBy(x => x.Distance).ToList()))
            .OrderBy(g => g.Items.Min(x => x.Distance))
            .ToList();

        var hovered = new List<Lamp>();
        using (var child = ImRaii.Child("##liste", new Vector2(0, mainHeight), true))
        {
            if (child.Success)
            {
                if (q.Length == 0 || "my lights".Contains(q, StringComparison.OrdinalIgnoreCase)) DrawCustomGroup();
                foreach (var g in groups)
                {
                    var items = g.Items;
                    var open = openGroups.Contains(g.Name);
                    var withLights = items.Where(l => l.Lights.Count > 0).ToList();

                    // --- Ligne du groupe ---
                    if (ImGui.SmallButton($"{(open ? "v" : ">")}##go{g.Name}"))
                    {
                        if (open) openGroups.Remove(g.Name); else openGroups.Add(g.Name);
                    }
                    ImGui.SameLine();
                    var gon = items.All(IsOn);
                    if (ImGui.Checkbox($"##gon{g.Name}", ref gon)) Bulk(items, s => s.On = gon);
                    if (ImGui.IsItemHovered()) { ImGui.SetTooltip("Turn the whole group on / off"); hovered.AddRange(items); }
                    ImGui.SameLine();
                    if (ImGui.Selectable($"{g.Name}  ({items.Count})##gn{g.Name}", false, ImGuiSelectableFlags.None, new Vector2(250f, 0f)))
                    {
                        if (open) openGroups.Remove(g.Name); else openGroups.Add(g.Name);
                    }
                    if (ImGui.IsItemHovered()) hovered.AddRange(items);

                    if (withLights.Count > 0)
                    {
                        ImGui.SameLine();
                        var mult = withLights.Average(l => cfg.Lamps.TryGetValue(l.Key, out var s) ? s.Intensity : 1f);
                        ImGui.SetNextItemWidth(110f);
                        if (ImGui.SliderFloat($"##gint{g.Name}", ref mult, 0f, 3f, "x%.2f"))
                            Bulk(withLights, s => s.Intensity = mult);
                        ImGui.SameLine();
                        var first = withLights[0];
                        var col = cfg.Lamps.TryGetValue(first.Key, out var fs) && fs.UseColor
                            ? new Vector3(fs.R, fs.G, fs.B)
                            : plugin.Scanner.OriginalColor(first);
                        if (ImGui.ColorEdit3($"##gcol{g.Name}", ref col, ImGuiColorEditFlags.NoInputs))
                            Bulk(withLights, s => { s.Rainbow = false; s.UseColor = true; s.R = col.X; s.G = col.Y; s.B = col.Z; });
                        ImGui.SameLine();
                        var rgb = withLights.All(l => cfg.Lamps.TryGetValue(l.Key, out var rs) && rs.Rainbow);
                        if (ImGui.Checkbox($"RGB##grgb{g.Name}", ref rgb)) Bulk(withLights, s => s.Rainbow = rgb);
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Rainbow (synced with the room)");
                    }

                    if (!open) continue;

                    // --- Detail du groupe ---
                    ImGui.Indent(24f);
                    if (withLights.Any(l => cfg.Lamps.TryGetValue(l.Key, out var rs) && rs.Rainbow))
                    {
                        var rf = withLights[0];
                        cfg.Lamps.TryGetValue(rf.Key, out var rfs);
                        var period = rfs?.RainbowPeriod ?? 10f;
                        var wave = rfs?.RainbowWave ?? 0f;
                        ImGui.SetNextItemWidth(160f);
                        if (ImGui.SliderFloat($"Cycle duration##gper{g.Name}", ref period, 1f, 60f, "%.0f s"))
                            Bulk(withLights, s => s.RainbowPeriod = period);
                        ImGui.SetNextItemWidth(160f);
                        if (ImGui.SliderFloat($"Wave##gwav{g.Name}", ref wave, 0f, 1f, "%.2f"))
                            Bulk(withLights, s => s.RainbowWave = wave);
                    }
                    if (withLights.Count > 0 && items.Any(l => l.Bg.Count > 0))
                    {
                        var hm = withLights.All(l => cfg.Lamps.TryGetValue(l.Key, out var s) && s.HideModel);
                        if (ImGui.Checkbox($"Also hide the model when off##ghm{g.Name}", ref hm))
                            Bulk(withLights, s => s.HideModel = hm);
                    }
                    else if (withLights.Count == 0)
                        ImGui.TextDisabled("No adjustable light: off = model hidden.");
                    ImGui.SameLine();
                    if (ImGui.SmallButton($"Reset group##gr{g.Name}"))
                    {
                        foreach (var l in items)
                        {
                            cfg.Lamps.Remove(l.Key);
                            plugin.Scanner.Restore(l);
                            plugin.Sync.QueueReset(l.Key);
                        }
                        plugin.Save();
                    }

                    foreach (var l in items)
                    {
                        cfg.Lamps.TryGetValue(l.Key, out var s);
                        var on = s?.On ?? true;
                        var pinned = pinnedKey == l.Key;

                        if (ImGui.Checkbox($"##on{l.Key}", ref on))
                        {
                            Edit(l).On = on;
                            Commit(l);
                        }
                        ImGui.SameLine();
                        if (ImGui.SmallButton($"{(pinned ? "Hide" : "Locate")}##b{l.Key}"))
                            pinnedKey = pinned ? "" : l.Key;
                        if (ImGui.IsItemHovered()) hovered.Add(l);
                        ImGui.SameLine();
                        if (ImGui.Selectable($"#{l.Index}{(l.IsRoom ? "" : $"  ({l.Distance:F1} m)")}##n{l.Key}", false, ImGuiSelectableFlags.None, new Vector2(120f, 0f)))
                            pinnedKey = pinned ? "" : l.Key;
                        if (ImGui.IsItemHovered()) hovered.Add(l);

                        if (l.Lights.Count > 0)
                        {
                            ImGui.SameLine();
                            var lm = s?.Intensity ?? 1f;
                            ImGui.SetNextItemWidth(110f);
                            if (ImGui.SliderFloat($"##int{l.Key}", ref lm, 0f, 3f, "x%.2f"))
                            {
                                Edit(l).Intensity = lm;
                                Commit(l);
                            }
                            ImGui.SameLine();
                            var lc = s is { UseColor: true } ? new Vector3(s.R, s.G, s.B) : plugin.Scanner.OriginalColor(l);
                            if (ImGui.ColorEdit3($"##col{l.Key}", ref lc, ImGuiColorEditFlags.NoInputs))
                            {
                                var e = Edit(l);
                                e.Rainbow = false; e.UseColor = true; e.R = lc.X; e.G = lc.Y; e.B = lc.Z;
                                Commit(l);
                            }
                        }
                    }
                    ImGui.Unindent(24f);
                    ImGui.Spacing();
                }
            }
        }
        Splitter("main", ref mainHeight);

        // Reperes a l'ecran : lampes survolees, sinon lampe epinglee.
        if (hovered.Count > 0)
            foreach (var l in hovered) DrawMarker(l);
        else if (pinnedKey.Length > 0)
            DrawMarker(lamps.FirstOrDefault(x => x.Key == pinnedKey));
    }

    public override void Draw()
    {
        var lamps = plugin.Scanner.Lamps;
        var sync = plugin.Sync;

        if (!ImGui.BeginTabBar("##tabs")) return;

        if (ImGui.BeginTabItem("Lights"))
        {
            DrawAddLight();
            if (editing)
            {
                DrawLightEditor();
                ImGui.Separator();
            }
            if (lamps.Count == 0 && plugin.Custom.Created.Count == 0)
                ImGui.TextWrapped("No lamp found. Go to your apartment (housing interior).");
            else
                DrawLights(lamps);
            ImGui.TextDisabled(sync.Running ? $"Sync : {sync.Status} ({sync.Peers} player(s) in the room)" : "Sync off: other players do not see your changes (Sync tab).");
            ImGui.EndTabItem();
        }
        if (ImGui.BeginTabItem("Sync"))
        {
            DrawSync();
            ImGui.EndTabItem();
        }
        if (ImGui.BeginTabItem("Hide"))
        {
            DrawDiagnostic();
            ImGui.EndTabItem();
        }
        ImGui.EndTabBar();
    }
}
