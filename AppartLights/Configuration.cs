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
    // Effet arc-en-ciel (local pour l'instant, pas encore synchronise). Duree d'un tour en secondes ; vague = decalage selon la position.
    public bool Rainbow { get; set; }
    public float RainbowPeriod { get; set; } = 10f;
    public float RainbowWave { get; set; }
    public float R { get; set; } = 1f;
    public float G { get; set; } = 1f;
    public float B { get; set; } = 1f;
}

// Une ambiance : l'etat de toutes les lampes a un moment donne.
[Serializable]
public class Preset
{
    public string Name { get; set; } = "";
    public Dictionary<string, LampSetting> Lamps { get; set; } = new();
}

// A custom light saved for one apartment (position, rotation and look), recreated when you come back.
[Serializable]
public class SavedLight
{
    public string Id { get; set; } = "";
    public bool On { get; set; } = true;
    public string Name { get; set; } = "Light";
    public uint Shape { get; set; } = 2;
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float QX { get; set; }
    public float QY { get; set; }
    public float QZ { get; set; }
    public float QW { get; set; } = 1f;
    public float Length { get; set; } = 1f;
    public float R { get; set; } = 1f;
    public float G { get; set; } = 1f;
    public float B { get; set; } = 1f;
    public float Intensity { get; set; } = 1f;
    public float Range { get; set; } = 8f;
    public uint FalloffType { get; set; } = 1;
    public float Falloff { get; set; } = 1.1f;
    public bool RainbowOn { get; set; }
    public float RainbowPeriod { get; set; } = 10f;
    public float RainbowWave { get; set; }
}

// A sync room: a code shared with friends (one connection per enabled room).
[Serializable]
public class RoomInfo
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Room";
    public string Code { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool ReadOnly { get; set; } // we receive, we send nothing
}

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;
    // Cle = "<id meuble>@x,y,z" (position arrondie).
    public Dictionary<string, LampSetting> Lamps { get; set; } = new();
    // Meubles ajoutes a la main comme "lampes" (ex : spots sans vraie lumiere reglable).
    public HashSet<string> ExtraLamps { get; set; } = new();
    // Custom lights saved per apartment (key = territory:ward:division:plot:room).
    public Dictionary<string, List<SavedLight>> HomeLights { get; set; } = new();
    // Ambiances enregistrees (personnelles a chaque joueur).
    public List<Preset> Presets { get; set; } = new();
    // Categories of custom lights (local to this player: not shared through the relay).
    public List<string> Categories { get; set; } = new();
    public bool CategoriesMigrated { get; set; } // "My lights" became a normal, deletable folder
    public Dictionary<string, string> LightCategory { get; set; } = new(); // light id -> category

    // Synchronisation avec d'autres joueurs (relais, voir dossier "server").
    public bool SyncEnabled { get; set; }
    public string SyncUrl { get; set; } = "";
    public string SyncRoom { get; set; } = ""; // old single room code (migrated into Rooms)
    public List<RoomInfo> Rooms { get; set; } = new();
    // Apartment key -> room id ("" = local only). Apartments without an entry use DefaultRoomId.
    public Dictionary<string, string> HomeRoom { get; set; } = new();
    public string DefaultRoomId { get; set; } = "";
}
