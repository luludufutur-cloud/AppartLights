using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AppartLights;

// ATTENTION : code non compile et non teste en jeu. Serveur relais : dossier "server".
// Envoie les reglages de lampes aux autres joueurs de la meme salle et applique ceux qu'on recoit.
// Les messages recus sont appliques sur le thread du jeu (Pump), jamais depuis le thread reseau.
public sealed class SyncClient : IDisposable
{
    private readonly Plugin plugin;
    private readonly ConcurrentQueue<Action> inbox = new();
    private readonly Dictionary<string, bool> pending = new(); // cle -> true = set, false = reset
    private readonly object pendingLock = new();
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private CancellationTokenSource? cts;
    private ClientWebSocket? ws;
    private long lastFlush;

    public volatile string Status = "Disconnected";
    public volatile int Peers;

    public bool Running => cts != null;

    public SyncClient(Plugin plugin) => this.plugin = plugin;

    // Serveur relais en dur : les joueurs n'ont qu'a saisir le code de salle.
    public const string RelayUrl = "wss://appartlights-relay.onrender.com";

    public void Start()
    {
        Stop();
        var cfg = plugin.Config;
        if (!ValidUrl(RelayUrl, out var err)) { Status = err; return; }
        if (cfg.SyncRoom.Trim().Length < 6) { Status = "Room code too short (6 characters minimum)"; return; }

        cts = new CancellationTokenSource();
        var token = cts.Token;
        var url = RelayUrl;
        var roomHash = Hash(cfg.SyncRoom);
        Status = "Connecting...";
        _ = Task.Run(() => RunAsync(url, roomHash, token));
    }

    public void Stop()
    {
        var c = cts;
        cts = null;
        try { c?.Cancel(); } catch { /* deja annule */ }
        try { ws?.Abort(); } catch { /* deja ferme */ }
        Peers = 0;
        Status = "Disconnected";
    }

    public void Dispose() => Stop();

    private static bool ValidUrl(string url, out string err)
    {
        err = "";
        url = url.Trim();
        if (url.StartsWith("wss://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(url, UriKind.Absolute, out _)) return true;
        if ((url.StartsWith("ws://localhost", StringComparison.OrdinalIgnoreCase) || url.StartsWith("ws://127.0.0.1", StringComparison.Ordinal))
            && Uri.TryCreate(url, UriKind.Absolute, out _)) return true;
        err = "Invalid address: wss://... (ws:// only allowed for localhost)";
        return false;
    }

    // Le serveur ne voit jamais le code de salle en clair.
    private static string Hash(string room) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("appartlights:" + room.Trim()))).ToLowerInvariant();

    // ---------- envoi (appele depuis le thread du jeu) ----------

    public void QueueSet(string key) { if (Running) lock (pendingLock) pending[key] = true; }
    public void QueueReset(string key) { if (Running) lock (pendingLock) pending[key] = false; }

    // A appeler a chaque frame depuis le thread du jeu.
    public void Pump()
    {
        var applied = false;
        while (inbox.TryDequeue(out var act))
        {
            try { act(); applied = true; }
            catch (Exception e) { Plugin.Log.Error(e, "Sync: applying a message"); }
        }
        if (applied) plugin.Scanner.ApplyAll();

        var now = Environment.TickCount64;
        if (now - lastFlush < 120) return;
        lastFlush = now;

        List<KeyValuePair<string, bool>> batch;
        lock (pendingLock)
        {
            if (pending.Count == 0) return;
            batch = pending.ToList();
            pending.Clear();
        }
        foreach (var (key, isSet) in batch)
        {
            if (isSet && plugin.Config.Lamps.TryGetValue(key, out var s))
                _ = SendAsync(JsonSerializer.Serialize(new { t = "set", key, s = Dto(s) }));
            else if (!isSet)
                _ = SendAsync(JsonSerializer.Serialize(new { t = "reset", key }));
        }
    }

    // ---------- custom lights ----------

