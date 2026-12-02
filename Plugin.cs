using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using HousingFrenzy.Services;
using HousingFrenzy.Windows;

namespace HousingFrenzy;

public sealed class Plugin : IDalamudPlugin
{
    public static readonly string CurrentVersion =
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(4) ?? "1.0.0.0";

    private const string CommandPrimary = "/housingfrenzy";
    private const string CommandAlias = "/hf";

    [PluginService] public static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] public static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] public static IClientState ClientState { get; private set; } = null!;
    [PluginService] public static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] public static IDataManager DataManager { get; private set; } = null!;
    [PluginService] public static IGameGui GameGui { get; private set; } = null!;
    [PluginService] public static IFramework Framework { get; private set; } = null!;
    [PluginService] public static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] public static ICondition Condition { get; private set; } = null!;
    [PluginService] public static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] public static IPluginLog Log { get; private set; } = null!;

    public static Configuration Config { get; private set; } = null!;

    private readonly WindowSystem windowSystem = new("HousingFrenzy");
    private readonly LuminaItemCatalog catalog;
    private readonly InventoryScannerService scanner;
    private readonly HousingScanService housingScan;
    private readonly UniversalisClient universalis;
    private readonly AutoBuyerService buyer;
    private readonly MainWindow mainWindow;

    public Plugin()
    {
        Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Config.LocalSnapshotCache ??= new();

        catalog = new LuminaItemCatalog();
        scanner = new InventoryScannerService();
        housingScan = new HousingScanService(catalog, scanner);
        universalis = new UniversalisClient();
        buyer = new AutoBuyerService(catalog, scanner);
        mainWindow = new MainWindow(catalog, scanner, housingScan, universalis, buyer, Config);

        windowSystem.AddWindow(mainWindow);

        CommandManager.AddHandler(CommandPrimary, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open or close HousingFrenzy."
        });
        CommandManager.AddHandler(CommandAlias, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open or close HousingFrenzy."
        });

        PluginInterface.UiBuilder.Draw += DrawUI;
        PluginInterface.UiBuilder.OpenConfigUi += OpenMainUi;
        PluginInterface.UiBuilder.OpenMainUi += OpenMainUi;
        Framework.Update += OnFrameworkUpdate;

        Log.Information($"HousingFrenzy v{CurrentVersion} initialized.");
    }

    private void OnCommand(string command, string args) => mainWindow.Toggle();
    private void OpenMainUi() => mainWindow.IsOpen = true;
    private void DrawUI() => windowSystem.Draw();

    private void OnFrameworkUpdate(IFramework framework)
    {
        scanner.TickAutoSnapshot();
        housingScan.Update();
        buyer.Update();
    }

    public void Dispose()
    {
        Framework.Update -= OnFrameworkUpdate;
        PluginInterface.UiBuilder.Draw -= DrawUI;
        PluginInterface.UiBuilder.OpenConfigUi -= OpenMainUi;
        PluginInterface.UiBuilder.OpenMainUi -= OpenMainUi;

        CommandManager.RemoveHandler(CommandPrimary);
        CommandManager.RemoveHandler(CommandAlias);

        windowSystem.RemoveAllWindows();
        mainWindow.Dispose();
        housingScan.Dispose();
        buyer.Dispose();
        universalis.Dispose();
        Config.Save();

        Log.Information("HousingFrenzy disposed.");
    }
}
