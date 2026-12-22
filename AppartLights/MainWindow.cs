using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace AppartLights;

public sealed class MainWindow : Window
{
    private readonly Plugin plugin;
    private string pinnedKey = "";
    private float partsHeight = 220f;
    private float diagHeight = 150f;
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

    // ---------- look & feel ----------
    // Rules followed: one accent colour used sparingly (60-30-10), a 4/8 px spacing rhythm, labels aligned in columns,
    // related controls grouped (proximity), advanced options folded away (progressive disclosure), every icon has a tooltip,
    // destructive actions ask for confirmation, text and controls kept clearly readable (contrast).
    private static readonly Vector4 Accent = new(0.26f, 0.72f, 0.90f, 1f);
    private static readonly Vector4 AccentDim = new(0.14f, 0.42f, 0.56f, 1f);
    private static readonly Vector4 Muted = new(0.66f, 0.69f, 0.74f, 1f);
    private static readonly Vector4 Good = new(0.40f, 0.86f, 0.56f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.42f, 0.42f, 1f);
    private const float LabelW = 118f;
    private const float IconW = 34f;   // width of one small icon button
    private const float TypedW = 64f;  // width of the typed value box
    private const float SliderW = 240f;
    private bool confirmDelete;

    private static void Tip(string text)
    {
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(text);
    }

    private static bool IconBtn(FontAwesomeIcon icon, string tip, string id)
    {
        ImGui.PushID(id);
        var r = ImGuiComponents.IconButton(icon);
        ImGui.PopID();
        Tip(tip);
        return r;
    }

    // The one main action of a screen: accent colour, icon and text.
    private static bool PrimaryBtn(FontAwesomeIcon icon, string text, string id)
    {
        using var c1 = ImRaii.PushColor(ImGuiCol.Button, AccentDim);
        using var c2 = ImRaii.PushColor(ImGuiCol.ButtonHovered, Accent * new Vector4(0.8f, 0.8f, 0.8f, 1f));
        using var c3 = ImRaii.PushColor(ImGuiCol.ButtonActive, Accent);
        ImGui.PushID(id);
        var r = ImGuiComponents.IconButtonWithText(icon, text);
        ImGui.PopID();
        return r;
    }

