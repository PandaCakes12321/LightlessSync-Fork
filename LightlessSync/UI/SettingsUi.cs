using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Events;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.Components;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.UI.Services;
using LightlessSync.UI.Settings;
using LightlessSync.UI.Settings.Tabs;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using LightlessSync.UtilsEnum.Enum;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Routing;
using LightlessSync.API.Routing;
using Microsoft.Extensions.DependencyInjection;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using Environment = System.Environment;

namespace LightlessSync.UI;

public partial class SettingsUi : WindowMediatorSubscriberBase
{
    private const string SettingsTitleLabel = "LIGHTLESS";

    private static readonly DotBackdropStyle SettingsMainDotBackdropStyle = new(new Vector4(0.34f, 0.34f, 0.37f, 0.15f))
    {
        BackgroundColor = new Vector4(0.085f, 0.085f, 0.095f, 0.94f),
        PulseDotColor = new Vector4(0.70f, 0.70f, 0.76f, 0.28f),
        Spacing = 8f,
        Radius = 0.72f,
        CountPadding = 1,
        Shape = DotBackdropShape.RoundedSquare,
    };

    private static readonly RippleFieldLayer[] SettingsMainRippleLayers =
    [
        new RippleFieldLayer(0.48f, 0.42f, 7.4f, 2.2f, 0.58f, 1.6f, 0f, 0.78f),
        new RippleFieldLayer(0.72f, 0.28f, 10.2f, 1.7f, 0.80f, 1.3f, 2.4f, 0.52f),
    ];

    private static readonly RippleFieldLayout SettingsMainRippleLayout = new(
        0.06f,
        0.8f,
        SettingsMainRippleLayers);

    private static readonly Vector4 SettingsSidebarPanelColor = new(0.10f, 0.10f, 0.12f, 0.82f);
    private readonly DotBackdropRenderer _sidebarDotBackdropRenderer = new();
    private readonly DotBackdropRenderer _infoColumnDotBackdropRenderer = new();

    private readonly ApiController _apiController;
    private readonly LightlessConfigService _configService;
    private readonly ConcurrentDictionary<string, DownloadUiTrackedEntry> _currentDownloads = new(StringComparer.Ordinal);
    private readonly IpcManager _ipcManager;
    private readonly PairUiService _pairUiService;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly OptimizationSettingsPanel _optimizationSettingsPanel;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly UiSharedService _uiShared;
    private readonly ITextureProvider _textureProvider;
    private readonly AnimatedHeader _animatedHeader = new();
    private readonly DotBackdropRenderer _settingsMainDotBackdropRenderer = new();
    private readonly RippleFieldAnimator _settingsMainRippleAnimator = new();
    private readonly string _pluginVersionLabel = BuildPluginVersionLabel();

    private string _lastTab = string.Empty;
    private string? _selectedNavigationSection = null;
    private bool _selectGeneralTabOnNextDraw = false;
    private MainSettingsTab _selectedMainTab = MainSettingsTab.General;

    private enum MainSettingsTab
    {
        General,
        Performance,
        Storage,
        Transfers,
        ServiceSettings,
        Notifications,
        Diagnostics,
        Debug,
    }

    private readonly record struct SettingsNavigationSection(
        string Key,
        string Label);

    private readonly record struct SettingsNavigationTab(
        MainSettingsTab Tab,
        string Label,
        FontAwesomeIcon Icon,
        string AccentColorKey,
        SettingsNavigationSection[] Sections)
    {
        public Vector4 AccentColor => UIColors.Get(AccentColorKey);
    }

    private static readonly SettingsNavigationTab[] SettingsNavigationTabs =
    [
        new(MainSettingsTab.General, "General", FontAwesomeIcon.Cog, "LightlessPurple",
        [
            new("Import & Export", "Import & Export"),
            new("Popup & Auto Fill", "Popup & Auto Fill"),
            new("Behavior", "Behavior"),
            new("Lightfinder", "Lightfinder"),
            new("Pair List", "Pair List"),
            new("Blacklist", "Blacklist"),
            new("Profiles", "Profiles"),
            new("Colors", "Colors"),
            new("Server Info Bar", "Server Info Bar"),
            new("Nameplate", "Nameplate"),
            new("Animation & Bones", "Animation & Bones"),
            new("Shaders", "Shaders"),
        ]),
        new(MainSettingsTab.Performance, "Performance", FontAwesomeIcon.ChartLine, "LightlessPurple",
        [
            new("Warnings", "Warnings"),
            new("Auto Pause", "Auto Pause"),
            new("Auto Pause Timing", "Auto Pause Timing"),
            new("Auto Height Pause", "Auto Height Pause"),
            new("Texture Optimization", "Texture Optimization"),
            new("Model Optimization", "Model Optimization"),
            new("Whitelisted UIDs", "Whitelisted UIDs"),
        ]),
        new(MainSettingsTab.Storage, "Storage", FontAwesomeIcon.Database, "LightlessPurple",
        [
            new("Monitoring", "Monitoring"),
            new("Storage Info", "Storage Info"),
            new("Compaction", "Compaction"),
            new("Storage Validation", "Storage Validation"),
            new("Storage Clearing", "Storage Clearing"),
        ]),
        new(MainSettingsTab.Transfers, "Transfers", FontAwesomeIcon.SyncAlt, "LightlessPurple",
        [
            new("Transfer Settings", "Transfer Settings"),
            new("Transfer UI", "Transfer UI"),
            new("Speed Test", "Speed Test"),
            new("Current Transfers", "Current Transfers"),
            new("Blocked Transfers", "Blocked Transfers"),
        ]),
        new(MainSettingsTab.ServiceSettings, "Service", FontAwesomeIcon.Globe, "LightlessPurple",
        [
            new("Census", "Census"),
            new("Character Management", "Character Management"),
            new("Service Configuration", "Service Configuration"),
            new("Secret Key Management", "Secret Key Management"),
            new("Permission Settings", "Permission Settings"),
            new("Deletion", "Deletion"),
        ]),
        new(MainSettingsTab.Notifications, "Notifications", FontAwesomeIcon.Bell, "LightlessPurple",
        [
            new("Notification System", "Notification System"),
            new("Notification Locations", "Notification Locations"),
            new("Basic Settings", "Basic Settings"),
            new("Appearance & Animation", "Appearance & Animation"),
            new("Duration Settings", "Duration Settings"),
            new("Sound Settings", "Sound Settings"),
            new("Online Status Notifications", "Online Status Notifications"),
            new("Pair Request Notifications", "Pair Request Notifications"),
            new("Performance Notifications", "Performance Notifications"),
            new("System Notifications", "System Notifications"),
        ]),
        new(MainSettingsTab.Diagnostics, "Diagnostics", FontAwesomeIcon.Stethoscope, "LightlessPurple",
        [
            new("Basic Information", "Basic Information"),
            new("Diagnostics Tools", "Diagnostics Tools"),
            new("Storage Operations", "Storage Operations"),
            new("Network Operations", "Network Operations"),
        ]),
        new(MainSettingsTab.Debug, "Debug", FontAwesomeIcon.Bug, "LightlessYellow",
        [
            new("Performance Logging", "Performance Logging"),
            new("Tracking Stats", "Tracking Stats"),
            new("PAP Strip Test", "PAP Strip Test"),
            new("Shard Health", "Shard Health"),
            new("Pair Diagnostics", "Pair Diagnostics"),
        ]),
    ];

