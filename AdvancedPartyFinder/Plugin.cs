using System.Net.Http;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using AdvancedPartyFinder.Services;
using AdvancedPartyFinder.Windows;

namespace AdvancedPartyFinder;

public sealed class Plugin : IDalamudPlugin
{
    private const string PrimaryCommand = "/apf";
    private const string AltCommand = "/advpf";
    private const string VenuesCommand = "/venues";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly IPluginLog log;
    private readonly List<string> registeredCommands = [];

    private readonly Configuration config;
    private readonly SocketsHttpHandler sharedPublicHttpHandler;
    private readonly PartyFinderScanner scanner;
    private readonly ApfEncoderService encoderService;
    private readonly WebVenueDirectoryService webDirectoryService;
    private readonly VenueBannerCache bannerCache;
    private readonly VenueWebsiteSyncScraper websiteSyncScraper;
    private readonly LifestreamBridge lifestream;
    private readonly ApfIpcProvider ipcProvider;

    private readonly WindowSystem windowSystem = new("AdvancedPartyFinder");
    private readonly MainWindow mainWindow;
    private readonly SettingsWindow settingsWindow;
    private readonly NativeStyledPfButton nativePfButton;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IPartyFinderGui partyFinderGui,
        IFramework framework,
        IGameGui gameGui,
        IAddonLifecycle addonLifecycle,
        IGameInteropProvider gameInterop,
        ITextureProvider textureProvider,
        IClientState clientState,
        IPlayerState playerState,
        IObjectTable objectTable,
        ICondition condition,
        IChatGui chatGui,
        IKeyState keyState,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.log = log;

        this.config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        if (this.config.Normalize())
            SaveConfig();

        MainWindow? mainWinRef = null;
        this.scanner = new PartyFinderScanner(
            partyFinderGui,
            framework,
            gameGui,
            addonLifecycle,
            clientState,
            condition,
            log,
            config,
            () => config.AutoScanOnOpen && (mainWinRef?.IsOpen ?? false),
            gameInterop);
        this.sharedPublicHttpHandler = PublicHttpClientFactory.CreatePinnedPublicHandler();
        this.encoderService = new ApfEncoderService(pluginInterface, config, log);
        this.webDirectoryService = new WebVenueDirectoryService(sharedPublicHttpHandler, config, log);
        this.bannerCache = new VenueBannerCache(sharedPublicHttpHandler, textureProvider, log);
        this.websiteSyncScraper = new VenueWebsiteSyncScraper(sharedPublicHttpHandler, log);
        this.lifestream = new LifestreamBridge(pluginInterface, framework, objectTable, condition, chatGui, log);
        this.ipcProvider = new ApfIpcProvider(pluginInterface, log);

        this.settingsWindow = new SettingsWindow(
            config,
            SaveConfig,
            () => mainWindow?.NotifyConfigChanged(),
            encoderService,
            webDirectoryService);

        this.mainWindow = new MainWindow(
            pluginInterface.UiBuilder,
            keyState,
            scanner,
            encoderService,
            webDirectoryService,
            bannerCache,
            websiteSyncScraper,
            lifestream,
            settingsWindow,
            config,
            SaveConfig,
            () => playerState.HomeWorld.ValueNullable?.Name.ExtractText() ?? string.Empty);
        mainWinRef = this.mainWindow;

        this.nativePfButton = new NativeStyledPfButton(
            gameGui,
            textureProvider,
            pluginInterface.UiBuilder.FontAtlas,
            scanner,
            config,
            () => mainWindow.IsOpen = !mainWindow.IsOpen);

        windowSystem.AddWindow(mainWindow);
        windowSystem.AddWindow(settingsWindow);
        windowSystem.AddWindow(nativePfButton);

        var cmdInfo = new CommandInfo(OnCommand)
        {
            HelpMessage = "Open Advanced Party Finder venue browser. Subcommands: scan, settings",
        };

        TryAddCommand(PrimaryCommand, cmdInfo);
        TryAddCommand(AltCommand, cmdInfo);
        TryAddCommand(VenuesCommand, cmdInfo);

        pluginInterface.UiBuilder.Draw += DrawUi;
        pluginInterface.UiBuilder.OpenMainUi += OpenMainUi;
        pluginInterface.UiBuilder.OpenConfigUi += OpenConfigUi;
    }

    public void Dispose()
    {
        pluginInterface.UiBuilder.Draw -= DrawUi;
        pluginInterface.UiBuilder.OpenMainUi -= OpenMainUi;
        pluginInterface.UiBuilder.OpenConfigUi -= OpenConfigUi;

        foreach (var cmd in registeredCommands)
            commandManager.RemoveHandler(cmd);
        registeredCommands.Clear();

        windowSystem.RemoveAllWindows();
        mainWindow.Dispose();
        nativePfButton.Dispose();
        lifestream.Dispose();
        websiteSyncScraper.Dispose();
        bannerCache.Dispose();
        webDirectoryService.Dispose();
        sharedPublicHttpHandler.Dispose();
        encoderService.Dispose();
        scanner.Dispose();
        ipcProvider.Dispose();
    }

    private void TryAddCommand(string command, CommandInfo info)
    {
        try
        {
            if (commandManager.AddHandler(command, info))
                registeredCommands.Add(command);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Could not register command {Command} (it may already be claimed by another plugin)", command);
        }
    }

    private void OnCommand(string command, string args)
    {
        var trimmed = args.Trim().ToLowerInvariant();
        switch (trimmed)
        {
            case "scan":
                mainWindow.IsOpen = true;
                scanner.TryStartSilentScan();
                break;
            case "settings":
            case "config":
                mainWindow.IsOpen = true;
                mainWindow.ToggleSettingsOverlay();
                break;
            default:
                mainWindow.IsOpen = !mainWindow.IsOpen;
                break;
        }
    }

    private void DrawUi() => windowSystem.Draw();
    private void OpenMainUi() => mainWindow.IsOpen = true;
    private void OpenConfigUi()
    {
        mainWindow.IsOpen = true;
        mainWindow.OpenSettingsOverlay();
    }
    private void SaveConfig() => pluginInterface.SavePluginConfig(config);
}
