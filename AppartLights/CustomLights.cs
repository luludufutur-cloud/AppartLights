using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Graphics;
using FFXIVClientStructs.FFXIV.Client.System.Memory;

namespace AppartLights;

// EXPERIMENTAL : cree de vraies nouvelles lumieres (methode reprise du plugin Ktisis, qui le fait en GPose).
// Non verifie : si elles s'affichent dans l'appartement.
[StructLayout(LayoutKind.Explicit, Size = 0x10)]
public struct HdrColor
{
    [FieldOffset(0x00)] public Vector3 Raw;
    [FieldOffset(0x0C)] public float Intensity;

    public Vector3 Rgb
    {
        get => Vector3.SquareRoot(Raw) / 4.0f;
        set { value *= 4.0f; Raw = value * value; }
    }
}

[StructLayout(LayoutKind.Explicit, Size = 0x130)]
public unsafe struct RenderLightEx
{
    [FieldOffset(0x18)] public uint Flags;
    [FieldOffset(0x1C)] public uint LightType;   // 2 = PointLight
    [FieldOffset(0x20)] public Transform* Transform;
    [FieldOffset(0x28)] public HdrColor Color;
    [FieldOffset(0x60)] public float ShadowNear;
    [FieldOffset(0x64)] public float ShadowFar;
    [FieldOffset(0x68)] public uint FalloffType; // 1 = Quadratic
    [FieldOffset(0x70)] public Vector2 AreaAngle;
    [FieldOffset(0x80)] public float Falloff;
    [FieldOffset(0x84)] public float LightAngle;
    [FieldOffset(0x88)] public float FalloffAngle;
    [FieldOffset(0x8C)] public float Range;
    [FieldOffset(0x90)] public float CharaShadowRange;
}

[StructLayout(LayoutKind.Explicit, Size = 0xA0)]
public unsafe struct SceneLightEx
{
    [FieldOffset(0x00)] public nint* Vf;
    [FieldOffset(0x50)] public Transform Transform;
    [FieldOffset(0x90)] public RenderLightEx* RenderLight;
}

public sealed unsafe class CustomLights : IDisposable
{
    private delegate SceneLightEx* CtorDelegate(SceneLightEx* self);
    private delegate bool InitDelegate(SceneLightEx* self);
    private delegate nint SpawnDelegate(SceneLightEx* self);
    private delegate void CleanupDelegate(SceneLightEx* self);
    private delegate void DtorDelegate(SceneLightEx* self, bool a2);
    private delegate void VoidDelegate(SceneLightEx* self);
    private delegate void TransformsDelegate(SceneLightEx* self, bool a2);

    // Comme Ktisis : bits de visibilite (0x09) a l'offset 0x88, puis mise a jour du culling (vf6) et des transformations (vf7).
    private void MakeVisible(SceneLightEx* l)
    {
        *(byte*)((nint)l + 0x88) |= 0x09;
        *(byte*)((nint)l + 0x89) = 1; // UpdateMaterials
        Marshal.GetDelegateForFunctionPointer<VoidDelegate>(l->Vf[6])(l);
        Marshal.GetDelegateForFunctionPointer<TransformsDelegate>(l->Vf[7])(l, false);
    }

    public string Info(nint addr)
    {
        var l = (SceneLightEx*)addr;
        return $"parent=0x{(nint)((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)addr)->ParentObject:X} flags88=0x{*(byte*)(addr + 0x88):X2} flags89=0x{*(byte*)(addr + 0x89):X2} render={(l->RenderLight != null ? "oui" : "non")} pos=({l->Transform.Position.X:F1},{l->Transform.Position.Y:F1},{l->Transform.Position.Z:F1})";
    }

    [Signature("E8 ?? ?? ?? ?? 48 89 84 FB ?? ?? ?? ?? 48 85 C0 0F 84 ?? ?? ?? ?? 48 8B C8")]
    private CtorDelegate? ctor = null;
    [Signature("E8 ?? ?? ?? ?? 48 8B 94 FB ?? ?? ?? ?? 48 8B 0D ?? ?? ?? ??")]
    private InitDelegate? init = null;
    [Signature("F6 41 38 01")]
    private SpawnDelegate? spawn = null;