    private bool _wasOpen = false;

    private readonly RuntimeScopeWorkTracker _workTracker = new();
    private readonly SettingsContext _settingsContext;
    private readonly GeneralSettingsTab _generalTab;
    private readonly NotificationsSettingsTab _notificationsTab;
    private readonly StorageSettingsTab _storageTab;
    private readonly TransfersSettingsTab _transfersTab;
    private readonly DiagnosticsSettingsTab _diagnosticsTab;
    private readonly DebugSettingsTab _debugTab;
    private readonly PerformanceSettingsTab _performanceTab;
    private readonly ServiceSettingsTab _serviceTab;

    public SettingsUi(ILogger<SettingsUi> logger,
        UiSharedService uiShared, LightlessConfigService configService, UiThemeConfigService themeConfigService,
        IDalamudPluginInterface pluginInterface,
        PairUiService pairUiService,
        BlacklistService blacklistService,
        ServerConfigurationManager serverConfigurationManager,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        PairProcessingLimiter pairProcessingLimiter,
        EventAggregator eventAggregator,
        LightlessMediator mediator, PerformanceCollectorService performanceCollector,
        FileUploadManager fileTransferManager,
        FileTransferOrchestrator fileTransferOrchestrator,
        FileDownloadManager fileDownloadManager,
        ShardHealthTracker shardHealthTracker,
        DownloadSessionStats downloadSessionStats,
        FileCacheManager fileCacheManager,
        FileCompactor fileCompactor, BtrfsCompressionManager btrfsCompressionManager,
        ApiController apiController,
        IpcManager ipcManager, CacheMonitor cacheMonitor,
        ITextureProvider textureProvider,
        DalamudUtilService dalamudUtilService, [FromKeyedServices(GatewayDirectory.HttpClientKey)] HttpClient httpClient,
        GatewayRouteService gatewayRoutes,
        EstateBroadcastCoordinator estateBroadcastCoordinator,
        LightFinderSyncshellService lightFinderSyncshellService,
        NameplateService nameplateService,
        ActorObjectService actorObjectService,
        ILocalCharacterDataSnapshotProvider localCharacterDataSnapshotProvider, XivDataAnalyzer xivDataAnalyzer,
        OAuth2StatusPanel oauthStatusPanel, ShutdownParticipants shutdownParticipants) : base(logger, mediator,
        "Lightless Settings",
        performanceCollector)
    {
        _configService = configService;
        _pairUiService = pairUiService;
        _serverConfigurationManager = serverConfigurationManager;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _apiController = apiController;
        _ipcManager = ipcManager;
        _uiShared = uiShared;
        _textureProvider = textureProvider;
        _optimizationSettingsPanel = new OptimizationSettingsPanel(_uiShared, _playerPerformanceConfigService, _pairUiService);
        _settingsContext = new SettingsContext
        {
            Logger = logger,
            Mediator = mediator,
            UiShared = uiShared,
            ConfigService = configService,
            ThemeConfigService = themeConfigService,
            ApiController = apiController,
            PairUiService = pairUiService,
            BlacklistService = blacklistService,
            ServerConfigurationManager = serverConfigurationManager,
            PlayerPerformanceConfigService = playerPerformanceConfigService,
            PairProcessingLimiter = pairProcessingLimiter,
            EventAggregator = eventAggregator,
            PerformanceCollector = performanceCollector,
            FileTransferManager = fileTransferManager,
            FileTransferOrchestrator = fileTransferOrchestrator,
            FileDownloadManager = fileDownloadManager,
            ShardHealthTracker = shardHealthTracker,
            DownloadSessionStats = downloadSessionStats,
            FileCacheManager = fileCacheManager,
            FileCompactor = fileCompactor,
            BtrfsCompressionManager = btrfsCompressionManager,
            IpcManager = ipcManager,
            PluginInterface = pluginInterface,
            CacheMonitor = cacheMonitor,
            DalamudUtilService = dalamudUtilService,
            EstateBroadcastCoordinator = estateBroadcastCoordinator,
            LightFinderSyncshellService = lightFinderSyncshellService,
            HttpClient = httpClient,
            GatewayRoutes = gatewayRoutes,
            NameplateService = nameplateService,
            ActorObjectService = actorObjectService,
            OptimizationSettingsPanel = _optimizationSettingsPanel,
            CurrentDownloads = _currentDownloads,
            CharacterDataSnapshotProvider = localCharacterDataSnapshotProvider,
            XivDataAnalyzer = xivDataAnalyzer,
        };
        _optimizationSettingsPanel.SetSettingsContext(_settingsContext);

        _generalTab = new GeneralSettingsTab(_settingsContext);
        _notificationsTab = new NotificationsSettingsTab(_settingsContext);
        _storageTab = new StorageSettingsTab(_settingsContext, _workTracker);
        _transfersTab = new TransfersSettingsTab(_settingsContext, _workTracker);
        _diagnosticsTab = new DiagnosticsSettingsTab(_settingsContext, _workTracker);
        _debugTab = new DebugSettingsTab(_settingsContext);
        _performanceTab = new PerformanceSettingsTab(_settingsContext);
        _serviceTab = new ServiceSettingsTab(_settingsContext, oauthStatusPanel);

        _animatedHeader.Height = 120f;
        WindowBuilder.For(this)
            .AllowPinning(true)
            .AllowClickthrough(false)
            .SetSizeConstraints(new Vector2(1200f, 800f), new Vector2(1800f, 1200f))
            .AddTitleBarButton(FontAwesomeIcon.FileAlt, "View Update Notes", () => Mediator.Publish(new UiToggleMessage(typeof(UpdateNotesUi))))
            .Apply();

        SubscribeUi<OpenLightfinderSettingsMessage>((_) =>
        {
            IsOpen = true;
            _selectGeneralTabOnNextDraw = true;
            _selectedNavigationSection = "Lightfinder";
        });
        SubscribeUi<OpenPerformanceSettingsMessage>(msg =>
        {
            IsOpen = true;
            _selectGeneralTabOnNextDraw = false;
            _selectedMainTab = MainSettingsTab.Performance;
            _selectedNavigationSection = msg.Section switch
            {
                PerformanceSettingsSection.TextureOptimization => "Texture Optimization",
                PerformanceSettingsSection.ModelOptimization => "Model Optimization",
                _ => null,
            };
        });
        SubscribeUi<OpenDiagnosticSettingsMessage>(msg =>
        {
            IsOpen = true;
            _selectGeneralTabOnNextDraw = false;
            _selectedMainTab = MainSettingsTab.Diagnostics;
            _selectedNavigationSection = "Diagnostics Tools";
        });
        SubscribeUi<SwitchToIntroUiMessage>((_) => IsOpen = false);
        SubscribeUi<CutsceneStartMessage>((_) => UiSharedService_GposeStart());
        SubscribeUi<CutsceneEndMessage>((_) => UiSharedService_GposeEnd());
        Mediator.Subscribe<DownloadStartedMessage>(this,
            msg => _currentDownloads[msg.DownloadKey] = new DownloadUiTrackedEntry(msg.Handler, msg.OwnerKey, msg.DisplayName, msg.DownloadStatus, msg.Progress));
        Mediator.Subscribe<DownloadFinishedMessage>(this, msg => _currentDownloads.TryRemove(msg.DownloadKey, out _));
        Mediator.Subscribe<DownloadClearedMessage>(this, msg =>
        {
            if (string.IsNullOrWhiteSpace(msg.DownloadKey))
            {
                _currentDownloads.Clear();
                return;
            }

            _currentDownloads.TryRemove(msg.DownloadKey, out _);
        });
        shutdownParticipants.Register(_workTracker.ShutdownAsync);
    }

