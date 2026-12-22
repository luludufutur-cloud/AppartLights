using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using Pictomancy;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using SceneCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera;
using RenderCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Camera;

namespace AppartLights;

// Gizmo 3D (fleches) affiche sur la lumiere creee, pour la deplacer / tourner / allonger a la souris.
// Methode reprise de Ktisis (matrices vue/projection de la camera du jeu + ImGuizmo).
public sealed unsafe class GizmoOverlay
{
    private readonly Plugin plugin;
    public nint Target;
    public nint HoverTarget;                      // light hovered in the list: outlined like a vanilla prop
    public bool Enabled;
    public ImGuizmoOperation Op = ImGuizmoOperation.Translate;
    public ImGuizmoMode Mode = ImGuizmoMode.Local;   // the gizmo follows the light's own rotation
    public bool Outline = true;
    public bool PictoBar = true;                  // test Pictomancy : trait 3D cache par les murs
    public bool PictoHideBehindWalls = true;
    public float PictoHalfWidth = 0f;        // largeur (metres, a tester)
    public float PictoPx = 4f;               // epaisseur en pixels (a tester)
    public string PictoStatus = "";
    public bool Changed; // mis a vrai quand le gizmo vient de modifier la lumiere (lu par la fenetre)

    public GizmoOverlay(Plugin plugin) => this.plugin = plugin;

    private static SceneCamera* GetSceneCamera()
    {
        var m = CameraManager.Instance();
        var cam = m != null ? m->GetActiveCamera() : null;
        return cam != null ? &cam->CameraBase.SceneCamera : null;
    }

    private const uint ColLine = 0xFFFFFF33u;
    private const uint ColRange = 0x59FFFF33u;

    private void Seg(Vector3 a, Vector3 b, uint col, float th)
    {
        if (Plugin.GameGui.WorldToScreen(a, out var pa) && Plugin.GameGui.WorldToScreen(b, out var pb))
            ImGui.GetBackgroundDrawList().AddLine(pa, pb, col, th);
    }

    private void Circle(Vector3 c, Vector3 u, Vector3 v, float radius, uint col)
    {
        const int n = 32;
        var prev = c + u * radius;
        for (var i = 1; i <= n; i++)
        {
            var t = i * MathF.PI * 2f / n;
            var cur = c + (u * MathF.Cos(t) + v * MathF.Sin(t)) * radius;
            Seg(prev, cur, col, 1f);
            prev = cur;
        }
    }

    // Contour de la lumiere : forme, direction et portee, pour la placer plus facilement.
    private void DrawOutline()
    {
        if (Outline) DrawOutlineOf(Target);
        if (HoverTarget != Target || !Outline) DrawOutlineOf(HoverTarget);
    }

    private void DrawOutlineOf(nint addr)
    {
        if (addr == 0 || !plugin.Custom.Created.Contains(addr)) return;
        if (!plugin.Custom.GetRender(addr, out var shape, out var range)) return;
        plugin.Custom.GetTransform(addr, out var pos, out var rot, out var scale);
        var ax = Vector3.Transform(Vector3.UnitX, rot);
        var ay = Vector3.Transform(Vector3.UnitY, rot);
        var az = Vector3.Transform(Vector3.UnitZ, rot);

        if (shape == 5) // ligne : segment de longueur = echelle X, centre sur la position
        {
            var half = ax * (scale.X * 0.5f);
            Seg(pos - half, pos + half, ColLine, 3f);
            Circle(pos - half, ay, az, range, ColRange);
            Circle(pos + half, ay, az, range, ColRange);
        }
        else
        {
            if (shape == 3 || shape == 4) Seg(pos, pos + az * MathF.Min(range, 3f), ColLine, 2f);
            Circle(pos, ax, ay, range, ColRange);
            Circle(pos, ax, az, range, ColRange);
            Circle(pos, ay, az, range, ColRange);
        }
        if (Plugin.GameGui.WorldToScreen(pos, out var sp))
            ImGui.GetBackgroundDrawList().AddCircleFilled(sp, 4f, ColLine);
    }

    private static uint Col(Vector3 c, float a)
    {
        byte B(float v) => (byte)Math.Clamp((int)(v * 255f), 0, 255);
        return ((uint)B(a) << 24) | ((uint)B(c.Z) << 16) | ((uint)B(c.Y) << 8) | B(c.X);
    }

