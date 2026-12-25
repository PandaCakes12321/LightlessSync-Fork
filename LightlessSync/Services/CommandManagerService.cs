using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Plugin.Services;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI;
using LightlessSync.WebAPI;
using System.Globalization;

namespace LightlessSync.Services;

public sealed class CommandManagerService : IDisposable
{
    private const string _longName = "/lightless";
    private const string _shortName = "/light";
    // /lsync: flips World Sync (the nearby public sync). Turning it on needs the confirm in the Lightfinder panel.
    private const string _syncsName = "/lsync";
    private readonly LightFinderService _lightFinder;
    private readonly LightlessConfigService _lightlessConfig;

    private readonly ApiController _apiController;
    private readonly ICommandManager _commandManager;
    private readonly LightlessMediator _mediator;
    private readonly UiService _uiService;
    private readonly PerformanceCollectorService _performanceCollectorService;
    private readonly CacheMonitor _cacheMonitor;
    private readonly ServerConfigurationManager _serverConfigurationManager;

    public CommandManagerService(ICommandManager commandManager, PerformanceCollectorService performanceCollectorService,
        ServerConfigurationManager serverConfigurationManager, CacheMonitor periodicFileScanner,
        ApiController apiController, LightlessMediator mediator, UiService uiService, LightFinderService lightFinder, LightlessConfigService lightlessConfig)
    {
        _lightFinder = lightFinder;
        _lightlessConfig = lightlessConfig;
        _commandManager = commandManager;
        _performanceCollectorService = performanceCollectorService;
        _serverConfigurationManager = serverConfigurationManager;
        _cacheMonitor = periodicFileScanner;
        _apiController = apiController;
        _mediator = mediator;
        _uiService = uiService;
        _commandManager.AddHandler(_longName, new CommandInfo(OnCommand)
        {
            HelpMessage = $"\u2191;"
        });
        _commandManager.AddHandler(_syncsName, new CommandInfo(OnSyncsCommand)
        {
            HelpMessage = "Flips World Sync on or off. Just /lsync."
        });
        _commandManager.AddHandler(_shortName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Opens the Lightless UI" + Environment.NewLine + Environment.NewLine +
                "Additionally possible commands:" + Environment.NewLine +
                "\t /light toggle - Disconnects from Lightless, if connected. Connects to Lightless, if disconnected" + Environment.NewLine +
                "\t /light toggle on|off - Connects or disconnects to Lightless respectively" + Environment.NewLine +
                "\t /light gpose - Opens the Lightless Character Data Hub window" + Environment.NewLine +
                "\t /light analyze - Opens the Lightless Character Data Analysis window" + Environment.NewLine +
                "\t /light settings - Opens the Lightless Settings window" + Environment.NewLine +
                "\t /light finder - Opens Lightfinder in the main window" + Environment.NewLine +
                "\t /light chat - Opens the Lightless Chat window" + Environment.NewLine +
                "\t /light diag - Opens the Lightless Diagnostics settings window" + Environment.NewLine +
                "\t /light resetui - Resets the position and size of all Lightless windows and opens the main (or setup) window"
        });
    }
    
    public void Dispose()
    {
        _commandManager.RemoveHandler(_longName);
        _commandManager.RemoveHandler(_shortName);
        _commandManager.RemoveHandler(_syncsName);
    }

    private void OnSyncsCommand(string command, string args)
    {
        var config = _lightlessConfig.Current;
        if (config.NearbySyncEnabled)
        {
            config.NearbySyncEnabled = false;
            _lightlessConfig.Save();
            _mediator.Publish(new NotificationMessage("World Sync", "World Sync is off.", NotificationType.Info));
            return;
        }

        // turning it on keeps its confirmation: open Lightfinder and confirm there
        _mediator.Publish(new NotificationMessage("World Sync", "Turn it on from Lightfinder (/light finder) and confirm there.", NotificationType.Info));
    }

    private void OnCommand(string command, string args)
    {
        var splitArgs = args.ToLowerInvariant().Trim().Split(" ", StringSplitOptions.RemoveEmptyEntries);

        if (splitArgs.Length > 0 && string.Equals(splitArgs[0], "resetui", StringComparison.OrdinalIgnoreCase))
        {
            _mediator.Publish(new ResetUiLayoutMessage());
            _uiService.OpenSetupIfRequired();
            return;
        }

        if (_uiService.OpenSetupIfRequired())
            return;

        if (splitArgs.Length == 0)
        {
            _mediator.Publish(new UiToggleMessage(typeof(CompactUi)));
            return;
        }

        if (string.Equals(splitArgs[0], "toggle", StringComparison.OrdinalIgnoreCase))
        {
            if (_apiController.ServerState == WebAPI.SignalR.Utils.ServerState.Disconnecting)
            {
                _mediator.Publish(new NotificationMessage("Lightless disconnecting", "Cannot use /toggle while Lightless is still disconnecting",
                    NotificationType.Error));
                return;
            }

            if (_serverConfigurationManager.CurrentServer == null) return;
            var fullPause = splitArgs.Length > 1 ? splitArgs[1] switch
            {
                "on" => false,
                "off" => true,
                _ => !_serverConfigurationManager.CurrentServer.FullPause,
            } : !_serverConfigurationManager.CurrentServer.FullPause;

            if (fullPause != _serverConfigurationManager.CurrentServer.FullPause)
                _ = _apiController.SetConnectionPausedAsync(fullPause);
        }
        else if (string.Equals(splitArgs[0], "gpose", StringComparison.OrdinalIgnoreCase))
        {
            _mediator.Publish(new UiToggleMessage(typeof(CharaDataHubUi)));
        }
        else if (string.Equals(splitArgs[0], "rescan", StringComparison.OrdinalIgnoreCase))
        {
            _cacheMonitor.InvokeScan();
        }
        else if (string.Equals(splitArgs[0], "perf", StringComparison.OrdinalIgnoreCase))
        {
            if (splitArgs.Length > 1 && int.TryParse(splitArgs[1], CultureInfo.InvariantCulture, out var limitBySeconds))
            {
                _performanceCollectorService.PrintPerformanceStats(limitBySeconds);
            }
            else
            {
                _performanceCollectorService.PrintPerformanceStats();
            }
        }
        else if (string.Equals(splitArgs[0], "copyperf", StringComparison.OrdinalIgnoreCase))
        {
            var seconds = 60;
            if (splitArgs.Length > 1 && int.TryParse(splitArgs[1], CultureInfo.InvariantCulture, out var s))
                seconds = s;
            var text = _performanceCollectorService.GetPerformanceStatsText(seconds);
            ImGui.SetClipboardText(text);
            _mediator.Publish(new NotificationMessage("Performance Stats", "Copied to clipboard", NotificationType.Info));
        }
        else if (string.Equals(splitArgs[0], "medi", StringComparison.OrdinalIgnoreCase))
        {
            _mediator.PrintSubscriberInfo();
        }
        else if (string.Equals(splitArgs[0], "analyze", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(splitArgs[0], "analysis", StringComparison.OrdinalIgnoreCase))
        {
            _mediator.Publish(new UiToggleMessage(typeof(DataAnalysisUi)));
        }
        else if (string.Equals(splitArgs[0], "settings", StringComparison.OrdinalIgnoreCase))
        {
            _mediator.Publish(new UiToggleMessage(typeof(SettingsUi)));
        }
        else if (string.Equals(splitArgs[0], "diag", StringComparison.OrdinalIgnoreCase))
        {
            _mediator.Publish(new OpenDiagnosticSettingsMessage());
        }
        else if (string.Equals(splitArgs[0], "finder", StringComparison.OrdinalIgnoreCase))
        {
            _mediator.Publish(new OpenCompactLightfinderPanelMessage());
        }
        else if (string.Equals(splitArgs[0], "chat", StringComparison.OrdinalIgnoreCase))
        {
            _mediator.Publish(new UiToggleMessage(typeof(ZoneChatUi)));
        }
    }
}