    public void SendLight(string home, SavedLight l)
    {
        if (!Running) return;
        var dto = new
        {
            home, name = l.Name, on = l.On, shape = l.Shape,
            x = l.X, y = l.Y, z = l.Z, qx = l.QX, qy = l.QY, qz = l.QZ, qw = l.QW,
            len = l.Length, r = l.R, g = l.G, b = l.B, i = l.Intensity, range = l.Range,
            ft = l.FalloffType, fo = l.Falloff, rb = l.RainbowOn, rp = l.RainbowPeriod, rw = l.RainbowWave,
        };
        _ = SendAsync(JsonSerializer.Serialize(new { t = "lset", id = l.Id, l = dto }));
    }

    public void SendLightDel(string id)
    {
        if (!Running) return;
        _ = SendAsync(JsonSerializer.Serialize(new { t = "ldel", id }));
    }

    private static SavedLight ParseLight(JsonElement e, out string home)
    {
        home = e.TryGetProperty("home", out var h) ? h.GetString() ?? "" : "";
        float F(string k, float d) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? (float)v.GetDouble() : d;
        return new SavedLight
        {
            Name = e.TryGetProperty("name", out var n) ? n.GetString() ?? "Light" : "Light",
            On = !(e.TryGetProperty("on", out var on) && on.ValueKind == JsonValueKind.False),
            Shape = (uint)Math.Clamp((int)F("shape", 2), 0, 99),
            X = F("x", 0), Y = F("y", 0), Z = F("z", 0),
            QX = F("qx", 0), QY = F("qy", 0), QZ = F("qz", 0), QW = F("qw", 1),
            Length = F("len", 1), R = F("r", 1), G = F("g", 1), B = F("b", 1),
            Intensity = F("i", 1), Range = F("range", 8),
            FalloffType = (uint)Math.Clamp((int)F("ft", 1), 0, 99), Falloff = F("fo", 1.1f),
            RainbowOn = e.TryGetProperty("rb", out var rb) && rb.ValueKind == JsonValueKind.True,
            RainbowPeriod = F("rp", 10), RainbowWave = F("rw", 0),
        };
    }

    private static bool ValidId(string? id) =>
        id != null && id.Length is >= 8 and <= 40 && id.All(ch => ch is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static object Dto(LampSetting s) =>
        new { on = s.On, mult = s.Intensity, useColor = s.UseColor, r = s.R, g = s.G, b = s.B, hide = s.HideModel, rainbow = s.Rainbow, rperiod = s.RainbowPeriod, rwave = s.RainbowWave };

    private async Task SendAsync(string json)
    {
        var sock = ws;
        if (sock == null || sock.State != WebSocketState.Open) return;
        await sendLock.WaitAsync();
        try
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            await sock.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch (Exception e) { Plugin.Log.Warning(e, "Sync: send"); }
        finally { sendLock.Release(); }
    }

    // ---------- reseau (thread de fond) ----------

    private async Task RunAsync(string url, string roomHash, CancellationToken ct)
    {
        var delay = 2000;
        while (!ct.IsCancellationRequested)
        {
            ClientWebSocket? mine = null;
            try
            {
                using var sock = new ClientWebSocket();
                mine = sock;
                sock.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                ws = sock;
                await sock.ConnectAsync(new Uri(url), ct);
                await SendAsync(JsonSerializer.Serialize(new { t = "join", room = roomHash }));
                SetStatus(ct, "Connected");
                delay = 2000;
                await ReceiveLoop(sock, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e)
            {
                Plugin.Log.Warning(e, "Sync: connection");
                SetStatus(ct, "Error: " + e.Message);
            }
            finally
            {
                // Un ancien essai ne doit pas effacer la connexion d'un nouveau demarrage.
                if (ReferenceEquals(ws, mine)) { ws = null; Peers = 0; }
            }

            if (ct.IsCancellationRequested) break;
            SetStatus(ct, $"Reconnecting in {delay / 1000} s...");
            try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { break; }
            delay = Math.Min(delay * 2, 30000);
        }
    }

    private void SetStatus(CancellationToken ct, string s)
    {
        if (!ct.IsCancellationRequested) Status = s;
    }

    private async Task ReceiveLoop(ClientWebSocket sock, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (sock.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await sock.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                if (r.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buf, 0, r.Count);
                if (ms.Length > 256 * 1024) throw new InvalidDataException("message too big");
            } while (!r.EndOfMessage);

            try { Handle(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length)); }
            catch (Exception e) { Plugin.Log.Warning(e, "Sync: unreadable message"); }
        }
    }