    public override void OnOpen()
    {
        _uiShared.ResetOAuthTasksState();
    }

    public override void OnClose()
    {
        _animatedHeader.ClearParticles();
        _uiShared.EditTrackerPosition = false;
        _transfersTab.OnClose();
        _diagnosticsTab.OnClose();
        _serviceTab.OnClose();
        _debugTab.OnClose();

        base.OnClose();
    }

    protected override void DrawInternal()
    {
        _performanceCollectorService.LogPerformance(this, $"Header", () =>
        {
            _animatedHeader.EnableParticles = _configService.Current.EnableParticleEffects;
            _animatedHeader.EnableBottomGradient = true;
            _animatedHeader.GradientHeight = 250f;
            _animatedHeader.Draw(ImGui.GetContentRegionAvail().X, (_, _) => { });
        });
        DrawSettingsContent();
    }
    private void DrawSettingsContent()
    {
        if (_selectGeneralTabOnNextDraw)
        {
            _selectedMainTab = MainSettingsTab.General;
            _selectGeneralTabOnNextDraw = false;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var availableWidth = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        var sidebarWidth = 240f * scale;
        var infoWidth = 320f * scale;
        var spacing = ImGui.GetStyle().ItemSpacing.X * 1.5f;
        var windowPadding = ImGui.GetStyle().WindowPadding;
        var mainWidth = MathF.Max(1f, availableWidth - sidebarWidth - infoWidth - (spacing * 2f));
        var topBarHeight = 46f * scale;
        var columnCursorPos = ImGui.GetCursorPos();
        var topBarCursorPos = new Vector2(columnCursorPos.X, MathF.Max(0f, columnCursorPos.Y - windowPadding.Y));

        ImGui.SetCursorPos(topBarCursorPos);
        _performanceCollectorService.LogPerformance(this, $"TopBar", () =>
            DrawSettingsTopBar(availableWidth, topBarHeight, sidebarWidth, mainWidth, spacing));

        ImGui.SetCursorPos(new Vector2(columnCursorPos.X, topBarCursorPos.Y + topBarHeight));

        var layoutHeight = MathF.Max(ImGui.GetContentRegionAvail().Y, 420f * scale);
        var layoutMin = ImGui.GetCursorScreenPos();

        _performanceCollectorService.LogPerformance(this, $"Sidebar", () =>
            DrawSettingsNavigationSidebar(sidebarWidth, layoutHeight));
        ImGui.SameLine(0f, spacing);

        _performanceCollectorService.LogPerformance(this, $"MainColumn", () =>
            DrawSettingsMainColumn(mainWidth, layoutHeight));

        ImGui.SameLine(0f, spacing);
        _performanceCollectorService.LogPerformance(this, $"InfoColumn", () =>
            DrawSettingsInfoColumn(infoWidth, layoutHeight));

        DrawSettingsColumnSeparators(layoutMin, layoutHeight, sidebarWidth, mainWidth, spacing);
    }

    private static string BuildPluginVersionLabel()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        return version == null
            ? string.Empty
            : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    private void DrawSettingsTopBar(float width, float height, float sidebarWidth, float mainWidth, float spacing)
    {
        using var bar = ImRaii.Child(
            "SettingsTopBar",
            new Vector2(width, height),
            false,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoBackground);
        if (!bar)
        {
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var drawList = ImGui.GetWindowDrawList();
        var barMin = ImGui.GetWindowPos();
        var barSize = ImGui.GetWindowSize();
        var barMax = barMin + barSize;
        var barBackground = new Vector4(0.105f, 0.105f, 0.115f, 1f);
        var barLine = UIColors.Get("LightlessPurple").WithAlpha(0.16f);

        drawList.AddRectFilled(barMin, barMax, ImGui.GetColorU32(barBackground));
        drawList.AddLine(
            new Vector2(barMin.X, barMax.Y - (1f * scale)),
            new Vector2(barMax.X, barMax.Y - (1f * scale)),
            ImGui.GetColorU32(barLine),
            1f * scale);

        DrawSettingsTitleLabel(barMin, barSize);
        var searchInteraction = DrawSettingsSearchField(drawList, barMin, barSize, sidebarWidth, mainWidth, spacing);
        HandleSettingsSearchInteraction(searchInteraction);
    }

    private void DrawSettingsTitleLabel(Vector2 barMin, Vector2 barSize)
    {
        var scale = ImGuiHelpers.GlobalScale;
        Vector2 titleTextSize;
        using (_uiShared.MediumFont.Push())
        {
            titleTextSize = ImGui.CalcTextSize(SettingsTitleLabel);
        }

        var versionTextSize = ImGui.CalcTextSize(_pluginVersionLabel);
        var titlePos = new Vector2(
            barMin.X + (16f * scale),
            barMin.Y + ((barSize.Y - titleTextSize.Y) * 0.5f));
        var versionPos = new Vector2(
            titlePos.X + titleTextSize.X + (16f * scale),
            titlePos.Y + ((titleTextSize.Y - versionTextSize.Y) * 0.5f));

        using (_uiShared.MediumFont.Push())
        using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessPurple").WithAlpha(0.98f)))
        {
            ImGui.SetCursorScreenPos(titlePos);
            ImGui.TextUnformatted(SettingsTitleLabel);
        }

        if (!string.IsNullOrEmpty(_pluginVersionLabel))
        {
            using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.68f, 0.70f, 0.78f, 0.92f)))
            {
                ImGui.SetCursorScreenPos(versionPos);
                ImGui.TextUnformatted(_pluginVersionLabel);
            }
        }
    }

    private readonly record struct SettingsPluginStatus(
        string Label,
        bool Available,
        string Tooltip);

    private void DrawSettingsInfoColumn(float width, float height)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var spacing = ImGui.GetStyle().ItemSpacing.Y;
        var contentInset = new Vector2(18f, 14f) * scale;
        var compactPluginPillStyle = new StatusPillStyle
        {
            Height = 18f,
            PaddingX = 7f,
            DotRadius = 2.15f,
            DotGap = 5f,
            BorderAlpha = 0.34f,
            FillAlpha = 0.09f,
            HoverFillAlpha = 0.15f,
        };
        var supportPillStyle = new StatusPillStyle
        {
            Height = 26f,
            PaddingX = 10f,
            IconGap = 7f,
            FillAlpha = 0.15f,
            HoverFillAlpha = 0.22f,
            BorderAlpha = 0.42f,
        };
        var mandatoryPlugins = BuildMandatoryPluginStatuses();
        var optionalPlugins = BuildOptionalPluginStatuses();

        DrawPatternedInsetColumn(
            "SettingsInfoColumn",
            "SettingsInfoColumnContent",
            new Vector2(width, height),
            contentInset,
            UIColors.Get("LightlessPurple").WithAlpha(0.20f),
            () =>
        {
            DrawInfoSectionTitle("Service", FontAwesomeIcon.Globe, UIColors.Get("LightlessBlue"));
            DrawServiceInfoSummary();
            DrawInfoSectionBreak(spacing, UIColors.Get("LightlessPurple").WithAlpha(0.22f));

            DrawInfoSectionTitle("Plugins", FontAwesomeIcon.Plug, UIColors.Get("LightlessPurple"));
            DrawPluginInfoGrid(mandatoryPlugins, optionalPlugins, compactPluginPillStyle);
            DrawInfoSectionBreak(spacing, UIColors.Get("LightlessPurple").WithAlpha(0.22f));

            DrawInfoSectionTitle("Community", FontAwesomeIcon.Link, UIColors.Get("LightlessPurpleActive"));
            DrawCommunityLink(
                "settings-support-discord",
                "Join Discord",
                "open the official Lightless community Discord",
                "https://discord.gg/Lightless",
                FontAwesomeIcon.Comments,
                UIColors.Get("LightlessPurpleActive"),
                supportPillStyle);
            DrawCommunityLink(
                "settings-support-docs",
                "Lightless Docs",
                "open the Lightless documentation",
                "https://docs.lightless-sync.org/",
                FontAwesomeIcon.Book,
                UIColors.Get("LightlessBlue"),
                supportPillStyle);
            DrawCommunityLink(
                "settings-support-website",
                "Lightless Website",
                "open the Lightless website",
                "https://lightless-sync.org/",
                FontAwesomeIcon.Globe,
                UIColors.Get("LightlessGreen"),
                supportPillStyle);
            DrawCommunityLink(
                "settings-support-git",
                "Lightless Gitea",
                "open the Lightless Gitea repo",
                "https://git.lightless-sync.org/",
                FontAwesomeIcon.Code,
                UIColors.Get("LightlessYellow"),
                supportPillStyle);
        }, _infoColumnDotBackdropRenderer);
    }

    private void DrawSettingsMainColumn(float width, float height)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var contentInsetLeft = 18f * scale;
        var contentInsetTop = 14f * scale;
        var contentInsetRight = 18f * scale;
        var contentInsetBottom = 14f * scale;
        var scrollbarBg = new Vector4(0.07f, 0.07f, 0.09f, 0.78f);
        var scrollbarGrab = UIColors.Get("LightlessPurpleDefault") with { W = 0.78f };
        var scrollbarGrabHovered = UIColors.Get("LightlessPurpleActive") with { W = 0.90f };
        var scrollbarGrabActive = UIColors.Get("LightlessBlue") with { W = 0.96f };

        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12f, 12f) * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ScrollbarSize, 14f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ScrollbarRounding, 0f))
        using (ImRaii.PushColor(ImGuiCol.ChildBg, Vector4.Zero))
        using (ImRaii.PushColor(ImGuiCol.ScrollbarBg, scrollbarBg))
        using (ImRaii.PushColor(ImGuiCol.ScrollbarGrab, scrollbarGrab))
        using (ImRaii.PushColor(ImGuiCol.ScrollbarGrabHovered, scrollbarGrabHovered))
        using (ImRaii.PushColor(ImGuiCol.ScrollbarGrabActive, scrollbarGrabActive))
        using (var mainContent = ImRaii.Child("SettingsMainContent", new Vector2(width, height), false))
        {
            if (!mainContent)
            {
                return;
            }

            var mainContentPos = ImGui.GetWindowPos();
            var mainContentSize = ImGui.GetWindowSize();
            _performanceCollectorService.LogPerformance(this, $"MC.DotBackdrop", () =>
            {
                _settingsMainDotBackdropRenderer.DrawHybrid(
                    ImGui.GetWindowDrawList(),
                    mainContentPos,
                    mainContentSize,
                    SettingsMainDotBackdropStyle,
                    _settingsMainRippleAnimator,
                    SettingsMainRippleLayout,
                    _textureProvider);
            });

            // click ripples on the backdrop
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows))
            {
                _settingsMainRippleAnimator.AddClickRipple(ImGui.GetMousePos() - mainContentPos);
            }

            var innerSize = new Vector2(
                MathF.Max(1f, ImGui.GetWindowSize().X - contentInsetLeft - contentInsetRight),
                MathF.Max(1f, ImGui.GetWindowSize().Y - contentInsetTop - contentInsetBottom));
            ImGui.SetCursorPos(new Vector2(contentInsetLeft, contentInsetTop));

            using var inset = ImRaii.Child("SettingsMainContentInset", innerSize, false, ImGuiWindowFlags.NoBackground);
            if (inset)
            {
                using var infoCalloutScope = InfoCalloutScope.Push();
                using var settingsPageChromeScope = SettingsPageChromeScope.Push();
                using var settingsCardScope = SettingsCardScope.Push(_uiShared.SettingsRowTitleFont);
                using var settingsActionButtonScope = SettingsActionButtonScope.Push();
                using var settingsComboScope = SettingsComboScope.Push();
                using var settingsSliderScope = SettingsSliderScope.Push();
                using var settingsSearchHighlightCanvas = Selune.Begin(
                    _settingsSearchHighlightBrush,
                    ImGui.GetWindowDrawList(),
                    ImGui.GetWindowPos(),
                    ImGui.GetWindowSize(),
                    new SeluneGradientSettings
                    {
                        GradientColor = UIColors.Get("LightlessPurple"),
                        HighlightColor = UIColors.Get("LightlessPurple"),
                        HighlightPeakAlpha = 0.16f,
                        HighlightEdgeAlpha = 0.02f,
                        HighlightFadeInSpeed = 18f,
                        HighlightFadeOutSpeed = 7f,
                        HighlightBorderRounding = 6f,
                    });

                _performanceCollectorService.LogPerformance(this, $"MC.TabContent", () =>
                    DrawSelectedSettingsTab());
                settingsSearchHighlightCanvas.DrawHighlightOnly(ImGui.GetIO().DeltaTime);
                _settingsContext.AdvanceSearchHighlight(ImGui.GetIO().DeltaTime);

                var footerAccent = SettingsPageChromeScope.ResolveAccent(UIColors.Get("LightlessPurpleActive"));
                var footerStyle = new PageLineDividerStyle
                {
                    TopPadding = 0f,
                    BottomPadding = 2f,
                    TextGap = 12f,
                    LineThickness = 1.6f,
                };
                var footerHeight = PageLineDivider.CalcHeight("end of page", footerStyle);
                var footerSpacing = 18f * scale;
                var footerStartY = ImGui.GetCursorPosY() + MathF.Max(footerSpacing, ImGui.GetContentRegionAvail().Y - footerHeight);
                ImGui.SetCursorPosY(footerStartY);

                PageLineDivider.Draw(
                    "end of page",
                    footerAccent with { W = 0.96f },
                    footerAccent with { W = 0.80f },
                    PageLineDividerAlignment.Center,
                    footerStyle);
            }
        }
    }

    private void DrawServiceInfoSummary()
    {
        var isConnected = _apiController.ServerState is ServerState.Connected;
        var serviceAccent = isConnected ? UIColors.Get("LightlessBlue") : UIColors.Get("DimRed");
        var currentServerName = _serverConfigurationManager.CurrentServer?.ServerName ?? "No service selected";
        var serviceLead = isConnected
            ? $"{_apiController.OnlineUsers.ToString(CultureInfo.InvariantCulture)} online"
            : "Unavailable";

        DrawInfoLead(serviceLead, serviceAccent, 1.14f);
        DrawInfoLine(currentServerName, UIColors.Get("LightlessGrey"), FontAwesomeIcon.Server);
        ImGui.Dummy(new Vector2(0f, 4f * ImGuiHelpers.GlobalScale));
        StatusPill.Draw(
            "settings-service-status",
            isConnected ? "Connected" : "Disconnected",
            serviceAccent,
            active: isConnected);
    }

    private void DrawPluginInfoGrid(SettingsPluginStatus[] mandatoryPlugins, SettingsPluginStatus[] optionalPlugins, StatusPillStyle pillStyle)
    {
        if (!ImGui.BeginTable(
                "settings-info-plugin-grid",
                2,
                ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.PadOuterX))
        {
            return;
        }

        ImGui.TableNextColumn();
        DrawPluginInfoColumn("required", "Required", FontAwesomeIcon.Plug, UIColors.Get("LightlessPurple"), mandatoryPlugins, pillStyle);

        ImGui.TableNextColumn();
        DrawPluginInfoColumn("optional", "Optional", FontAwesomeIcon.PuzzlePiece, UIColors.Get("LightlessBlue"), optionalPlugins, pillStyle);
        ImGui.EndTable();
    }

    private void DrawPluginInfoColumn(string id, string title, FontAwesomeIcon icon, Vector4 accentColor, SettingsPluginStatus[] plugins, StatusPillStyle pillStyle)
    {
        var availableCount = plugins.Count(item => item.Available);
        DrawInfoMetric(icon, $"{title} {availableCount}/{plugins.Length}", accentColor);
        ImGui.Dummy(new Vector2(0f, 6f * ImGuiHelpers.GlobalScale));
        DrawPluginStatusRows(id, plugins, pillStyle);
    }

    private void DrawPluginStatusRows(string groupId, IReadOnlyList<SettingsPluginStatus> plugins, StatusPillStyle pillStyle)
    {
        for (var i = 0; i < plugins.Count; i++)
        {
            var plugin = plugins[i];
            StatusPill.Draw(
                $"{groupId}-{plugin.Label}-pill",
                plugin.Label,
                plugin.Available ? UIColors.Get("LightlessGreen") : UIColors.Get("DimRed"),
                plugin.Tooltip,
                active: plugin.Available,
                styleOverride: pillStyle);

            if (i < plugins.Count - 1)
            {
                ImGui.Dummy(new Vector2(0f, 4f * ImGuiHelpers.GlobalScale));
            }
        }
    }

    private static void DrawCommunityLink(
        string id,
        string label,
        string tooltip,
        string url,
        FontAwesomeIcon icon,
        Vector4 accentColor,
        StatusPillStyle pillStyle)
    {
        if (StatusPill.Draw(
                id,
                label,
                accentColor,
                tooltip,
                icon,
                interactive: true,
                styleOverride: pillStyle))
        {
            Util.OpenLink(url);
        }

        ImGui.Dummy(new Vector2(0f, 4f * ImGuiHelpers.GlobalScale));
    }

    private void DrawInfoMetric(FontAwesomeIcon icon, string text, Vector4 color)
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, color))
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(icon.ToIconString());
        }

        ImGui.SameLine(0f, 8f * ImGuiHelpers.GlobalScale);
        ImGui.TextColored(color, text);
    }

    private void DrawInfoSectionTitle(string title, FontAwesomeIcon icon, Vector4 accentColor)
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, accentColor))
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(icon.ToIconString());
        }

        ImGui.SameLine(0f, 8f * ImGuiHelpers.GlobalScale);
        ImGui.TextColored(ImGuiColors.DalamudWhite with { W = 0.97f }, title);
        ImGui.Dummy(new Vector2(0f, 6f * ImGuiHelpers.GlobalScale));
    }

    private void DrawInfoLead(string text, Vector4 color, float scaleMultiplier)
    {
        var font = ImGui.GetFont();
        var scale = ImGuiHelpers.GlobalScale;
        var fontSize = font.FontSize * scaleMultiplier * scale;
        var min = ImGui.GetCursorScreenPos();
        ImGui.GetWindowDrawList().AddText(font, fontSize, min, ImGui.GetColorU32(color), text);
        ImGui.Dummy(new Vector2(0f, fontSize + (7f * scale)));
    }

    private void DrawInfoLine(string text, Vector4 color, FontAwesomeIcon icon, string? tooltip = null)
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, color))
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(icon.ToIconString());
        }

        if (!string.IsNullOrEmpty(tooltip) && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem))
        {
            UiSharedService.DrawLightlessTooltipText(tooltip);
        }

        ImGui.SameLine(0f, 8f * ImGuiHelpers.GlobalScale);
        ImGui.TextWrapped(text);
    }

    private static void DrawInfoSectionDivider(Vector4 color)
    {
        var drawList = ImGui.GetWindowDrawList();
        var min = ImGui.GetCursorScreenPos();
        var width = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        drawList.AddLine(min, new Vector2(min.X + width, min.Y), ImGui.GetColorU32(color), 1f * ImGuiHelpers.GlobalScale);
        ImGui.Dummy(new Vector2(0f, 1f * ImGuiHelpers.GlobalScale));
    }

    private static void DrawInfoSectionBreak(float spacing, Vector4 color)
    {
        ImGui.Dummy(new Vector2(0f, spacing * 1.05f));
        DrawInfoSectionDivider(color);
        ImGui.Dummy(new Vector2(0f, spacing * 0.7f));
    }

    private void DrawSideColumnPattern(ImDrawListPtr drawList, Vector2 min, Vector2 size, Vector4 dotColor, DotBackdropRenderer? renderer = null)
    {
        (renderer ?? _sidebarDotBackdropRenderer).DrawCached(
            drawList,
            min,
            size,
            new DotBackdropStyle(dotColor)
            {
                Inset = 2f,
                Spacing = 7f,
                Radius = 0.82f,
            },
            _textureProvider);
    }

    private static void DrawSettingsColumnSeparators(Vector2 layoutMin, float layoutHeight, float sidebarWidth, float mainWidth, float spacing)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var drawList = ImGui.GetWindowDrawList();
        var color = UIColors.Get("LightlessPurple").WithAlpha(0.24f);
        var top = layoutMin.Y + (8f * scale);
        var bottom = layoutMin.Y + layoutHeight - (8f * scale);
        var firstX = layoutMin.X + sidebarWidth + (spacing * 0.5f);
        var secondX = layoutMin.X + sidebarWidth + spacing + mainWidth + (spacing * 0.5f);

        drawList.AddLine(new Vector2(firstX, top), new Vector2(firstX, bottom), ImGui.GetColorU32(color), 1f * scale);
        drawList.AddLine(new Vector2(secondX, top), new Vector2(secondX, bottom), ImGui.GetColorU32(color), 1f * scale);
    }

    private SettingsPluginStatus[] BuildMandatoryPluginStatuses()
        =>
        [
            new("Penumbra", _ipcManager.Penumbra.APIAvailable, BuildPluginTooltip("Penumbra", _ipcManager.Penumbra.APIAvailable, _ipcManager.Penumbra.State.ToString())),
            new("Glamourer", _ipcManager.Glamourer.APIAvailable, BuildPluginTooltip("Glamourer", _ipcManager.Glamourer.APIAvailable, _ipcManager.Glamourer.State.ToString())),
        ];

    private SettingsPluginStatus[] BuildOptionalPluginStatuses()
    {
        var intoner = _ipcManager.FindService("Intoner");
        return
        [
            new("SimpleHeels", _ipcManager.Heels.APIAvailable, BuildPluginTooltip("SimpleHeels", _ipcManager.Heels.APIAvailable, _ipcManager.Heels.State.ToString())),
            new("Customize+", _ipcManager.CustomizePlus.APIAvailable, BuildPluginTooltip("Customize+", _ipcManager.CustomizePlus.APIAvailable, _ipcManager.CustomizePlus.State.ToString())),
            new("Honorific", _ipcManager.Honorific.APIAvailable, BuildPluginTooltip("Honorific", _ipcManager.Honorific.APIAvailable, _ipcManager.Honorific.State.ToString())),
            new("Moodles", _ipcManager.Moodles.APIAvailable, BuildPluginTooltip("Moodles", _ipcManager.Moodles.APIAvailable, _ipcManager.Moodles.State.ToString())),
            new("PetNicknames", _ipcManager.PetNames.APIAvailable, BuildPluginTooltip("PetNicknames", _ipcManager.PetNames.APIAvailable, _ipcManager.PetNames.State.ToString())),
            new("Pulsar", _ipcManager.Pulsar.APIAvailable, BuildPluginTooltip("Pulsar", _ipcManager.Pulsar.APIAvailable, _ipcManager.Pulsar.State.ToString())),
            new("Brio", _ipcManager.Brio.APIAvailable, BuildPluginTooltip("Brio", _ipcManager.Brio.APIAvailable, _ipcManager.Brio.State.ToString())),
            new("Intoner", intoner?.APIAvailable == true, BuildPluginTooltip("Intoner", intoner?.APIAvailable == true, intoner?.State.ToString() ?? "Not registered")),
        ];
    }

    private static string BuildPluginTooltip(string pluginName, bool isAvailable, string ipcState)
    {
        var availability = isAvailable ? "available and up to date." : "unavailable or not up to date.";
        return $"{pluginName} is {availability}{Environment.NewLine}IPC State: {ipcState}";
    }

    private void DrawSettingsNavigationSidebar(float width, float height)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var contentInset = new Vector2(18f, 14f) * scale;
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12f, 12f) * scale);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.Border, Vector4.Zero);

        try
        {
            DrawPatternedInsetColumn(
                "SettingsSelectionSidebar",
                "SettingsSelectionSidebarContent",
                new Vector2(width, height),
                contentInset,
                UIColors.Get("LightlessPurple").WithAlpha(0.20f),
                DrawSidebarSelectionList);
        }
        finally
        {
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar(3);
        }
    }

    /// <summary>
    /// Draws backdraw for the sidebar selection list
    /// </summary>
    private void DrawSidebarSelectionList()
    {
        var nodes = BuildSelectionListNodes();
        var style = new SelectionListStyle(
            new Vector4(0.68f, 0.68f, 0.72f, 0.92f),
            ImGuiColors.DalamudWhite with { W = 0.98f },
            ImGuiColors.DalamudWhite with { W = 0.92f },
            new Vector4(0.72f, 0.72f, 0.76f, 0.92f),
            UIColors.Get("LightlessPurpleActive"),
            UIColors.Get("LightlessPurple").WithAlpha(0.28f),
            UIColors.Get("LightlessPurple").WithAlpha(0.08f));

        if (!_configService.Current.ShowSettingsSidebarPanel)
        {
            HandleSelectionListResult(SelectionList.Draw("settings-selection-list", nodes, style));
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var rounding = 7f * scale;
        var verticalPadding = 8f * scale;
        var leftPadding = 8f * scale;
        var drawList = ImGui.GetWindowDrawList();
        var panelMin = ImGui.GetCursorScreenPos();
        var panelWidth = MathF.Max(1f, ImGui.GetContentRegionAvail().X);

        drawList.ChannelsSplit(2);
        drawList.ChannelsSetCurrent(1);

        SelectionListResult result;
        using (ImRaii.Group())
        {
            ImGui.Dummy(new Vector2(0f, verticalPadding));
            ImGui.Indent(leftPadding);
            result = SelectionList.Draw("settings-selection-list", nodes, style);
            ImGui.Unindent(leftPadding);
            ImGui.Dummy(new Vector2(0f, verticalPadding * 0.5f));
        }

        var panelMax = new Vector2(panelMin.X + panelWidth, ImGui.GetItemRectMax().Y);

        drawList.ChannelsSetCurrent(0);
        drawList.AddRectFilled(panelMin, panelMax, ImGui.GetColorU32(SettingsSidebarPanelColor), rounding);
        drawList.AddRect(
            panelMin,
            panelMax,
            ImGui.GetColorU32(UIColors.Get("LightlessPurple").WithAlpha(0.28f)),
            rounding,
            ImDrawFlags.None,
            1f * scale);
        drawList.ChannelsMerge();

        HandleSelectionListResult(result);
    }

    private void DrawPatternedInsetColumn(
        string outerId,
        string innerId,
        Vector2 size,
        Vector2 contentInset,
        Vector4 dotColor,
        Action drawContent,
        DotBackdropRenderer? renderer = null)
    {
        using var outer = ImRaii.Child(outerId, size, false);
        if (!outer)
        {
            return;
        }

        DrawSideColumnPattern(
            ImGui.GetWindowDrawList(),
            ImGui.GetWindowPos(),
            ImGui.GetWindowSize(),
            dotColor,
            renderer);

        var innerSize = new Vector2(
            MathF.Max(1f, ImGui.GetWindowSize().X - (contentInset.X * 2f)),
            MathF.Max(1f, ImGui.GetWindowSize().Y - (contentInset.Y * 2f)));
        ImGui.SetCursorPos(contentInset);

        using var inner = ImRaii.Child(innerId, innerSize, false, ImGuiWindowFlags.NoBackground);
        if (inner)
        {
            drawContent();
        }
    }

    private static readonly HashSet<string> NotificationOnlySections = new(StringComparer.Ordinal)
    {
        "Basic Settings",
        "Appearance & Animation",
        "Duration Settings",
        "Sound Settings",
        "Online Status Notifications",
        "Pair Request Notifications",
        "Performance Notifications",
        "System Notifications",
    };

    private SelectionListNode[] BuildSelectionListNodes()
    {
        var useLightlessNotifications = _configService.Current.UseLightlessNotifications;
        var nodes = new SelectionListNode[SettingsNavigationTabs.Length];
        for (var i = 0; i < SettingsNavigationTabs.Length; i++)
        {
            var tab = SettingsNavigationTabs[i];

            var sections = tab.Tab == MainSettingsTab.Notifications && !useLightlessNotifications
                ? tab.Sections.Where(s => !NotificationOnlySections.Contains(s.Key)).ToArray()
                : tab.Sections;

            var childItems = new SelectionListChild[sections.Length];
            for (var j = 0; j < sections.Length; j++)
            {
                var section = sections[j];
                childItems[j] = new SelectionListChild(section.Key, section.Label,
                    tab.Tab == _selectedMainTab && string.Equals(_selectedNavigationSection, section.Key, StringComparison.Ordinal));
            }

            nodes[i] = new SelectionListNode(
                tab.Label,
                tab.Label,
                tab.Icon,
                tab.Tab == _selectedMainTab,
                tab.Tab == _selectedMainTab,
                tab.AccentColor,
                childItems);
        }

        return nodes;
    }

    private void HandleSelectionListResult(SelectionListResult result)
    {
        if (!string.IsNullOrEmpty(result.NodeId))
        {
            var tab = GetNavigationTab(result.NodeId);
            _selectedMainTab = tab.Tab;
            _selectedNavigationSection = null;
        }

        if (!string.IsNullOrEmpty(result.ChildId))
        {
            foreach (var tab in SettingsNavigationTabs)
            {
                foreach (var section in tab.Sections)
                {
                    if (string.Equals(section.Key, result.ChildId, StringComparison.Ordinal))
                    {
                        _selectedMainTab = tab.Tab;
                        _selectedNavigationSection = section.Key;
                        NavigateToSettingsSection(tab.Tab, section.Key);
                        return;
                    }
                }
            }
        }
    }

    private static SettingsNavigationTab GetNavigationTab(string label)
    {
        foreach (var tab in SettingsNavigationTabs)
        {
            if (string.Equals(tab.Label, label, StringComparison.Ordinal))
            {
                return tab;
            }
        }

        return SettingsNavigationTabs[0];
    }

    private void NavigateToSettingsSection(MainSettingsTab tab, string sectionKey)
    {
        switch (tab)
        {
            case MainSettingsTab.General:
                _generalTab.FocusSection(sectionKey);
                break;
            case MainSettingsTab.Performance:
                _performanceTab.FocusSection(sectionKey);
                break;
            case MainSettingsTab.Storage:
                _storageTab.FocusSection(sectionKey);
                break;
            case MainSettingsTab.Transfers:
                _transfersTab.FocusSection(sectionKey);
                break;
            case MainSettingsTab.ServiceSettings:
                _serviceTab.FocusSection(sectionKey);
                break;
            case MainSettingsTab.Notifications:
                _notificationsTab.FocusSection(sectionKey);
                break;
            case MainSettingsTab.Diagnostics:
                _diagnosticsTab.FocusSection(sectionKey);
                break;
            case MainSettingsTab.Debug:
                _debugTab.FocusSection(sectionKey);
                break;
        }
    }

    private void DrawSelectedSettingsTab()
    {
        switch (_selectedMainTab)
        {
            case MainSettingsTab.General:
                _generalTab.Draw(ref _lastTab, _selectedNavigationSection);
                break;
            case MainSettingsTab.Performance:
                _performanceTab.Draw(ref _lastTab, _selectedNavigationSection);
                break;
            case MainSettingsTab.Storage:
                _storageTab.Draw(ref _lastTab, _selectedNavigationSection);
                break;
            case MainSettingsTab.Transfers:
                _transfersTab.Draw(ref _lastTab, _selectedNavigationSection);
                break;
            case MainSettingsTab.ServiceSettings:
                _serviceTab.Draw(ref _lastTab, _selectedNavigationSection);
                break;
            case MainSettingsTab.Notifications:
                _notificationsTab.Draw(ref _lastTab, _selectedNavigationSection);
                break;
            case MainSettingsTab.Diagnostics:
                _diagnosticsTab.Draw(ref _lastTab, _selectedNavigationSection);
                break;
            case MainSettingsTab.Debug:
                _debugTab.Draw(ref _lastTab, _selectedNavigationSection);
                break;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            base.Dispose(disposing);
            return;
        }

        try
        {
            _workTracker.Dispose();
        }
        finally
        {
            _storageTab.Dispose();
            _transfersTab.OnClose();
            _diagnosticsTab.Dispose();
            _sidebarDotBackdropRenderer.Dispose();
            _infoColumnDotBackdropRenderer.Dispose();
            _settingsMainDotBackdropRenderer.Dispose();
            base.Dispose(disposing);
        }
    }

    private void UiSharedService_GposeEnd()
    {
        IsOpen = _wasOpen;
    }

    private void UiSharedService_GposeStart()
    {
        _wasOpen = IsOpen;
        IsOpen = false;
    }
}