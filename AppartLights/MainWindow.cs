using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace AppartLights;

public sealed class MainWindow : Window
{
    private readonly Plugin plugin;
    private string selectedKey = "";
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

    public MainWindow(Plugin plugin) : base("Lampes de l'appartement##AppartLights")
    {
        this.plugin = plugin;
        Size = new Vector2(680, 680);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    private void DrawDiagnostic()
    {
        if (!ImGui.CollapsingHeader("Outils avances : diagnostic (decor, tous les objets)")) return;

        ImGui.TextWrapped("Decor de la piece : coche une ligne pour cacher cette piece de modele (survole pour voir ou elle est). Tire la barre grise sous la liste pour l'agrandir.");
        if (ImGui.Button("Scanner le decor")) plugin.Scanner.ScanRoomParts();
        using (var partsChild = ImRaii.Child("##parts", new Vector2(0, partsHeight), true))
        {
            if (partsChild.Success)
            {
                foreach (var part in plugin.Scanner.RoomParts)
                {
                    var hidden = plugin.Scanner.IsPartHidden(part.Key);
                    if (ImGui.Checkbox($"##p{part.Key}", ref hidden)) plugin.Scanner.SetPartHidden(part.Key, hidden);
                    ImGui.SameLine();
                    ImGui.TextUnformatted($"{part.Path}  ({part.Pos.X:F1}, {part.Pos.Y:F1}, {part.Pos.Z:F1}){(part.HasGfx ? "" : "  [pas d'objet graphique]")}");
                    if (ImGui.IsItemHovered() && part.HasGfx && Plugin.GameGui.WorldToScreen(part.Pos, out var psp))
                    {
                        var pdl = ImGui.GetBackgroundDrawList();
                        var pcol = ImGui.GetColorU32(new Vector4(1f, 0.3f, 0.3f, 1f));
                        pdl.AddCircle(psp, 16f, pcol, 24, 3f);
                    }
                }
            }
        }
        Splitter("parts", ref partsHeight);
        ImGui.Separator();

        var dbg = plugin.Scanner.CollectAll;
        if (ImGui.Checkbox("Lister tous les objets et afficher leur numero a l'ecran", ref dbg))
            plugin.Scanner.CollectAll = dbg;
        if (!dbg) return;

        ImGui.SetNextItemWidth(160f);
        ImGui.InputTextWithHint("##recherche", "Chercher : numero ou nom", ref diagSearch, 64);
        var q = diagSearch.Trim().TrimStart('#');
        var all = plugin.Scanner.All;
        if (q.Length > 0)
            all = all.Where(o => o.Index.ToString(CultureInfo.InvariantCulture).Contains(q, StringComparison.Ordinal)
                              || o.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        ImGui.TextWrapped($"{all.Count} objet(s) tries par distance. Coche une ligne pour cacher ce meuble (ses pieces de modele). Survole une ligne pour voir ou il est.");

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
                    if (ImGui.SmallButton($"{(isLamp ? "- lampe" : "+ lampe")}##x{o.Index}"))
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
    private readonly HashSet<string> sel = new();
    private float bulkMult = 1f;
    private Vector3 bulkColor = Vector3.One;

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
        if (!ImGui.CollapsingHeader("Synchronisation avec les autres joueurs"))
        {
            ImGui.TextDisabled(sync.Running ? $"Sync : {sync.Status} ({sync.Peers} joueur(s) dans la salle)" : "Sync desactivee : les autres joueurs ne voient pas tes changements.");
            return;
        }

        ImGui.TextWrapped("Les autres joueurs doivent avoir ce plugin et rejoindre la meme salle (meme serveur, meme code). Les reglages sont transmis par un serveur relais.");
        var url = cfg.SyncUrl;
        ImGui.SetNextItemWidth(360f);
        if (ImGui.InputTextWithHint("Serveur", "wss://mon-serveur.exemple", ref url, 200)) { cfg.SyncUrl = url; plugin.Save(); }
        var room = cfg.SyncRoom;
        ImGui.SetNextItemWidth(360f);
        if (ImGui.InputTextWithHint("Code de la salle", "au moins 6 caracteres, a partager avec tes amis", ref room, 64, ImGuiInputTextFlags.Password)) { cfg.SyncRoom = room; plugin.Save(); }

        if (!sync.Running)
        {
            if (ImGui.Button("Se connecter")) { cfg.SyncEnabled = true; plugin.Save(); sync.Start(); }
        }
        else
        {
            if (ImGui.Button("Se deconnecter")) { cfg.SyncEnabled = false; plugin.Save(); sync.Stop(); }
        }
        ImGui.SameLine();
        ImGui.TextUnformatted($"{sync.Status}" + (sync.Running ? $"  -  {sync.Peers} joueur(s) dans la salle" : ""));
        ImGui.TextDisabled("Le serveur ne recoit que le hash du code et les reglages (aucun nom de joueur).");
    }

    public override void Draw()
    {
        var lamps = plugin.Scanner.Lamps;
        if (lamps.Count == 0)
        {
            ImGui.TextWrapped("Aucune lampe trouvee. Va dans ton appartement (interieur de housing).");
            ImGui.Separator();
            DrawSync();
            DrawDiagnostic();
            return;
        }

        // --- Recherche ---
        ImGui.SetNextItemWidth(220f);
        ImGui.InputTextWithHint("##cherche", "Chercher une lampe (nom)", ref search, 64);
        ImGui.SameLine();
        ImGui.TextDisabled($"{lamps.Count} lampe(s)");

        var q = search.Trim();
        var view = q.Length == 0
            ? lamps.ToList()
            : lamps.Where(l => l.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        // --- Actions groupees : sur la selection, sinon sur toute la liste affichee ---
        var picked = view.Where(l => sel.Contains(l.Key)).ToList();
        var targets = picked.Count > 0 ? picked : view;
        ImGui.Separator();
        ImGui.Text(picked.Count > 0 ? $"Actions sur la selection ({picked.Count})" : $"Actions sur toute la liste ({view.Count})");

        if (ImGui.Button("Allumer")) Bulk(targets, s => s.On = true);
        ImGui.SameLine();
        if (ImGui.Button("Eteindre")) Bulk(targets, s => s.On = false);
        ImGui.SameLine();
        if (ImGui.Button("Tout cocher")) foreach (var l in view) sel.Add(l.Key);
        ImGui.SameLine();
        if (ImGui.Button("Tout decocher")) sel.Clear();
        ImGui.SameLine();
        if (ImGui.Button("Remettre l'origine"))
        {
            foreach (var l in targets)
            {
                plugin.Config.Lamps.Remove(l.Key);
                plugin.Scanner.Restore(l);
                plugin.Sync.QueueReset(l.Key);
            }
            plugin.Save();
        }

        ImGui.SetNextItemWidth(160f);
        if (ImGui.SliderFloat("Intensite##bulk", ref bulkMult, 0f, 3f, "x%.2f"))
            Bulk(targets, s => s.Intensity = bulkMult);
        ImGui.SameLine();
        if (ImGui.ColorEdit3("Couleur##bulk", ref bulkColor, ImGuiColorEditFlags.NoInputs))
            Bulk(targets, s => { s.UseColor = true; s.R = bulkColor.X; s.G = bulkColor.Y; s.B = bulkColor.Z; });
        ImGui.SameLine();
        if (ImGui.SmallButton("Couleur d'origine"))
            Bulk(targets, s => s.UseColor = false);

        ImGui.Separator();
        ImGui.TextDisabled("Case 1 : selection   Case 2 : allumee   Clique un nom pour plus d'options");

        // --- Liste ---
        string? hoveredKey = null;
        using (var child = ImRaii.Child("##liste", new Vector2(0, mainHeight), true))
        {
            if (child.Success)
            {
                foreach (var l in view)
                {
                    plugin.Config.Lamps.TryGetValue(l.Key, out var s);
                    var on = s?.On ?? true;
                    var isSel = sel.Contains(l.Key);
                    var pinned = pinnedKey == l.Key;

                    if (ImGui.Checkbox($"##sel{l.Key}", ref isSel))
                    {
                        if (isSel) sel.Add(l.Key); else sel.Remove(l.Key);
                    }
                    ImGui.SameLine();
                    if (ImGui.Checkbox($"##on{l.Key}", ref on))
                    {
                        Edit(l).On = on;
                        Commit(l);
                    }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Allumee / eteinte");
                    ImGui.SameLine();
                    if (ImGui.SmallButton($"{(pinned ? "Masquer" : "Reperer")}##b{l.Key}"))
                        pinnedKey = pinned ? "" : l.Key;
                    if (ImGui.IsItemHovered()) hoveredKey = l.Key;
                    ImGui.SameLine();

                    var label = $"{l.Name}{(l.IsRoom ? "" : $"  ({l.Distance:F1} m)")}##n{l.Key}";
                    if (ImGui.Selectable(label, selectedKey == l.Key, ImGuiSelectableFlags.None, new Vector2(290f, 0f)))
                        selectedKey = selectedKey == l.Key ? "" : l.Key;
                    if (ImGui.IsItemHovered()) hoveredKey = l.Key;

                    if (l.Lights.Count > 0)
                    {
                        ImGui.SameLine();
                        var mult = s?.Intensity ?? 1f;
                        ImGui.SetNextItemWidth(110f);
                        if (ImGui.SliderFloat($"##int{l.Key}", ref mult, 0f, 3f, "x%.2f"))
                        {
                            Edit(l).Intensity = mult;
                            Commit(l);
                        }
                        ImGui.SameLine();
                        var col = s is { UseColor: true } ? new Vector3(s.R, s.G, s.B) : plugin.Scanner.OriginalColor(l);
                        if (ImGui.ColorEdit3($"##col{l.Key}", ref col, ImGuiColorEditFlags.NoInputs))
                        {
                            var e = Edit(l);
                            e.UseColor = true; e.R = col.X; e.G = col.Y; e.B = col.Z;
                            Commit(l);
                        }
                    }

                    if (selectedKey == l.Key)
                    {
                        ImGui.Indent(24f);
                        if (l.Lights.Count > 0 && l.Bg.Count > 0)
                        {
                            var hm = s?.HideModel ?? false;
                            if (ImGui.Checkbox($"Cacher aussi le modele quand eteinte##hm{l.Key}", ref hm))
                            {
                                Edit(l).HideModel = hm;
                                Commit(l);
                            }
                        }
                        else if (l.Lights.Count == 0)
                            ImGui.TextDisabled("Pas de lumiere reglable : eteinte = modele cache.");
                        if (ImGui.SmallButton($"Reinitialiser cette lampe##r{l.Key}"))
                        {
                            plugin.Config.Lamps.Remove(l.Key);
                            plugin.Scanner.Restore(l);
                            plugin.Sync.QueueReset(l.Key);
                            plugin.Save();
                        }
                        ImGui.Unindent(24f);
                    }
                }
            }
        }

        Splitter("main", ref mainHeight);

        // Repere a l'ecran : lampe survolee, sinon lampe epinglee.
        var markKey = hoveredKey ?? (pinnedKey.Length > 0 ? pinnedKey : null);
        if (markKey != null) DrawMarker(lamps.FirstOrDefault(x => x.Key == markKey));

        DrawSync();
        ImGui.Separator();
        DrawDiagnostic();
    }
}