    // One LED segment: wide soft halo -> medium halo -> colour -> bright core (same occlusion for all).
    private void Pen(PctDrawList dl, PctDxParams p, Vector3 a, Vector3 b, Vector3 color)
    {
        var core = Vector3.Lerp(color, Vector3.One, 0.75f);
        dl.AddLine(a, b, PictoHalfWidth, Col(color, 0.10f), PictoPx * 5f, p);
        dl.AddLine(a, b, PictoHalfWidth, Col(color, 0.25f), PictoPx * 2.5f, p);
        dl.AddLine(a, b, PictoHalfWidth, Col(color, 0.70f), PictoPx * 1.4f, p);
        dl.AddLine(a, b, PictoHalfWidth, Col(core, 1f), PictoPx * 0.6f, p);
    }

    // Test Pictomancy : trait dessine dans le monde, cache (ou non) derriere les murs, couleur libre.
    private void DrawPicto()
    {
        if (!PictoBar) return;
        using var dl = PctService.Draw();
        if (dl == null) { PictoStatus = "Pictomancy: no draw list (init failed?)"; return; }
        var p = new PctDxParams { OccludedAlpha = PictoHideBehindWalls ? 0f : 1f };
        var n = 0;
        foreach (var addr in plugin.Custom.Created.ToArray())
        {
            if (!plugin.Custom.GetRender(addr, out var shape, out _) || shape != 5) continue;
            if (!plugin.Store.IsOn(addr)) continue; // light switched off: its LED bar disappears too
            plugin.Custom.GetTransform(addr, out var pos, out var rot, out var scale);
            var half = Vector3.Transform(Vector3.UnitX, rot) * (scale.X * 0.5f);
            var a = pos - half;
            var b = pos + half;
            var color = plugin.Custom.GetColor(addr);
            Pen(dl, p, a, b, color);
            n++;
        }
        PictoStatus = "Pictomancy: " + n + " bar(s) drawn.";
    }

    public void Draw()
    {
        try { DrawPicto(); } catch (Exception e) { Plugin.Log.Error(e, "Picto"); }
        try { DrawOutline(); } catch (Exception e) { Plugin.Log.Error(e, "Outline"); }
        HoverTarget = 0; // set again each frame by the list while a row is hovered
        if (!Enabled || Target == 0 || !plugin.Custom.Created.Contains(Target)) return;
        var sc = GetSceneCamera();
        if (sc == null || sc->RenderCamera == null) return;
        RenderCamera* rc = sc->RenderCamera;

        var view = sc->ViewMatrix with { M44 = 1f };
        var proj = rc->ProjectionMatrix;
        var far = rc->FarPlane;
        var near = rc->NearPlane;
        var clip = far / (far - near);
        proj.M33 = -((far + near) / (far - near));
        proj.M43 = -(clip * near);

        var vp = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(vp.Pos);
        ImGui.SetNextWindowSize(vp.Size);
        const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground
            | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoBringToFrontOnFocus;
        if (!ImGui.Begin("##AppartGizmo", flags)) { ImGui.End(); return; }

        try
        {
            ImGuizmo.SetDrawlist(ImGui.GetWindowDrawList().Handle);
            ImGuizmo.SetRect(vp.Pos.X, vp.Pos.Y, vp.Size.X, vp.Size.Y);
            ImGuizmo.SetID(7311);
            ImGuizmo.SetGizmoSizeClipSpace(0.15f);
            ImGuizmo.BeginFrame();

            plugin.Custom.GetTransform(Target, out var pos, out var rot, out var scale);
            var mx = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rot) * Matrix4x4.CreateTranslation(pos);
            var delta = Matrix4x4.Identity;
            if (ImGuizmo.Manipulate((float*)&view, (float*)&proj, Op, Mode, (float*)&mx, (float*)&delta)
                && Matrix4x4.Decompose(mx, out var s2, out var r2, out var p2))
            {
                plugin.Custom.SetTransform(Target, p2, Quaternion.Normalize(r2), new Vector3(MathF.Max(0.1f, s2.X), 1f, 1f));
                Changed = true;
            }
        }
        catch (Exception e) { Plugin.Log.Error(e, "Gizmo"); }
        ImGui.End();
    }
}
