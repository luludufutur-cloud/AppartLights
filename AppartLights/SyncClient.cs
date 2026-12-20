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
    // One connection per enabled room.
    private sealed class Conn
    {
        public string RoomId = "";
        public string CodeHash = "";
        public CancellationTokenSource Cts = new();
        public ClientWebSocket? Ws;
        public readonly SemaphoreSlim SendLock = new(1, 1);
        public volatile string Status = "Connecting...";
        public volatile int Peers;
    }

    private readonly Plugin plugin;
    private readonly ConcurrentQueue<Action> inbox = new();
    private readonly Dictionary<string, bool> pending = new(); // cle -> true = set, false = reset
    private readonly object pendingLock = new();
    private readonly Dictionary<string, Conn> conns = new(); // room id -> connection (game thread only)
    private long lastFlush;
    // Furniture settings received per apartment (applied when we are in that apartment).
    private readonly Dictionary<string, Dictionary<string, LampSetting>> lampCache = new();
    private string lastHome = "";

    public bool Running => conns.Count > 0;
    public int Peers => conns.Values.Select(c => c.Peers).DefaultIfEmpty(0).Max();
    public string Status
    {
        get
        {
            if (conns.Count == 0) return "Disconnected";
            var ok = conns.Values.Count(c => c.Status == "Connected");
            return $"{ok}/{conns.Count} room(s) connected";
        }
    }
    public bool IsConnected(string roomId) => conns.TryGetValue(roomId, out var c) && c.Status == "Connected";
    public int PeersOf(string roomId) => conns.TryGetValue(roomId, out var c) ? c.Peers : 0;
    public string StatusOf(string roomId) => conns.TryGetValue(roomId, out var c) ? c.Status : "Code too short (6 characters minimum)";

    public SyncClient(Plugin plugin) => this.plugin = plugin;

    // Serveur relais en dur : les joueurs n'ont qu'a saisir le code de salle.
    public const string RelayUrl = "wss://appartlights-relay.onrender.com";

    // Opens the connections of the enabled rooms and closes the others.
    public void Refresh()
    {
        if (!ValidUrl(RelayUrl, out _)) return;
        var wanted = plugin.Config.Rooms
            .Where(r => r.Enabled && r.Code.Trim().Length >= 6)
            .GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First());
        foreach (var id in conns.Keys.ToList())
        {
            if (wanted.TryGetValue(id, out var r) && conns[id].CodeHash == Hash(r.Code)) continue;
            StopConn(conns[id]);
            conns.Remove(id);
        }
        foreach (var r in wanted.Values)
        {
            if (conns.ContainsKey(r.Id)) continue;
            var c = new Conn { RoomId = r.Id, CodeHash = Hash(r.Code) };
            conns[r.Id] = c;
            var token = c.Cts.Token;
            _ = Task.Run(() => RunAsync(c, token));
        }
    }

    // Reconnects everything (the relay then sends the state of each room again).
    public void Reconnect()
    {
        Stop();
        Refresh();
    }

    private static void StopConn(Conn c)
    {
        try { c.Cts.Cancel(); } catch { /* deja annule */ }
        try { c.Ws?.Abort(); } catch { /* deja ferme */ }
        c.Peers = 0;
    }

    public void Stop()
    {
        foreach (var c in conns.Values) StopConn(c);
        conns.Clear();
        lampCache.Clear();
    }

    public void Dispose() => Stop();

    // ---------- which room an apartment uses ----------

    public RoomInfo? RoomForHome(string home)
    {
        var cfg = plugin.Config;
        var id = home.Length > 0 && cfg.HomeRoom.TryGetValue(home, out var h) ? h : cfg.DefaultRoomId;
        return id.Length == 0 ? null : cfg.Rooms.FirstOrDefault(r => r.Id == id);
    }

    private string? RoomIdFor(string home) => RoomForHome(home)?.Id;

    // Connection we may send to for this apartment (null = local only, read only or not connected).
    private Conn? WritableConn(string home)
    {
        var r = RoomForHome(home);
        return r != null && !r.ReadOnly && conns.TryGetValue(r.Id, out var c) ? c : null;
    }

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

        var homeNow = LightStore.CurrentHome();
        if (homeNow != lastHome)
        {
            lastHome = homeNow;
            if (homeNow.Length > 0 && lampCache.TryGetValue(homeNow, out var cached))
            {
                foreach (var (k, v) in cached) ApplySet(k, v);
                plugin.Scanner.ApplyAll();
            }
        }

        List<KeyValuePair<string, bool>> batch;
        lock (pendingLock)
        {
            if (pending.Count == 0) return;
            batch = pending.ToList();
            pending.Clear();
        }
        // Furniture settings go to the room of the apartment we are in, tagged with that apartment.
        if (homeNow.Length == 0) return;
        var conn = WritableConn(homeNow);
        if (conn == null) return;
        foreach (var (lampKey, isSet) in batch)
        {
            var key = homeNow + "|" + lampKey;
            if (isSet && plugin.Config.Lamps.TryGetValue(lampKey, out var s))
                _ = SendAsync(conn, JsonSerializer.Serialize(new { t = "set", key, s = Dto(s) }));
            else if (!isSet)
                _ = SendAsync(conn, JsonSerializer.Serialize(new { t = "reset", key }));
        }
    }

    // ---------- custom lights ----------

    public void SendLight(string home, SavedLight l)
    {
        var conn = WritableConn(home);
        if (conn == null) return;
        var dto = new
        {
            home, name = l.Name, on = l.On, shape = l.Shape,
            x = l.X, y = l.Y, z = l.Z, qx = l.QX, qy = l.QY, qz = l.QZ, qw = l.QW,
            len = l.Length, r = l.R, g = l.G, b = l.B, i = l.Intensity, range = l.Range,
            ft = l.FalloffType, fo = l.Falloff, rb = l.RainbowOn, rp = l.RainbowPeriod, rw = l.RainbowWave,
        };
        _ = SendAsync(conn, JsonSerializer.Serialize(new { t = "lset", id = l.Id, l = dto }));
    }

    public void SendLightDel(string id)
    {
        // We do not know which room had it: every room we may write to hears it (deleting an unknown id does nothing).
        var json = JsonSerializer.Serialize(new { t = "ldel", id });
        foreach (var r in plugin.Config.Rooms)
            if (!r.ReadOnly && conns.TryGetValue(r.Id, out var c)) _ = SendAsync(c, json);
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

    private async Task SendAsync(Conn c, string json)
    {
        var sock = c.Ws;
        if (sock == null || sock.State != WebSocketState.Open) return;
        await c.SendLock.WaitAsync();
        try
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            await sock.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch (Exception e) { Plugin.Log.Warning(e, "Sync: send"); }
        finally { c.SendLock.Release(); }
    }

    // ---------- reseau (thread de fond) ----------

    private async Task RunAsync(Conn c, CancellationToken ct)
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
                c.Ws = sock;
                await sock.ConnectAsync(new Uri(RelayUrl), ct);
                await SendAsync(c, JsonSerializer.Serialize(new { t = "join", room = c.CodeHash }));
                SetStatus(c, ct, "Connected");
                delay = 2000;
                await ReceiveLoop(c, sock, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e)
            {
                Plugin.Log.Warning(e, "Sync: connection");
                SetStatus(c, ct, "Error: " + e.Message);
            }
            finally
            {
                if (ReferenceEquals(c.Ws, mine)) { c.Ws = null; c.Peers = 0; }
            }

            if (ct.IsCancellationRequested) break;
            SetStatus(c, ct, $"Reconnecting in {delay / 1000} s...");
            try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { break; }
            delay = Math.Min(delay * 2, 30000);
        }
    }

    private static void SetStatus(Conn c, CancellationToken ct, string s)
    {
        if (!ct.IsCancellationRequested) c.Status = s;
    }

    private async Task ReceiveLoop(Conn c, ClientWebSocket sock, CancellationToken ct)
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

            try { Handle(c, Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length)); }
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

    private void Handle(Conn c, string text)
    {
        var roomId = c.RoomId;
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        switch (root.GetProperty("t").GetString())
        {
            case "peers":
                c.Peers = root.GetProperty("n").GetInt32();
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
                inbox.Enqueue(() => ApplyState(roomId, list));
                inbox.Enqueue(() =>
                {
                    // Only the lights of apartments that use this room are accepted from it.
                    foreach (var (id, lh, sl) in lights)
                        if (RoomIdFor(lh) == roomId) plugin.Store.ApplyRemote(id, lh, sl);
                    plugin.Store.ResetSent(); // our own lights go to the room again
                });
                break;
            }

            case "set":
            {
                var key = root.GetProperty("key").GetString()!;
                var s = Parse(root.GetProperty("s"));
                inbox.Enqueue(() => ReceiveLamp(roomId, key, s));
                break;
            }

            case "reset":
            {
                var key = root.GetProperty("key").GetString()!;
                inbox.Enqueue(() => ReceiveLamp(roomId, key, null));
                break;
            }

            case "lset":
            {
                var id = root.GetProperty("id").GetString();
                if (!ValidId(id)) break;
                var sl = ParseLight(root.GetProperty("l"), out var lh);
                inbox.Enqueue(() => { if (RoomIdFor(lh) == roomId) plugin.Store.ApplyRemote(id!, lh, sl); });
                break;
            }

            case "ldel":
            {
                var id = root.GetProperty("id").GetString();
                if (!ValidId(id)) break;
                inbox.Enqueue(() =>
                {
                    var h = plugin.Store.HomeOfLight(id!);
                    if (h != null && RoomIdFor(h) == roomId) plugin.Store.RemoveRemote(id!);
                });
                break;
            }
        }
    }

    // ---------- application des messages recus (thread du jeu) ----------

    private static bool SplitKey(string wire, out string home, out string key)
    {
        var i = wire.IndexOf('|');
        if (i < 0) { home = ""; key = wire; return false; }
        home = wire[..i];
        key = wire[(i + 1)..];
        return key.Length > 0;
    }

    // A furniture setting from a room (s = null: reset). Only apartments that use this room are accepted.
    private void ReceiveLamp(string roomId, string wireKey, LampSetting? s)
    {
        var cur = LightStore.CurrentHome();
        if (!SplitKey(wireKey, out var home, out var key))
        {
            // Old version without apartment: only from the room of the apartment we are in.
            if (RoomIdFor(cur) != roomId) return;
            if (s != null) ApplySet(key, s); else ApplyReset(key);
            return;
        }
        if (RoomIdFor(home) != roomId) return;
        if (!lampCache.TryGetValue(home, out var d)) lampCache[home] = d = new();
        if (s != null) d[key] = s; else d.Remove(key);
        if (home == cur)
        {
            if (s != null) ApplySet(key, s); else ApplyReset(key);
        }
    }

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

    private void ApplyState(string roomId, List<(string key, LampSetting s)> list)
    {
        if (list.Count == 0)
        {
            // Empty room: put our current settings there for the players who come later
            // (only the furniture of the apartment we are in, and only if it uses this room).
            if (RoomIdFor(LightStore.CurrentHome()) != roomId) return;
            var here = plugin.Scanner.Lamps.Select(x => x.Key).ToHashSet();
            foreach (var key in plugin.Config.Lamps.Keys.Where(here.Contains).ToList()) QueueSet(key);
            return;
        }
        foreach (var (key, s) in list) ReceiveLamp(roomId, key, s);
    }
}