    private static LampSetting Parse(JsonElement e) => new()
    {
        On = e.GetProperty("on").GetBoolean(),
        Intensity = (float)e.GetProperty("mult").GetDouble(),
        UseColor = e.GetProperty("useColor").GetBoolean(),
        R = (float)e.GetProperty("r").GetDouble(),
        G = (float)e.GetProperty("g").GetDouble(),
        B = (float)e.GetProperty("b").GetDouble(),
        HideModel = e.TryGetProperty("hide", out var h) && h.GetBoolean(),
        Rainbow = e.TryGetProperty("rainbow", out var rb) && rb.GetBoolean(),
        RainbowPeriod = e.TryGetProperty("rperiod", out var rp) ? (float)rp.GetDouble() : 10f,
        RainbowWave = e.TryGetProperty("rwave", out var rw) ? (float)rw.GetDouble() : 0f,
    };

    private void Handle(string text)
    {
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        switch (root.GetProperty("t").GetString())
        {
            case "peers":
                Peers = root.GetProperty("n").GetInt32();
                break;

            case "state":
            {
                var list = new List<(string key, LampSetting s)>();
                foreach (var p in root.GetProperty("lamps").EnumerateObject())
                    list.Add((p.Name, Parse(p.Value)));
                var lights = new List<(string id, string home, SavedLight l)>();
                if (root.TryGetProperty("lights", out var lj) && lj.ValueKind == JsonValueKind.Object)
                    foreach (var p in lj.EnumerateObject())
                        if (ValidId(p.Name))
                        {
                            var sl = ParseLight(p.Value, out var lh);
                            lights.Add((p.Name, lh, sl));
                        }
                inbox.Enqueue(() => ApplyState(list));
                inbox.Enqueue(() =>
                {
                    foreach (var (id, lh, sl) in lights) plugin.Store.ApplyRemote(id, lh, sl);
                    plugin.Store.ResetSent(); // our own lights go to the room again
                });
                break;
            }

            case "set":
            {
                var key = root.GetProperty("key").GetString()!;
                var s = Parse(root.GetProperty("s"));
                inbox.Enqueue(() => ApplySet(key, s));
                break;
            }

            case "reset":
            {
                var key = root.GetProperty("key").GetString()!;
                inbox.Enqueue(() => ApplyReset(key));
                break;
            }

            case "lset":
            {
                var id = root.GetProperty("id").GetString();
                if (!ValidId(id)) break;
                var sl = ParseLight(root.GetProperty("l"), out var lh);
                inbox.Enqueue(() => plugin.Store.ApplyRemote(id!, lh, sl));
                break;
            }

            case "ldel":
            {
                var id = root.GetProperty("id").GetString();
                if (!ValidId(id)) break;
                inbox.Enqueue(() => plugin.Store.RemoveRemote(id!));
                break;
            }
        }
    }

    // ---------- application des messages recus (thread du jeu) ----------

    private void ApplySet(string key, LampSetting s)
    {
        plugin.Config.Lamps[key] = s;
        // Pour que l'objet apparaisse aussi chez nous s'il n'a pas de vraie lumiere (ex : spots).
        plugin.Config.ExtraLamps.Add(key);
        plugin.Save();
    }

    private void ApplyReset(string key)
    {
        plugin.Config.Lamps.Remove(key);
        var l = plugin.Scanner.Lamps.FirstOrDefault(x => x.Key == key);
        if (l != null) plugin.Scanner.Restore(l);
        plugin.Save();
    }

    private void ApplyState(List<(string key, LampSetting s)> list)
    {
        if (list.Count == 0)
        {
            // Salle vide : on y depose nos reglages actuels pour les joueurs qui arriveront.
            foreach (var key in plugin.Config.Lamps.Keys.ToList()) QueueSet(key);
            return;
        }
        foreach (var (key, s) in list) ApplySet(key, s);
    }
}
