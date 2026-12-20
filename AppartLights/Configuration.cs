using System;
using System.Collections.Generic;
using Dalamud.Configuration;

namespace AppartLights;

[Serializable]
public class LampSetting
{
    public bool On { get; set; } = true;
    // Multiplicateur de l'intensite d'origine.
    public float Intensity { get; set; } = 1f;
    public bool UseColor { get; set; }
    // Quand la lampe est eteinte, cache aussi son modele 3D (utile pour les spots).
    public bool HideModel { get; set; }
    public float R { get; set; } = 1f;
    public float G { get; set; } = 1f;
    public float B { get; set; } = 1f;
}

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;
    // Cle = "<id meuble>@x,y,z" (position arrondie).
    public Dictionary<string, LampSetting> Lamps { get; set; } = new();
    // Meubles ajoutes a la main comme "lampes" (ex : spots sans vraie lumiere reglable).
    public HashSet<string> ExtraLamps { get; set; } = new();

    // Synchronisation avec d'autres joueurs (relais, voir dossier "server").
    public bool SyncEnabled { get; set; }
    public string SyncUrl { get; set; } = "";
    public string SyncRoom { get; set; } = "";
}