    private static bool DangerBtn(string text)
    {
        using var c1 = ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.55f, 0.18f, 0.18f, 1f));
        using var c2 = ImRaii.PushColor(ImGuiCol.ButtonHovered, new Vector4(0.75f, 0.25f, 0.25f, 1f));
        return ImGui.Button(text);
    }

    private static void Section(string text)
    {
        ImGui.Spacing();
        ImGui.TextColored(Accent, text);
        ImGui.Separator();
    }

    // Width left for a control after the label column. Two icon buttons (copy / paste) are always kept free at the
    // right of every row, so that all the controls end on the same edge.
    private static float RowW() => Math.Max(160f, ImGui.GetContentRegionAvail().X - 2f * (IconW + 8f));

    private static bool SliderRow(string label, ref float v, float min, float max, string fmt, string tip = "")
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        if (tip.Length > 0) Tip(tip);
        ImGui.SameLine(LabelW);
        ImGui.SetNextItemWidth(Math.Max(80f, RowW() - TypedW - 8f));
        var r = ImGui.SliderFloat($"##{label}", ref v, min, max, fmt);
        if (tip.Length > 0) Tip(tip);
        // The same value, typed.
        ImGui.SameLine();
        ImGui.SetNextItemWidth(TypedW);
        var typed = v;
        if (ImGui.InputFloat($"##{label}t", ref typed, 0f, 0f, "%.2f", ImGuiInputTextFlags.None))
        {
            v = Math.Clamp(typed, min, max);
            r = true;
        }
        Tip("Type a value");
        return r;
    }

    private static bool ComboRow(string label, ref int idx, string[] items)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        ImGui.SameLine(LabelW);
        ImGui.SetNextItemWidth(RowW());
        return ImGui.Combo($"##{label}", ref idx, items, items.Length);
    }

    private void DrawSyncChip()
    {
        var sync = plugin.Sync;
        var text = sync.Running ? $"Sync: {sync.Peers} player(s)" : "Sync off";
        var w = ImGui.CalcTextSize(text).X + 22f;
        ImGui.SameLine();
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0f, ImGui.GetContentRegionAvail().X - w));
        var p = ImGui.GetCursorScreenPos();
        var h = ImGui.GetTextLineHeight();
        ImGui.GetWindowDrawList().AddCircleFilled(new Vector2(p.X + 6f, p.Y + h * 0.5f + 3f), 5f, ImGui.GetColorU32(sync.Running ? Good : Muted), 16);
        ImGui.Dummy(new Vector2(16f, h));
        ImGui.SameLine();
        ImGui.TextColored(sync.Running ? Good : Muted, text);
        Tip(sync.Running ? sync.Status : "Other players do not see your changes. Open the Sync tab to connect.");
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
    // Which end of a bar stays put when its length changes: 0 centre, 1 start (-X end), 2 end (+X end). Kept for this session.
    private readonly Dictionary<nint, int> pivot = new();
    private Quaternion customRot = Quaternion.Identity;   // exact rotation (kept as is unless the Orientation / Tilt sliders move)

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
        customRot = rot;
    }

    // ---------- custom lights: add / edit ----------

    private bool editing;
    private string selectedFolder = "";           // highlighted folder: new lights go into it
    private nint selectedLight;                   // highlighted light
    private nint dragAddr;                       // light being dragged into a category
    private readonly List<(Vector2 min, Vector2 max, string cat)> dropRects = new();
    private bool pendingUpdate;
    private float spawnStep = 1f;
    private string renameCat = "", renameBuf = "";
    private bool openRename;
    private string? deleteCat;
    private bool choosingType;

    private void BeginEdit(nint addr)
    {
        confirmDelete = false;
        SelectLight(addr);
        editing = true;
        choosingType = false;
        selectedLight = addr;
        selectedFolder = plugin.Store.CategoryOf(addr);
        if (Editor != null) Editor.IsOpen = true;
        var g = plugin.Gizmo;
        g.Enabled = true;
        g.Outline = true;
        g.Target = addr;
    }

    private void EndEdit()
    {
        confirmDelete = false;
        editing = false;
        choosingType = false;
        customSel = 0;
        if (Editor != null) Editor.IsOpen = false;
        var g = plugin.Gizmo;
        g.Enabled = false;
        g.Outline = false;
        g.Target = 0;
    }

    // The window follows the game UI: hidden with it, while the light effects stay visible.
    public override bool DrawConditions() => !Plugin.GameGui.GameUiHidden;

    public override void OnClose() => EndEdit();

    private static void YawPitchOf(Quaternion rot, out float yaw, out float pitch)
    {
        var fwd = Vector3.Transform(Vector3.UnitZ, rot);
        yaw = MathF.Atan2(fwd.X, fwd.Z) * 180f / MathF.PI;
        pitch = MathF.Asin(Math.Clamp(-fwd.Y, -1f, 1f)) * 180f / MathF.PI;
    }

    // Horizontal direction that goes to the right on your screen, around a point in the world.
    private static Vector3 ScreenRight(Vector3 p)
    {
        var gg = Plugin.GameGui;
        if (gg.WorldToScreen(p, out var s0) && gg.WorldToScreen(p + Vector3.UnitX, out var sx) && gg.WorldToScreen(p + Vector3.UnitZ, out var sz))
        {
            var v = new Vector3(sx.X - s0.X, 0f, sz.X - s0.X);
            if (v.LengthSquared() > 1e-6f) return Vector3.Normalize(v);
        }
        return Vector3.UnitX;
    }

    // A new light with the same settings as `src` (colour, intensity, range, shape, rainbow, on/off, category).
    private nint CloneLight(nint src, Vector3 offset, Quaternion? newRot = null)
    {
        EnsureFolder();
        var c = plugin.Custom;
        var st = plugin.Store;
        if (!c.GetParams(src, out var rgb, out _, out var range, out var ft, out var fo)) return 0;
        c.GetRender(src, out var shape, out _);
        c.GetTransform(src, out var pos, out var rot, out var sc);
        YawPitchOf(rot, out var yaw, out var pitch);
        var f = st.FxOf(src);
        var col = f.On ? f.Base : rgb;
        var addr = c.Create(pos + offset, col, st.IntensityOf(src), range, plugin.Scanner.RoomLightParent, shape, sc.X, yaw, pitch, ft, fo);
        if (addr == 0) { customMsg = "Failed: " + c.Status; return 0; }
        c.SetTransform(addr, pos + offset, newRot ?? rot, sc); // exact rotation, not just yaw / pitch

        // The copy keeps the name and takes the next free number: "Light 1" -> "Light 3" if "Light 2" exists.
        var used = new HashSet<string>(st.Names.Values);
        var srcName = st.NameOf(src);
        var mt = System.Text.RegularExpressions.Regex.Match(srcName, @"^(.*?)\s*(\d+)$");
        var baseName = mt.Success && mt.Groups[1].Value.Length > 0 ? mt.Groups[1].Value : srcName;
        var n = mt.Success && mt.Groups[1].Value.Length > 0 ? 1 : 2;
        while (used.Contains($"{baseName} {n}")) n++;
        st.Names[addr] = $"{baseName} {n}";

        var nf = st.FxOf(addr);
        nf.On = f.On; nf.Period = f.Period; nf.Wave = f.Wave; nf.Base = col;
        st.SetCategory(addr, st.CategoryOf(src));
        if (f.Off) st.SetOn(addr, false);
        return addr;
    }

    private void StartEditing(nint addr)
    {
        if (addr == 0) return;
        openGroups.Add("__cat:" + plugin.Store.CategoryOf(addr));
        BeginEdit(addr);
    }

    private void DuplicateLight(nint src) => StartEditing(CloneLight(src, Vector3.Zero));

    // New light next to `src`, to its left (sign -1) or right (+1) as you see it on screen.
    // The new light is placed along the light's own axis (not the world's), so LED strips line up end to end:
    // for a line the offset is exactly its length, for the other shapes it is the chosen step.
    private void SpawnBeside(nint src, int sign)
    {
        var c = plugin.Custom;
        c.GetRender(src, out var shape, out _);
        c.GetTransform(src, out _, out var rot, out var sc);
        var ax = Vector3.Transform(Vector3.UnitX, rot);
        var dist = shape == 5 ? sc.X : spawnStep;
        var n = CloneLight(src, ax * (dist * sign));
        if (shape == 5 && n != 0) pivot[n] = sign > 0 ? 1 : 2; // the end touching the previous bar stays fixed
        StartEditing(n);
    }

    // Next segment of a strip: starts where this bar ends. dir: 0 straight, 1 left, 2 right, 3 up, 4 down (90 degree corners).
    private void ExtendStrip(nint src, int dir)
    {
        var c = plugin.Custom;
        c.GetTransform(src, out var pos, out var rot, out var sc);
        var ax = Vector3.Normalize(Vector3.Transform(Vector3.UnitX, rot));
        var turn = Quaternion.Identity;
        const float quarter = MathF.PI / 2f;
        if (dir == 1 || dir == 2) turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, dir == 1 ? quarter : -quarter);
        else if (dir == 3 || dir == 4)
        {
            var axis = Vector3.Cross(ax, Vector3.UnitY);
            axis = axis.LengthSquared() > 1e-6f ? Vector3.Normalize(axis) : Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, rot));
            turn = Quaternion.CreateFromAxisAngle(axis, dir == 3 ? quarter : -quarter);
        }
        var newRot = Quaternion.Normalize(Quaternion.Concatenate(rot, turn));
        var nax = Vector3.Normalize(Vector3.Transform(Vector3.UnitX, newRot));
        var half = sc.X * 0.5f;
        // new centre = end of this bar + half a bar along the new direction
        var offset = ax * half + nax * half;
        var n = CloneLight(src, offset, newRot);
        if (n != 0) pivot[n] = 1; // its start touches the previous bar: it stays fixed when the length changes
        StartEditing(n);
    }

    // Copy / paste of one value between lights (colour, intensity, range, falloff).
    private bool clipCol, clipInt, clipRange, clipFall;
    private Vector3 clipRgb;
    private float clipIntV, clipRangeV, clipFallV;
    private int clipFallType;

    private bool HasClip(int attr) => attr switch { 1 => clipCol, 2 => clipInt, 3 => clipRange, _ => clipFall };

    private void CopyAttr(int attr)
    {
        switch (attr)
        {
            case 1: clipRgb = customRgb; clipCol = true; break;
            case 2: clipIntV = customInt; clipInt = true; break;
            case 3: clipRangeV = customRange; clipRange = true; break;
            case 4: clipFallType = customFalloffType; clipFallV = customFalloff; clipFall = true; break;
        }
    }

    private bool PasteAttr(int attr)
    {
        if (!HasClip(attr)) return false;
        switch (attr)
        {
            case 1: customRgb = clipRgb; plugin.Store.ColorPicked(customSel, customRgb); break;
            case 2: customInt = clipIntV; break;
            case 3: customRange = clipRangeV; break;
            case 4: customFalloffType = clipFallType; customFalloff = clipFallV; break;
        }
        return true;
    }

    // The two small buttons at the end of a row: copy this value / paste the copied one. True when something was pasted.
    private bool CopyPaste(int attr, string what)
    {
        ImGui.SameLine();
        if (IconBtn(FontAwesomeIcon.Copy, $"Copy the {what} of this light", "cp" + attr)) CopyAttr(attr);
        ImGui.SameLine();
        var has = HasClip(attr);
        var pasted = false;
        using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.4f, !has))
        {
            if (IconBtn(FontAwesomeIcon.Paste, has ? $"Paste the copied {what} on this light" : "Nothing copied yet: use the copy button on another light first", "pt" + attr) && has)
                pasted = PasteAttr(attr);
        }
        return pasted;
    }

    // A folder always exists as soon as there is a light: "My lights" is just the first one (and can be renamed or deleted).
    private void EnsureFolder()
    {
        var cfg = plugin.Config;
        if (cfg.Categories.Count > 0) return;
        cfg.Categories.Add("My lights");
        plugin.Save();
    }

    private void SpawnLight(int shape)
    {
        EnsureFolder();
        var c = plugin.Custom;
        customShape = shape;
        customRgb = Vector3.One; customInt = 1f; customRange = 8f; customFalloffType = 2; customFalloff = 1.1f;
        customLen = 3f; customYaw = 0f; customPitch = 0f;
        var pp = Plugin.ObjectTable.LocalPlayer?.Position ?? default;
        var addr = c.Create(pp + new Vector3(0f, customH, 0f), customRgb, customInt, customRange, plugin.Scanner.RoomLightParent, (uint)customShape, customLen, customYaw, customPitch, (uint)customFalloffType, customFalloff);
        if (addr == 0) { customMsg = "Failed: " + c.Status; choosingType = false; return; }
        plugin.Store.Names[addr] = plugin.Store.NewName();
        if (plugin.Config.Categories.Contains(selectedFolder)) plugin.Store.SetCategory(addr, selectedFolder);
        openGroups.Add("__cat:" + plugin.Store.CategoryOf(addr));
        customMsg = "";
        BeginEdit(addr);
    }

    // "Add light" at the top of the Lights tab: the one main action.
    private void DrawAddLight()
    {
        var c = plugin.Custom;
        if (!c.Ready)
        {
            ImGui.TextColored(Bad, "Custom lights unavailable: " + c.Status);
            DrawSyncChip();
            return;
        }
        if (!choosingType)
        {
            if (PrimaryBtn(FontAwesomeIcon.Plus, "Add light", "addlight")) choosingType = true;
            Tip("Create your own light: round, spot, panel or LED strip.");
            if (customMsg.Length > 0) { ImGui.SameLine(); ImGui.TextColored(Bad, customMsg); }
            DrawSyncChip();
            return;
        }
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Accent, "Which type of light?");
        ImGui.SameLine();
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Circle, "Round")) SpawnLight(2);
        Tip("Light in all directions (lamp, bulb).");
        ImGui.SameLine();
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Crosshairs, "Spot")) SpawnLight(3);
        Tip("Cone of light in one direction.");
        ImGui.SameLine();
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Square, "Panel")) SpawnLight(4);
        Tip("Flat rectangular light (ceiling panel, window).");
        ImGui.SameLine();
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Minus, "LED strip")) SpawnLight(5);
        Tip("Long line of light, for strips along a wall or furniture.");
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

        // Header: what we are editing + the way out.
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Accent, "Editing");
        ImGui.SameLine();
        ImGui.TextUnformatted(store.NameOf(customSel));
        ImGui.SameLine();
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0f, ImGui.GetContentRegionAvail().X - 90f));
        if (PrimaryBtn(FontAwesomeIcon.Check, "Done", "done")) { EndEdit(); return; }
        Tip("Close the editor (hides the gizmo and the outline).");
        ImGui.TextColored(Muted, "Move the light in the world with the gizmo, adjust it below, then click Done.");

        if (ImGui.CollapsingHeader("General", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var nm = store.NameOf(customSel);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Name");
            ImGui.SameLine(LabelW);
            ImGui.SetNextItemWidth(RowW());
            if (ImGui.InputText("##edn", ref nm, 40)) store.Names[customSel] = nm;

            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("State");
            ImGui.SameLine(LabelW);
            var selOn = store.IsOn(customSel);
            if (ImGui.Checkbox("On##edon", ref selOn)) store.SetOn(customSel, selOn);

            var catItems = plugin.Config.Categories.ToArray();
            var catIdx = Math.Max(0, plugin.Config.Categories.IndexOf(store.CategoryOf(customSel)));
            if (catItems.Length > 0 && ComboRow("Folder", ref catIdx, catItems))
                store.SetCategory(customSel, plugin.Config.Categories[catIdx]);

            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Settings");
            ImGui.SameLine(LabelW);
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Copy, "Copy all"))
                for (var k = 1; k <= 4; k++) CopyAttr(k);
            Tip("Copy the color, intensity, range and falloff of this light.");
            ImGui.SameLine();
            var hasAny = clipCol || clipInt || clipRange || clipFall;
            using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.4f, !hasAny))
            {
                if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Paste, "Paste all") && hasAny)
                {
                    for (var k = 1; k <= 4; k++) PasteAttr(k);
                    pendingUpdate = true;
                }
            }
            Tip(hasAny ? "Paste what you copied (color, intensity, range, falloff) on this light." : "Nothing copied yet: use Copy all on another light first.");

            var shapeNames = new[] { "Round", "Spot (cone)", "Panel (flat)", "LED strip (line)" };
            var shapeIdx = customShape - 2;
            if (ComboRow("Type", ref shapeIdx, shapeNames))
            {
                customShape = shapeIdx + 2;
                // changing the type = the light is recreated at the same place
                var pos = c.GetPosition(customSel);
                var keepName = store.NameOf(customSel);
                var keepCat = store.CategoryOf(customSel);
                var keepFx = store.FxOf(customSel);
                store.Forget(customSel);
                c.Destroy(customSel);
                customSel = c.Create(pos, customRgb, customInt, customRange, plugin.Scanner.RoomLightParent, (uint)customShape, customLen, customYaw, customPitch, (uint)customFalloffType, customFalloff);
                if (customSel == 0) { EndEdit(); return; }
                store.Names[customSel] = keepName;
                store.SetCategory(customSel, keepCat);
                store.Fx[customSel] = keepFx;
                if (keepFx.Off) c.SetIntensity(customSel, 0f);
                g.Target = customSel;
            }
        }

        if (g.Changed)
        {
            g.Changed = false;
            c.GetTransform(customSel, out _, out var gr, out var gs);
            var fwd = Vector3.Transform(Vector3.UnitZ, gr);
            customYaw = MathF.Atan2(fwd.X, fwd.Z) * 180f / MathF.PI;
            customPitch = MathF.Asin(Math.Clamp(-fwd.Y, -1f, 1f)) * 180f / MathF.PI;
            customLen = gs.X;
            customRot = gr;
        }

        var changed = pendingUpdate;
        pendingUpdate = false;
        if (ImGui.CollapsingHeader("Placement", ImGuiTreeNodeFlags.DefaultOpen))
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Gizmo");
            ImGui.SameLine(LabelW);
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
            if (IconBtn(FontAwesomeIcon.Crosshairs, "Bring the light to where you stand", "here"))
            {
                var pp = Plugin.ObjectTable.LocalPlayer?.Position ?? default;
                c.SetPosition(customSel, pp + new Vector3(0f, customH, 0f));
            }
            var rotMoved = SliderRow("Orientation", ref customYaw, -180f, 180f, "%.0f deg", "Rotation around the vertical axis.");
            rotMoved |= SliderRow("Tilt", ref customPitch, -90f, 90f, "%.0f deg", "Up / down angle.");
            if (rotMoved) customRot = Quaternion.CreateFromYawPitchRoll(customYaw * MathF.PI / 180f, customPitch * MathF.PI / 180f, 0f);
            changed |= rotMoved;
            if (customShape == 5)
            {
                changed |= SliderRow("Length", ref customLen, 0.2f, 20f, "%.1f m");
                var pv = pivot.TryGetValue(customSel, out var pvv) ? pvv : 0;
                if (ComboRow("Keep fixed", ref pv, new[] { "Centre", "Start (back end)", "End (front end)" })) pivot[customSel] = pv;
                Tip("Which end of the bar stays in place when you change its length. Set automatically for the bars added with Next segment / Add beside.");
            }

            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Add beside");
            ImGui.SameLine(LabelW);
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.ArrowLeft, "Left")) { SpawnBeside(customSel, -1); return; }
            Tip("New light with the same settings, to the left of this one (as you see it on screen).");
            ImGui.SameLine();
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.ArrowRight, "Right")) { SpawnBeside(customSel, 1); return; }
            Tip("New light with the same settings, to the right of this one (as you see it on screen).");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(80f);
            ImGui.InputFloat("##step", ref spawnStep, 0f, 0f, "%.1f m", ImGuiInputTextFlags.None);
            spawnStep = Math.Clamp(spawnStep, 0.1f, 50f);
            Tip("Distance between the two lights.");

            if (customShape == 5)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("Next segment");
                ImGui.SameLine(LabelW);
                if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Plus, "Straight")) { ExtendStrip(customSel, 0); return; }
                Tip("New bar that starts where this one ends, same direction.");
                ImGui.SameLine();
                if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.ArrowLeft, "Left##nx")) { ExtendStrip(customSel, 1); return; }
                Tip("New bar at the end of this one, turning left by 90 degrees (horizontal corner).");
                ImGui.SameLine();
                if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.ArrowRight, "Right##nx")) { ExtendStrip(customSel, 2); return; }
                Tip("New bar at the end of this one, turning right by 90 degrees (horizontal corner).");
                ImGui.SameLine();
                if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.ArrowUp, "Up")) { ExtendStrip(customSel, 3); return; }
                Tip("New bar at the end of this one, going up by 90 degrees.");
                ImGui.SameLine();
                if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.ArrowDown, "Down")) { ExtendStrip(customSel, 4); return; }
                Tip("New bar at the end of this one, going down by 90 degrees.");
            }
        }

        if (ImGui.CollapsingHeader("Color", ImGuiTreeNodeFlags.DefaultOpen))
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Color");
            ImGui.SameLine(LabelW);
            ImGui.SetNextItemWidth(Math.Max(150f, RowW() - 64f - 8f));
            var colorChanged = ImGui.ColorEdit3("##cc", ref customRgb, ImGuiColorEditFlags.None);
            changed |= colorChanged;
            if (colorChanged) store.ColorPicked(customSel, customRgb);
            var fx = store.FxOf(customSel);
            var rgbOn = fx.On;
            ImGui.SameLine();
            if (ImGui.Checkbox("RGB##crgb", ref rgbOn)) store.SetRainbow(customSel, rgbOn);
            Tip("Rainbow effect (synced with the room).");
            if (CopyPaste(1, "color")) changed = true;
            if (fx.On)
            {
                var per = fx.Period;
                if (SliderRow("Cycle duration", ref per, 1f, 60f, "%.0f s")) fx.Period = per;
                var wav = fx.Wave;
                if (SliderRow("Wave", ref wav, 0f, 1f, "%.2f", "Shifts the colour along the room so the rainbow travels.")) fx.Wave = wav;
            }
        }

        if (ImGui.CollapsingHeader("Light", ImGuiTreeNodeFlags.DefaultOpen))
        {
            changed |= SliderRow("Intensity", ref customInt, 0f, 10f, "%.2f");
            if (CopyPaste(2, "intensity")) changed = true;
            changed |= SliderRow("Range", ref customRange, 0.2f, 50f, "%.1f m", "How far the glow reaches (thickness of the glow around the light).");
            if (CopyPaste(3, "range")) changed = true;
            var fallNames = new[] { "Linear (soft)", "Quadratic", "Cubic (sharp)" };
            changed |= ComboRow("Falloff", ref customFalloffType, fallNames);
            changed |= SliderRow("Hardness", ref customFalloff, 0.1f, 8f, "%.1f", "How abruptly the light fades away.");
            if (CopyPaste(4, "falloff (type and hardness)")) changed = true;
        }

        if (changed)
        {
            var offNow = !store.IsOn(customSel);
            if (offNow) store.FxOf(customSel).RealIntensity = customInt;
            if (customShape == 5 && pivot.TryGetValue(customSel, out var pvt) && pvt != 0)
            {
                c.GetTransform(customSel, out var p0, out _, out var s0);
                if (MathF.Abs(s0.X - customLen) > 1e-4f)
                {
                    var axp = Vector3.Normalize(Vector3.Transform(Vector3.UnitX, customRot));
                    var side = pvt == 1 ? -1f : 1f;
                    var fixedPt = p0 + axp * (side * s0.X * 0.5f);
                    c.SetPosition(customSel, fixedPt - axp * (side * customLen * 0.5f));
                }
            }
            c.Update(customSel, customRgb, offNow ? 0f : customInt, customRange, customLen, customYaw, customPitch, (uint)customFalloffType, customFalloff, customRot);
        }

        if (ImGui.CollapsingHeader("Display (LED bar, outline)"))
        {
            var pOn = g.PictoBar;
            if (ImGui.Checkbox("LED bars (3D, hidden by walls)##gpc", ref pOn)) g.PictoBar = pOn;
            if (g.PictoBar)
            {
                var pw = g.PictoHideBehindWalls;
                if (ImGui.Checkbox("Hide behind walls##gpw", ref pw)) g.PictoHideBehindWalls = pw;
                var ph = g.PictoHalfWidth;
                if (SliderRow("Half-width", ref ph, 0f, 0.2f, "%.3f m")) g.PictoHalfWidth = ph;
                var pp2 = g.PictoPx;
                if (SliderRow("Thickness", ref pp2, 1f, 30f, "%.1f px")) g.PictoPx = pp2;
            }
        }

        ImGui.Spacing();
        if (!confirmDelete)
        {
            if (IconBtn(FontAwesomeIcon.Trash, "Delete this light", "del")) confirmDelete = true;
            ImGui.SameLine();
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Copy, "Duplicate")) { DuplicateLight(customSel); return; }
            Tip("New light with the same settings, at the same place (move it with the gizmo).");
        }
        else
        {
            ImGui.TextColored(Bad, "Delete this light?");
            ImGui.SameLine();
            if (DangerBtn("Yes, delete")) { c.Destroy(customSel); store.Forget(customSel); EndEdit(); return; }
            ImGui.SameLine();
            if (ImGui.Button("Keep it")) confirmDelete = false;
        }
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

        Section("Rooms");
        ImGui.TextWrapped("A room is a code you share with friends: they see what you do in the apartments that use it. Make one room per group of friends, then pick the room of each apartment below.");
        ImGui.Spacing();

        RoomInfo? del = null;
        foreach (var r in cfg.Rooms)
        {
            ImGui.PushID(r.Id);
            var en = r.Enabled;
            if (ImGui.Checkbox("##en", ref en)) { r.Enabled = en; plugin.Save(); sync.Refresh(); }
            Tip("Connected while checked.");
            ImGui.SameLine();
            var name = r.Name;
            ImGui.SetNextItemWidth(110f);
            if (ImGui.InputTextWithHint("##name", "name", ref name, 32)) { r.Name = name; plugin.Save(); }
            ImGui.SameLine();
            var code = r.Code;
            ImGui.SetNextItemWidth(150f);
            if (ImGui.InputTextWithHint("##code", "code (6+ chars)", ref code, 64, ImGuiInputTextFlags.Password)) { r.Code = code; plugin.Save(); }
            if (ImGui.IsItemDeactivatedAfterEdit()) sync.Refresh();
            Tip("Share it with your friends: it is the password of the room. Use a long one.");
            ImGui.SameLine();
            var ro = r.ReadOnly;
            if (ImGui.Checkbox("Read only", ref ro)) { r.ReadOnly = ro; plugin.Save(); }
            Tip("You see what the others do in this room, but nothing you do is sent to it.");
            ImGui.SameLine();
            if (!r.Enabled) ImGui.TextColored(Muted, "off");
            else if (sync.IsConnected(r.Id)) ImGui.TextColored(Good, $"{sync.PeersOf(r.Id)} online");
            else ImGui.TextColored(Muted, sync.StatusOf(r.Id));
            ImGui.SameLine();
            if (IconBtn(FontAwesomeIcon.Trash, "Delete this room", "delroom")) del = r;
            ImGui.PopID();
        }
        if (del != null)
        {
            cfg.Rooms.Remove(del);
            foreach (var k in cfg.HomeRoom.Where(kv => kv.Value == del.Id).Select(kv => kv.Key).ToList()) cfg.HomeRoom.Remove(k);
            if (cfg.DefaultRoomId == del.Id) cfg.DefaultRoomId = "";
            plugin.Save();
            sync.Refresh();
        }
        if (PrimaryBtn(FontAwesomeIcon.Plus, "Add room", "addroom"))
        {
            cfg.Rooms.Add(new RoomInfo { Name = "Room " + (cfg.Rooms.Count + 1) });
            plugin.Save();
        }

        Section("Apartments");
        var names = cfg.Rooms.Select(r => string.IsNullOrWhiteSpace(r.Name) ? "(unnamed)" : r.Name).ToArray();

        var home = LightStore.CurrentHome();
        if (home.Length == 0)
        {
            ImGui.TextColored(Muted, "Go inside an apartment to choose the room it uses.");
        }
        else
        {
            var items = new[] { "Use the default", "Local only" }.Concat(names).ToArray();
            var idx = 0;
            if (cfg.HomeRoom.TryGetValue(home, out var cur))
                idx = cur.Length == 0 ? 1 : Math.Max(1, cfg.Rooms.FindIndex(r => r.Id == cur) + 2);
            if (ComboRow("This apartment", ref idx, items))
            {
                if (idx == 0) cfg.HomeRoom.Remove(home);
                else cfg.HomeRoom[home] = idx == 1 ? "" : cfg.Rooms[idx - 2].Id;
                plugin.Save();
                sync.Reconnect();
            }
            Tip("The room that sees and receives the lights of the apartment you are in.");
        }

        var ditems = new[] { "Local only" }.Concat(names).ToArray();
        var didx = Math.Max(0, cfg.Rooms.FindIndex(r => r.Id == cfg.DefaultRoomId) + 1);
        if (ComboRow("Default room", ref didx, ditems))
        {
            cfg.DefaultRoomId = didx == 0 ? "" : cfg.Rooms[didx - 1].Id;
            plugin.Save();
            sync.Reconnect();
        }
        Tip("Used by every apartment you did not set above.");

        Section("Privacy");
        ImGui.TextColored(Muted, "The server only receives the hash of each code and the settings (no player names).");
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

    // Quick actions for every light + search.
    private void DrawToolbar(List<Lamp> lamps)
    {
        var c = plugin.Custom;
        if (IconBtn(FontAwesomeIcon.Lightbulb, "Turn everything on", "allon"))
        {
            Bulk(lamps, st => st.On = true);
            foreach (var a in c.Created.ToArray()) plugin.Store.SetOn(a, true);
        }
        ImGui.SameLine();
        if (IconBtn(FontAwesomeIcon.PowerOff, "Turn everything off", "alloff"))
        {
            Bulk(lamps, st => st.On = false);
            foreach (var a in c.Created.ToArray()) plugin.Store.SetOn(a, false);
        }
        ImGui.SameLine();
        if (IconBtn(FontAwesomeIcon.Rainbow, "Rainbow on every light", "allrgb"))
        {
            Bulk(lamps.Where(l => l.Lights.Count > 0), st => { st.On = true; st.Rainbow = true; });
            foreach (var a in c.Created.ToArray()) { plugin.Store.SetOn(a, true); plugin.Store.SetRainbow(a, true); }
        }
        ImGui.SameLine();
        if (IconBtn(FontAwesomeIcon.Stop, "Stop the rainbow everywhere", "stoprgb"))
        {
            Bulk(lamps.Where(l => l.Lights.Count > 0), st => st.Rainbow = false);
            foreach (var a in c.Created.ToArray()) plugin.Store.SetRainbow(a, false);
        }
        ImGui.SameLine();
        if (IconBtn(FontAwesomeIcon.Undo, "Reset the furniture lamps to their original state", "resetall")) ImGui.OpenPopup("##confirmreset");
        if (ImGui.BeginPopup("##confirmreset"))
        {
            ImGui.TextUnformatted("Reset every furniture lamp to its original state?");
            if (DangerBtn("Yes, reset"))
            {
                foreach (var l in lamps)
                {
                    plugin.Config.Lamps.Remove(l.Key);
                    plugin.Scanner.Restore(l);
                    plugin.Sync.QueueReset(l.Key);
                }
                plugin.Save();
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel##rc")) ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }
        ImGui.SameLine();
        if (IconBtn(FontAwesomeIcon.FolderPlus, "New folder: drag your lights into it", "newcat"))
        {
            EnsureFolder();
            var cfg = plugin.Config;
            var n = cfg.Categories.Count + 1;
            while (cfg.Categories.Contains("Folder " + n)) n++;
            var nm = "Folder " + n;
            cfg.Categories.Add(nm);
            plugin.Save();
            openGroups.Add("__cat:" + nm);
            renameCat = nm; renameBuf = nm; openRename = true;
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Max(120f, ImGui.GetContentRegionAvail().X - 110f));
        ImGui.InputTextWithHint("##cherche", "Search a lamp type", ref search, 64);
        ImGui.SameLine();
        ImGui.TextColored(Muted, $"{lamps.Count + plugin.Custom.Created.Count} light(s)");
    }

    private void DrawPresets(List<Lamp> lamps)
    {
        var cfg = plugin.Config;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Muted, "Presets");
        Tip("Click to apply. Right-click a preset to update or delete it.");

        Preset? toDelete = null;
        using (ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, 12f))
        {
            for (var i = 0; i < cfg.Presets.Count; i++)
            {
                var p = cfg.Presets[i];
                var w = ImGui.CalcTextSize(p.Name).X + 32f;
                ImGui.SameLine();
                if (ImGui.GetContentRegionAvail().X < w) ImGui.NewLine();
                if (ImGui.Button($"{p.Name}##pre{i}")) ApplyPreset(p, lamps);
                if (ImGui.BeginPopupContextItem($"##prectx{i}"))
                {
                    if (ImGui.Selectable($"Update with current state##u{i}")) SavePreset(p.Name, lamps);
                    if (ImGui.Selectable($"Delete##d{i}")) toDelete = p;
                    ImGui.EndPopup();
                }
            }
        }
        if (toDelete != null) { cfg.Presets.Remove(toDelete); plugin.Save(); }

        ImGui.SameLine();
        if (!naming)
        {
            if (IconBtn(FontAwesomeIcon.Plus, "Save the current setup as a preset", "newpreset")) { naming = true; newPresetName = ""; }
        }
        else
        {
            ImGui.SetNextItemWidth(160f);
            ImGui.InputTextWithHint("##newpreset", "Name (e.g. Evening)", ref newPresetName, 40);
            ImGui.SameLine();
            if (ImGui.Button("Save##np") && newPresetName.Trim().Length > 0)
            {
                SavePreset(newPresetName.Trim(), lamps);
                naming = false;
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel##np")) naming = false;
        }
    }

    // The lights you created yourself, in folders you make (drag a light onto a folder to move it).
    private void DrawCustomGroups()
    {
        var c = plugin.Custom;
        var st = plugin.Store;
        var cfg = plugin.Config;
        var all = c.Created.ToArray();
        if (all.Length > 0) EnsureFolder();
        if (all.Length == 0 && cfg.Categories.Count <= 1) return;
        dropRects.Clear();
        var canDelete = cfg.Categories.Count > 1;
        var folders = cfg.Categories.ToList();
        for (var i = 0; i < folders.Count; i++)
        {
            var folder = folders[i];
            DrawLightGroup(folder, all.Where(a => st.CategoryOf(a) == folder).ToArray(), canDelete, i == 0);
        }

        if (deleteCat != null)
        {
            var d = deleteCat;
            deleteCat = null;
            if (cfg.Categories.Count > 1)
            {
                cfg.Categories.Remove(d);
                if (selectedFolder == d) selectedFolder = cfg.Categories[0];
                foreach (var k in cfg.LightCategory.Where(kv => kv.Value == d).Select(kv => kv.Key).ToList()) cfg.LightCategory.Remove(k);
                plugin.Save();
            }
        }
        HandleDrop();
    }

    private void HandleDrop()
    {
        if (dragAddr == 0) return;
        var c = plugin.Custom;
        var st = plugin.Store;
        if (!c.Created.Contains(dragAddr)) { dragAddr = 0; return; }
        var mp = ImGui.GetMousePos();
        string? target = null;
        foreach (var (mn, mx, cat) in dropRects)
        {
            if (mp.X < mn.X || mp.X > mx.X || mp.Y < mn.Y || mp.Y > mx.Y) continue;
            target = cat;
            ImGui.GetWindowDrawList().AddRect(mn, mx, ImGui.GetColorU32(Accent), 4f);
            break;
        }
        ImGui.SetTooltip(target == null ? $"Moving {st.NameOf(dragAddr)}: drop it on a folder" : $"Move {st.NameOf(dragAddr)} to {target}");
        if (ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            if (target != null && st.CategoryOf(dragAddr) != target)
            {
                st.SetCategory(dragAddr, target);
                openGroups.Add("__cat:" + target);
            }
            dragAddr = 0;
        }
        else if (!ImGui.IsMouseDown(ImGuiMouseButton.Left)) dragAddr = 0;
    }

    private void RenameCategory(string old, string name)
    {
        var cfg = plugin.Config;
        name = name.Trim();
        if (name.Length == 0 || name == old) return;
        if (cfg.Categories.Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase))) return;
        var i = cfg.Categories.IndexOf(old);
        if (i < 0) return;
        cfg.Categories[i] = name;
        foreach (var k in cfg.LightCategory.Where(kv => kv.Value == old).Select(kv => kv.Key).ToList()) cfg.LightCategory[k] = name;
        if (openGroups.Remove("__cat:" + old)) openGroups.Add("__cat:" + name);
        if (selectedFolder == old) selectedFolder = name;
        plugin.Save();
    }

    // One folder: a header bar (on / off, colour and rainbow for all its lights), then its lights indented under a guide line.
    private void DrawLightGroup(string cat, nint[] addrs, bool canDelete, bool first)
    {
        var c = plugin.Custom;
        var st = plugin.Store;
        var gid = "__cat:" + cat;
        var open = openGroups.Contains(gid);
        var wp = ImGui.GetWindowPos();
        var ww = ImGui.GetWindowWidth();
        if (!first) ImGui.Dummy(new Vector2(0f, 6f)); // air between two folders: they are siblings, not nested
        var top = ImGui.GetCursorScreenPos().Y;
        var x0 = ImGui.GetCursorScreenPos().X;
        var x1 = x0 + ImGui.GetContentRegionAvail().X;
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(new Vector2(x0 - 3f, top - 3f), new Vector2(x1, top + ImGui.GetFrameHeight() + 3f),
            ImGui.GetColorU32(new Vector4(AccentDim.X, AccentDim.Y, AccentDim.Z, selectedFolder == cat ? 0.75f : 0.30f)), 5f);
        if (selectedFolder == cat)
            dl.AddRect(new Vector2(x0 - 3f, top - 3f), new Vector2(x1, top + ImGui.GetFrameHeight() + 3f),
                ImGui.GetColorU32(Accent), 5f);

        if (ImGui.SmallButton($"{(open ? "v" : ">")}##go{cat}"))
        {
            if (open) openGroups.Remove(gid); else openGroups.Add(gid);
        }
        ImGui.SameLine();
        if (addrs.Length > 0)
        {
            var gon = addrs.All(st.IsOn);
            if (ImGui.Checkbox($"##gon{cat}", ref gon)) foreach (var a in addrs) st.SetOn(a, gon);
            Tip("Turn all the lights of this folder on / off");
        }
        else ImGui.Dummy(new Vector2(ImGui.GetFrameHeight(), ImGui.GetFrameHeight()));
        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Text, Accent);
        var clicked = ImGui.Selectable($"{cat}  ({addrs.Length})##gn{cat}", false, ImGuiSelectableFlags.None, new Vector2(GroupNameW, 0f));
        ImGui.PopStyleColor();
        if (clicked)
        {
            selectedFolder = cat;
            selectedLight = 0;
            if (open) openGroups.Remove(gid); else openGroups.Add(gid);
        }
        if (addrs.Length > 0)
        {
            ImGui.SameLine();
            var f0 = addrs[0];
            var gcol = st.FxOf(f0).On ? st.FxOf(f0).Base : c.GetColor(f0);
            if (ImGui.ColorEdit3($"##gcol{cat}", ref gcol, ImGuiColorEditFlags.NoInputs))
                foreach (var a in addrs) { st.ColorPicked(a, gcol); c.SetColor(a, gcol); }
            Tip("Color of all the lights of this folder");
            ImGui.SameLine();
            var grgb = addrs.All(a => st.FxOf(a).On);
            if (ImGui.Checkbox($"RGB##grgb{cat}", ref grgb)) foreach (var a in addrs) st.SetRainbow(a, grgb);
            Tip("Rainbow (synced with the room)");
        }
        ImGui.SameLine();
        if (IconBtn(FontAwesomeIcon.Pen, "Rename this folder", "ren" + cat)) { renameCat = cat; renameBuf = cat; openRename = true; }
        if (canDelete)
        {
            ImGui.SameLine();
            if (IconBtn(FontAwesomeIcon.Trash, "Delete this folder (its lights move to the first folder)", "delc" + cat)) deleteCat = cat;
        }
        dropRects.Add((new Vector2(wp.X, top - 3f), new Vector2(wp.X + ww, ImGui.GetCursorScreenPos().Y), cat));
        if (!open) return;

        ImGui.Indent(24f);
        var rowsTop = ImGui.GetCursorScreenPos().Y;
        if (addrs.Length == 0) ImGui.TextColored(Muted, "Empty: drag lights here.");
        foreach (var a in addrs)
        {
            var rowTop = ImGui.GetCursorScreenPos().Y;
            var on = st.IsOn(a);
            if (ImGui.Checkbox($"##mon{a}", ref on)) st.SetOn(a, on);
            ImGui.SameLine();
            ImGui.Selectable($"{st.NameOf(a)}##mname{a}", selectedLight == a, ImGuiSelectableFlags.None, new Vector2(GroupNameW - 24f, 0f));
            if (ImGui.IsItemHovered()) plugin.Gizmo.HoverTarget = a;
            if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 6f)) dragAddr = a;
            if (ImGui.IsItemDeactivated() && ImGui.IsItemHovered() && dragAddr == 0)
            {
                selectedLight = a;
                selectedFolder = cat;
            }
            Tip("Click to select (new lights go into its folder), drag to move into another folder");
            ImGui.SameLine();
            var inten = st.IntensityOf(a);
            ImGui.SetNextItemWidth(110f);
            if (ImGui.SliderFloat($"##mint{a}", ref inten, 0f, 10f, "%.2f")) st.SetIntensity(a, inten);
            Tip("Intensity (Ctrl+click to type a value)");
            ImGui.SameLine();
            var fx = st.FxOf(a);
            var col = fx.On ? fx.Base : c.GetColor(a);
            if (ImGui.ColorEdit3($"##mcol{a}", ref col, ImGuiColorEditFlags.NoInputs)) { st.ColorPicked(a, col); c.SetColor(a, col); }
            ImGui.SameLine();
            var rgb = fx.On;
            if (ImGui.Checkbox($"RGB##mrgb{a}", ref rgb)) st.SetRainbow(a, rgb);
            ImGui.SameLine();
            if (IconBtn(FontAwesomeIcon.Pen, "Edit this light", "edt" + a)) BeginEdit(a);
            ImGui.SameLine();
            if (IconBtn(FontAwesomeIcon.Copy, "Duplicate this light", "dup" + a)) DuplicateLight(a);
            dropRects.Add((new Vector2(wp.X, rowTop - 2f), new Vector2(wp.X + ww, ImGui.GetCursorScreenPos().Y), cat));
        }
        ImGui.Unindent(24f);
        var rowsBottom = ImGui.GetCursorScreenPos().Y;
        if (rowsBottom > rowsTop + 4f)
            dl.AddLine(new Vector2(x0 + 12f, rowsTop), new Vector2(x0 + 12f, rowsBottom - 6f), ImGui.GetColorU32(Muted * new Vector4(1f, 1f, 1f, 0.45f)), 1f);
        ImGui.Spacing();
    }

    private const float GroupNameW = 200f;

    private void DrawLights(List<Lamp> lamps)
    {
        var cfg = plugin.Config;
        DrawToolbar(lamps);
        DrawPresets(lamps);
        ImGui.Separator();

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
        // The list fills the rest of the window, so it follows the size of the window.
        var listHeight = Math.Max(150f, ImGui.GetContentRegionAvail().Y - 4f);
        using (var child = ImRaii.Child("##liste", new Vector2(0, listHeight), true))
        {
            if (child.Success)
            {
                if (q.Length == 0) DrawCustomGroups();

                // The lights of the apartment itself (vanilla) live in their own folder.
                var vOpen = q.Length > 0 || openGroups.Contains("__vanilla");
                if (groups.Count > 0 && q.Length == 0)
                {
                    ImGui.Dummy(new Vector2(0f, 6f));
                    var vTop = ImGui.GetCursorScreenPos().Y;
                    var vx0 = ImGui.GetCursorScreenPos().X;
                    var vx1 = vx0 + ImGui.GetContentRegionAvail().X;
                    ImGui.GetWindowDrawList().AddRectFilled(new Vector2(vx0 - 3f, vTop - 3f), new Vector2(vx1, vTop + ImGui.GetFrameHeight() + 3f),
                        ImGui.GetColorU32(new Vector4(AccentDim.X, AccentDim.Y, AccentDim.Z, 0.30f)), 5f);
                    if (ImGui.SmallButton($"{(vOpen ? "v" : ">")}##govanilla"))
                    {
                        if (vOpen) openGroups.Remove("__vanilla"); else openGroups.Add("__vanilla");
                    }
                    ImGui.SameLine();
                    var von = view.All(IsOn);
                    if (ImGui.Checkbox("##gonvanilla", ref von)) Bulk(view, s => s.On = von);
                    Tip("Turn all the vanilla lights on / off");
                    ImGui.SameLine();
                    ImGui.PushStyleColor(ImGuiCol.Text, Accent);
                    var vClicked = ImGui.Selectable($"Vanilla  ({view.Count})##gnvanilla", false, ImGuiSelectableFlags.None, new Vector2(GroupNameW, 0f));
                    ImGui.PopStyleColor();
                    if (vClicked)
                    {
                        if (vOpen) openGroups.Remove("__vanilla"); else openGroups.Add("__vanilla");
                    }
                    Tip("The lights and furniture that come with the apartment.");
                }
                var vIndented = q.Length == 0 && vOpen && groups.Count > 0;
                if (vIndented) ImGui.Indent(12f);
                if (vOpen)
                foreach (var g in groups)
                {
                    var items = g.Items;
                    var open = openGroups.Contains(g.Name);
                    var withLights = items.Where(l => l.Lights.Count > 0).ToList();

                    // --- Group row ---
                    if (ImGui.SmallButton($"{(open ? "v" : ">")}##go{g.Name}"))
                    {
                        if (open) openGroups.Remove(g.Name); else openGroups.Add(g.Name);
                    }
                    ImGui.SameLine();
                    var gon = items.All(IsOn);
                    if (ImGui.Checkbox($"##gon{g.Name}", ref gon)) Bulk(items, s => s.On = gon);
                    if (ImGui.IsItemHovered()) { ImGui.SetTooltip("Turn the whole group on / off"); hovered.AddRange(items); }
                    ImGui.SameLine();
                    if (ImGui.Selectable($"{g.Name}  ({items.Count})##gn{g.Name}", false, ImGuiSelectableFlags.None, new Vector2(GroupNameW, 0f)))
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
                        Tip("Intensity of the whole group (x the original)");
                        ImGui.SameLine();
                        var first = withLights[0];
                        var col = cfg.Lamps.TryGetValue(first.Key, out var fs) && fs.UseColor
                            ? new Vector3(fs.R, fs.G, fs.B)
                            : plugin.Scanner.OriginalColor(first);
                        if (ImGui.ColorEdit3($"##gcol{g.Name}", ref col, ImGuiColorEditFlags.NoInputs))
                            Bulk(withLights, s => { s.Rainbow = false; s.UseColor = true; s.R = col.X; s.G = col.Y; s.B = col.Z; });
                        Tip("Color of the whole group");
                        ImGui.SameLine();
                        var rgb = withLights.All(l => cfg.Lamps.TryGetValue(l.Key, out var rs) && rs.Rainbow);
                        if (ImGui.Checkbox($"RGB##grgb{g.Name}", ref rgb)) Bulk(withLights, s => s.Rainbow = rgb);
                        Tip("Rainbow (synced with the room)");
                    }

                    if (!open) continue;

                    // --- Group detail ---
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
                        ImGui.TextColored(Muted, "No adjustable light: off = model hidden.");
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
                        if (ImGui.Selectable($"#{l.Index}{(l.IsRoom ? "" : $"  ({l.Distance:F1} m)")}##n{l.Key}", pinned, ImGuiSelectableFlags.None, new Vector2(GroupNameW - 24f, 0f)))
                            pinnedKey = pinned ? "" : l.Key;
                        Tip("Click to locate it on screen");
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
                if (vIndented) ImGui.Unindent(12f);
            }
        }

        if (openRename) { ImGui.OpenPopup("##rencat"); openRename = false; }
        if (ImGui.BeginPopup("##rencat"))
        {
            ImGui.TextUnformatted("Folder name");
            ImGui.SetNextItemWidth(200f);
            var enter = ImGui.InputText("##renamebuf", ref renameBuf, 32, ImGuiInputTextFlags.EnterReturnsTrue);
            if (PrimaryBtn(FontAwesomeIcon.Check, "OK", "renok") || enter)
            {
                RenameCategory(renameCat, renameBuf);
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel##renc")) ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }

        // On-screen markers: hovered lamps, otherwise the pinned lamp.
        if (hovered.Count > 0)
            foreach (var l in hovered) DrawMarker(l);
        else if (pinnedKey.Length > 0)
            DrawMarker(lamps.FirstOrDefault(x => x.Key == pinnedKey));
    }

    private sealed class StyleScope : IDisposable
    {
        private readonly List<IDisposable> items = new();
        public void Add(IDisposable d) => items.Add(d);
        public void Dispose()
        {
            for (var i = items.Count - 1; i >= 0; i--) items[i].Dispose();
        }
    }

    // Global look shared by the main window and the editor window.
    private static StyleScope PushWindowStyle()
    {
        var s = new StyleScope();
        s.Add(ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, 5f));
        s.Add(ImRaii.PushStyle(ImGuiStyleVar.GrabRounding, 5f));
        s.Add(ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f));
        s.Add(ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(8f, 5f)));
        s.Add(ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 7f)));
        s.Add(ImRaii.PushColor(ImGuiCol.CheckMark, Accent));
        s.Add(ImRaii.PushColor(ImGuiCol.SliderGrab, Accent));
        s.Add(ImRaii.PushColor(ImGuiCol.SliderGrabActive, Accent * new Vector4(1.15f, 1.15f, 1.15f, 1f)));
        s.Add(ImRaii.PushColor(ImGuiCol.TabActive, AccentDim));
        s.Add(ImRaii.PushColor(ImGuiCol.TabHovered, Accent * new Vector4(0.85f, 0.85f, 0.85f, 1f)));
        s.Add(ImRaii.PushColor(ImGuiCol.Header, AccentDim * new Vector4(1f, 1f, 1f, 0.55f)));
        s.Add(ImRaii.PushColor(ImGuiCol.HeaderHovered, AccentDim * new Vector4(1f, 1f, 1f, 0.8f)));
        s.Add(ImRaii.PushColor(ImGuiCol.HeaderActive, AccentDim));
        s.Add(ImRaii.PushColor(ImGuiCol.TextDisabled, Muted));
        return s;
    }

    // Content of the separate "Edit light" window.
    internal void DrawEditorContent()
    {
        using var styleScope = PushWindowStyle();
        if (!editing) { ImGui.TextColored(Muted, "No light selected."); return; }
        DrawLightEditor();
    }

    internal void EndEditFromWindow() => EndEdit();

    public LightEditorWindow? Editor { get; set; }

    public override void Draw()
    {
        var lamps = plugin.Scanner.Lamps;

        using var styleScope = PushWindowStyle();

        if (!ImGui.BeginTabBar("##tabs")) return;

        if (ImGui.BeginTabItem("Lights"))
        {
            DrawAddLight();
            if (lamps.Count == 0 && plugin.Custom.Created.Count == 0)
                ImGui.TextWrapped("No lamp found. Go to your apartment (housing interior).");
            else
                DrawLights(lamps);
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