    public bool Ready { get; }
    public string Status { get; private set; } = "";
    public readonly List<nint> Created = new();

    public CustomLights(IGameInteropProvider interop)
    {
        try
        {
            interop.InitializeFromAttributes(this);
            Ready = ctor != null && init != null && spawn != null;
            Status = Ready ? "" : "Game functions not found (signatures changed).";
        }
        catch (Exception e)
        {
            Status = "Initialization failed: " + e.Message;
        }
    }

    public nint Create(Vector3 pos, Vector3 rgb, float intensity, float range, nint parent = 0, uint shape = 2, float length = 1f, float yawDeg = 0f, float pitchDeg = 0f, uint falloffType = 1, float falloff = 1.1f)
    {
        if (!Ready) return 0;
        var light = (SceneLightEx*)IMemorySpace.GetDefaultSpace()->Malloc<SceneLightEx>();
        ctor!(light);
        init!(light);
        // Rattache la lumiere a l'objet parent d'une lumiere existante du decor (sinon le jeu ne l'affiche pas).
        if (parent != 0)
            ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)parent)->AddChild((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)light);
        spawn!(light);
        light->Transform.Position = pos;
        light->Transform.Rotation = Rot(yawDeg, pitchDeg);
        light->Transform.Scale = new Vector3(length, 1f, 1f);
        *(ulong*)((nint)light + 56) |= 2u;
        var r = light->RenderLight;
        if (r == null) { Status = "The game did not create a render light."; Destroy((nint)light); return 0; }
        r->Flags = 1; // Reflection, comme Ktisis
        r->LightType = shape; // 2 Point, 3 Spot, 4 Flat, 5 Line (0 est invalide)
        r->Transform = &light->Transform;
        r->ShadowNear = 0.1f;
        r->ShadowFar = 15f;
        r->FalloffType = falloffType;
        r->AreaAngle = Vector2.Zero;
        r->Falloff = falloff;
        r->LightAngle = 45f;
        r->FalloffAngle = 0.5f;
        r->Range = range;
        r->CharaShadowRange = range;
        r->Color.Rgb = rgb;
        r->Color.Intensity = intensity;
        try { MakeVisible(light); } catch (Exception e) { Plugin.Log.Error(e, "MakeVisible"); }
        Created.Add((nint)light);
        return (nint)light;
    }

    private static Quaternion Rot(float yawDeg, float pitchDeg)
        => Quaternion.CreateFromYawPitchRoll(yawDeg * MathF.PI / 180f, pitchDeg * MathF.PI / 180f, 0f);

    public void Update(nint addr, Vector3 rgb, float intensity, float range, float length = 1f, float yawDeg = 0f, float pitchDeg = 0f, uint falloffType = 1, float falloff = 1.1f, Quaternion? rot = null)
    {
        if (!Created.Contains(addr)) return;
        var r = ((SceneLightEx*)addr)->RenderLight;
        if (r == null) return;
        r->Color.Rgb = rgb;
        r->Color.Intensity = intensity;
        r->Range = range;
        r->CharaShadowRange = range;
        r->FalloffType = falloffType;
        r->Falloff = falloff;
        var sl = (SceneLightEx*)addr;
        sl->Transform.Scale = new Vector3(length, 1f, 1f);
        sl->Transform.Rotation = rot ?? Rot(yawDeg, pitchDeg);
        *(ulong*)(addr + 56) |= 2u;
        try { MakeVisible((SceneLightEx*)addr); } catch (Exception e) { Plugin.Log.Error(e, "MakeVisible"); }
    }

    public Vector3 GetPosition(nint addr) => Created.Contains(addr) ? ((SceneLightEx*)addr)->Transform.Position : default;

    public bool GetRender(nint addr, out uint shape, out float range)
    {
        shape = 0; range = 0;
        var r = ((SceneLightEx*)addr)->RenderLight;
        if (r == null) return false;
        shape = r->LightType; range = r->Range;
        return true;
    }

    public bool GetParams(nint addr, out Vector3 rgb, out float intensity, out float range, out uint falloffType, out float falloff)
    {
        rgb = Vector3.One; intensity = 1f; range = 8f; falloffType = 1; falloff = 1.1f;
        if (!Created.Contains(addr)) return false;
        var r = ((SceneLightEx*)addr)->RenderLight;
        if (r == null) return false;
        rgb = Vector3.Clamp(r->Color.Rgb, Vector3.Zero, Vector3.One);
        intensity = r->Color.Intensity;
        range = r->Range;
        falloffType = r->FalloffType;
        falloff = r->Falloff;
        return true;
    }

    // Intensity only (used for on / off); same refresh as Update.
    public void SetIntensity(nint addr, float v)
    {
        if (!Created.Contains(addr)) return;
        var r = ((SceneLightEx*)addr)->RenderLight;
        if (r == null) return;
        r->Color.Intensity = v;
        *(ulong*)(addr + 56) |= 2u;
        try { MakeVisible((SceneLightEx*)addr); } catch (Exception e) { Plugin.Log.Error(e, "MakeVisible"); }
    }

    public void SetColor(nint addr, Vector3 rgb)
    {
        if (!Created.Contains(addr)) return;
        var r = ((SceneLightEx*)addr)->RenderLight;
        if (r != null) r->Color.Rgb = rgb;
    }

    public Vector3 GetColor(nint addr)
    {
        var r = ((SceneLightEx*)addr)->RenderLight;
        if (r == null) return Vector3.One;
        return Vector3.Clamp(r->Color.Rgb, Vector3.Zero, Vector3.One);
    }

    public void GetTransform(nint addr, out Vector3 pos, out Quaternion rot, out Vector3 scale)
    {
        var t = ((SceneLightEx*)addr)->Transform;
        pos = t.Position; rot = t.Rotation; scale = t.Scale;
    }

    public void SetTransform(nint addr, Vector3 pos, Quaternion rot, Vector3 scale)
    {
        if (!Created.Contains(addr)) return;
        var l = (SceneLightEx*)addr;
        l->Transform.Position = pos;
        l->Transform.Rotation = rot;
        l->Transform.Scale = scale;
        *(ulong*)(addr + 56) |= 2u;
        try { MakeVisible(l); } catch (Exception e) { Plugin.Log.Error(e, "MakeVisible"); }
    }

    public void SetPosition(nint addr, Vector3 pos)
    {
        if (!Created.Contains(addr)) return;
        var l = (SceneLightEx*)addr;
        l->Transform.Position = pos;
        *(ulong*)(addr + 56) |= 2u;
        try { MakeVisible(l); } catch (Exception e) { Plugin.Log.Error(e, "MakeVisible"); }
    }

    public void Destroy(nint addr)
    {
        Created.Remove(addr);
        var l = (SceneLightEx*)addr;
        try
        {
            Marshal.GetDelegateForFunctionPointer<CleanupDelegate>(l->Vf[1])(l);
            Marshal.GetDelegateForFunctionPointer<DtorDelegate>(l->Vf[0])(l, false);
        }
        catch (Exception e) { Plugin.Log.Error(e, "Destroy light"); }
    }

    public void DestroyAll()
    {
        foreach (var a in Created.ToArray()) Destroy(a);
    }

    public void Dispose() => DestroyAll();

    // Compare octet par octet la lumiere creee et une vraie lumiere du decor (SceneLight 0xA0 + RenderLight 0x130).
    public List<string> Diff(nint mine, nint real)
    {
        var res = new List<string>();
        if (mine == 0 || real == 0) { res.Add("You need a created light AND a room light."); return res; }
        var a = (SceneLightEx*)mine; var b = (SceneLightEx*)real;
        for (var o = 8; o < 0xA0; o += 8)
        {
            if (o >= 0x50 && o < 0x80) continue; // transform
            var x = *(ulong*)(mine + o); var y = *(ulong*)(real + o);
            if (x != y) res.Add($"Scene+0x{o:X2}: mine={x:X16} game={y:X16}");
        }
        if (a->RenderLight == null || b->RenderLight == null) { res.Add("RenderLight null on one side"); return res; }
        for (var o = 0; o < 0x130; o += 4)
        {
            var x = *(uint*)((nint)a->RenderLight + o); var y = *(uint*)((nint)b->RenderLight + o);
            if (x != y) res.Add($"Render+0x{o:X3}: mine={x:X8} game={y:X8}");
        }
        foreach (var l in res) Plugin.Log.Information("LightDiff " + l);
        return res;
    }
}
