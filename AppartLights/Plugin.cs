using System;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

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

    private const string CommandName = "/lampes";

    public Configuration Config { get; }
    public LampScanner Scanner { get; }
    public SyncClient Sync { get; }

    private readonly WindowSystem windowSystem = new("AppartLights");
    private readonly MainWindow mainWindow;
    private long lastTick;

    public Plugin()
    {
        Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Scanner = new LampScanner(this);
        Sync = new SyncClient(this);
        if (Config.SyncEnabled) Sync.Start();
        mainWindow = new MainWindow(this);
        windowSystem.AddWindow(mainWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo((_, _) => mainWindow.Toggle())
        {
            HelpMessage = "Ouvre la fenetre des lampes de l'appartement."
        });

        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi += mainWindow.Toggle;
        Framework.Update += OnUpdate;
        ClientState.TerritoryChanged += OnTerritoryChanged;
    }

    private void OnTerritoryChanged(uint territory) => Scanner.Forget();

    // Une fois par seconde : relit les lampes et reapplique les reglages sauvegardes
    // (utile a l'entree dans l'appart, quand les lumieres sont recreees, et si le jeu remet une valeur).
    private void OnUpdate(IFramework framework)
    {
        try { Sync.Pump(); }
        catch (Exception e) { Log.Error(e, "Sync.Pump"); }

        var now = Environment.TickCount64;
        if (now - lastTick < 1000) return;
        lastTick = now;
        try
        {
            Scanner.Refresh();
            Scanner.ApplyAll();
        }
        catch (Exception e)
        {
            Log.Error(e, "Erreur pendant la mise a jour des lampes");
        }
    }

    public void Save() => PluginInterface.SavePluginConfig(Config);

    public void Dispose()
    {
        Framework.Update -= OnUpdate;
        ClientState.TerritoryChanged -= OnTerritoryChanged;
        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= mainWindow.Toggle;
        Sync.Dispose();
        try { Scanner.RestoreAll(); } catch (Exception e) { Log.Error(e, "RestoreAll"); }
        windowSystem.RemoveAllWindows();
        CommandManager.RemoveHandler(CommandName);
    }
}
