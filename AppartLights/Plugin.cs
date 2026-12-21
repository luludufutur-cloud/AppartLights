using System;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Pictomancy;

namespace AppartLights;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider Interop { get; private set; } = null!;

    private const string CommandName = "/lampes";
    private const string CommandAlias = "/lights";

    public Configuration Config { get; }
    public LampScanner Scanner { get; }
    public SyncClient Sync { get; }
    public CustomLights Custom { get; }
    public GizmoOverlay Gizmo { get; }
    public LightStore Store { get; }

    private readonly WindowSystem windowSystem = new("AppartLights");
    private readonly MainWindow mainWindow;
    private long lastTick;
    private PctContext? pct;

    public Plugin()
    {
        Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Scanner = new LampScanner(this);
        Sync = new SyncClient(this);
        Custom = new CustomLights(Interop);
        try { pct = PctService.Initialize(PluginInterface); }
        catch (Exception e) { Log.Error(e, "Pictomancy.Initialize"); }
        Store = new LightStore(this);
        Gizmo = new GizmoOverlay(this);
        if (Config.Rooms.Count == 0 && Config.SyncRoom.Trim().Length > 0)
        {
            var old = new RoomInfo { Name = "Default", Code = Config.SyncRoom.Trim(), Enabled = Config.SyncEnabled };
            Config.Rooms.Add(old);
            Config.DefaultRoomId = old.Id;
            Save();
        }
        if (!Config.CategoriesMigrated)
        {
            if (!Config.Categories.Contains("My lights")) Config.Categories.Insert(0, "My lights");
            Config.CategoriesMigrated = true;
            Save();
        }
        Sync.Refresh();
        mainWindow = new MainWindow(this);
        windowSystem.AddWindow(mainWindow);
        var editorWindow = new LightEditorWindow(mainWindow);
        mainWindow.Editor = editorWindow;
        windowSystem.AddWindow(editorWindow);

        foreach (var cmd in new[] { CommandName, CommandAlias })
            CommandManager.AddHandler(cmd, new CommandInfo((_, _) => mainWindow.Toggle())
            {
                HelpMessage = "Opens the apartment lights window."
            });

        // Keep the LED bars (drawn through this plugin's UI) visible when the game UI is hidden,
        // in cutscenes and in GPose. The settings window hides itself instead (see MainWindow.DrawConditions).
        PluginInterface.UiBuilder.DisableUserUiHide = true;
        PluginInterface.UiBuilder.DisableCutsceneUiHide = true;
        PluginInterface.UiBuilder.DisableGposeUiHide = true;

        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.Draw += Gizmo.Draw;
        PluginInterface.UiBuilder.OpenMainUi += mainWindow.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi += mainWindow.Toggle;
        Framework.Update += OnUpdate;
        ClientState.TerritoryChanged += OnTerritoryChanged;
    }

    private void OnTerritoryChanged(uint territory)
    {
        Scanner.Forget();
        Store.Left();
        try { Custom.DestroyAll(); } catch (Exception e) { Log.Error(e, "Custom.DestroyAll"); }
    }

    // Une fois par seconde : relit les lampes et reapplique les reglages sauvegardes
    // (utile a l'entree dans l'appart, quand les lumieres sont recreees, et si le jeu remet une valeur).
    private void OnUpdate(IFramework framework)
    {
        try { Sync.Pump(); }
        catch (Exception e) { Log.Error(e, "Sync.Pump"); }

        try { Scanner.ApplyEffects(); }
        catch (Exception e) { Log.Error(e, "ApplyEffects"); }

        try { Store.ApplyEffects(); }
        catch (Exception e) { Log.Error(e, "Store.ApplyEffects"); }

        var now = Environment.TickCount64;
        if (now - lastTick < 1000) return;
        lastTick = now;
        try
        {
            Scanner.Refresh();
            Scanner.ApplyAll();
            try { Store.Tick(); } catch (Exception e) { Log.Error(e, "Store.Tick"); }
        }
        catch (Exception e)
        {
            Log.Error(e, "Error while updating lamps");
        }
    }

    public void Save() => PluginInterface.SavePluginConfig(Config);

    public void Dispose()
    {
        Framework.Update -= OnUpdate;
        ClientState.TerritoryChanged -= OnTerritoryChanged;
        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.Draw -= Gizmo.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= mainWindow.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi -= mainWindow.Toggle;
        Sync.Dispose();
        try { Store.SaveNow(); } catch (Exception e) { Log.Error(e, "Store.SaveNow"); }
        try { Custom.Dispose(); } catch (Exception e) { Log.Error(e, "Custom.Dispose"); }
        try { Scanner.RestoreAll(); } catch (Exception e) { Log.Error(e, "RestoreAll"); }
        try { pct?.Dispose(); } catch (Exception e) { Log.Error(e, "Pictomancy.Dispose"); }
        windowSystem.RemoveAllWindows();
        CommandManager.RemoveHandler(CommandName);
        CommandManager.RemoveHandler(CommandAlias);
    }
}
