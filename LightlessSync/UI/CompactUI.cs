using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Intoner;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.OAuth;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.CommunityBoard;
using LightlessSync.UI.Components;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.UI.Handlers;
using LightlessSync.UI.Optimization;
using LightlessSync.UI.Optimization.Rows;
using LightlessSync.UI.PairList;
using LightlessSync.UI.Services;
using LightlessSync.UI.Style;
using LightlessSync.UI.Tooltips;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using System.Reflection;

namespace LightlessSync.UI;

internal partial class CompactUi : WindowMediatorSubscriberBase
{
    #region Constants

    private const float CompactUiWidth = 430f;
    private const float InitialFooterHeightEstimate = 82f;
    private const float CompactSidebarRailRounding = 4f;
    private const float CompactSidebarRailBorderThickness = 8f;
    private const float CompactSidebarRailBackgroundAlpha = 0.14f;
    private const float CompactSidebarRailBorderAlpha = 0.18f;
    private const float CompactSidebarRailHighlightAlpha = 0.10f;
    private const int CompactSidebarDotColumns = 5;
    private const float CompactSidebarDotRadius = 0.8f;
    private const float CompactSidebarDotInset = 6f;
    private const float CompactSidebarDotAlpha = 0.16f;
    private const float CompactSidebarToggleHeight = 16f;
    private const float CompactSidebarToggleBottomPadding = 6f;
    private const float CompactSidebarToggleHorizontalInset = 4f;
    private const float CompactSidebarToggleRounding = 6f;
    private const float ConnectButtonHighlightThickness = 14f;
    private const float CompactWarningBannerSpacing = 0f;
    private const float LightfinderOverlayRounding = 6f;
    private const float LightfinderOverlayBorderAlpha = 0.72f;

    #endregion


    private enum CompactMainSection
    {
        Pairs,
        Chat,
        Lightfinder,
    }

    private enum CreateFolderType
    {
        Pair,
        Syncshell,
    }

    private static readonly string[] CreateFolderTypeLabels = ["Pair folder", "Syncshell folder"];

    #region Services

    private readonly ApiController _apiController;
    private readonly CharacterAnalyzer _characterAnalyzer;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly PairUiEntryFactory _pairUiEntryFactory;
    private readonly PairLocationIndicatorRenderer _pairLocationIndicator;
    private readonly PairListFlyoutMenuRenderer _pairListMenus;
    private readonly FileUploadManager _fileTransferManager;
    private readonly IpcManager _ipcManager;
    private readonly LightFinderService _broadcastService;
    private readonly LightFinderPlayerService _lightFinderPlayerService;
    private readonly LightFinderSyncshellService _lightFinderSyncshellService;
    private readonly LightFinderPlayerRowRenderer _lightFinderPlayerRowRenderer;
    private readonly LightFinderSyncshellRowRenderer _lightFinderSyncshellRowRenderer;
    private readonly ChatConfigService _chatConfigService;
    private readonly LightlessConfigService _configService;
    private readonly LightlessMediator _lightlessMediator;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfig;
    private readonly PairUiService _pairUiService;
    private readonly ServerConfigurationManager _serverManager;
    private readonly TagHandler _tagHandler;
    private readonly ITextureProvider _textureProvider;
    private readonly IdDisplayHandler _idDisplayHandler;
    private readonly UiSharedService _uiSharedService;
    private readonly ZoneChatUi _zoneChatUi;
    private readonly LightFinderPanel _lightFinderPanel;
    private readonly LightFinderPopoutUi _lightFinderPopoutUi;
    private readonly OAuth2StatusPanel _oauthPanel;
    private readonly OAuth2StateService _oauthState;
    private readonly IntonerLayoutUiService _intonerLayouts;

    #endregion

    #region UI Components

    private readonly AnimatedHeader _animatedHeader = new();
    private readonly DotBackdropRenderer _sidebarDotRenderer = new();
    private readonly RenamePairTagUi _renamePairTagUi;
    private readonly RenameSyncshellTagUi _renameSyncshellTagUi;
    private readonly SelectPairForTagUi _selectPairsForGroupUi;
    private readonly SelectSyncshellForTagUi _selectSyncshellForTagUi;
    private readonly SelectTagForPairUi _selectTagForPairUi;
    private readonly SelectTagForSyncshellUi _selectTagForSyncshellUi;
    private readonly SeluneBrush _mainColumnBrush = new();
    private readonly SeluneBrush _seluneBrush = new();
    private readonly SeluneBrush _sidebarButtonBrush = new();
    private readonly TopTabMenu _tabMenu;
    private readonly OptimizationSummaryCard _optimizationSummaryCard;
    private readonly Banner _freyjaBanner;

    #endregion

    #region State

    private readonly DownloadUiState _downloadUiState;
    private CompactPairList _pairList = CompactPairList.Empty;
    private readonly PairUiEntryCache _pairUiEntries = new();
    private readonly PairListRefreshState _pairListRefresh = new();
    private Pair? _focusedPair;
    private Pair? _lastAddedUser;
    private string _lastAddedUserComment = string.Empty;
    private Vector2 _lastPosition = Vector2.One;
    private Vector2 _lastSize = Vector2.One;
    private Vector2 _lightfinderOverlayMin;
    private Vector2 _lightfinderOverlayMax;
    private ImDrawListPtr? _lightfinderOverlayDrawList;
    private ImDrawListPtr? _lightfinderSidebarButtonDrawList;
    private int _pendingFocusFrame = -1;
    private Pair? _pendingFocusPair;
    private bool _showModalForUserAddition;
    private float _footerPartHeight;
    private bool _hasFooterPartHeight;
    private CompactMainSection _mainSection;
    private bool _wasOpen;
    private float _windowContentWidth;
    private string _newFolderName = string.Empty;
    private CreateFolderType _createFolderType;
    private readonly UiFormattedTextCache _formattedTextCache = new();
    private int _cachedOnlineUsers = -1;
    private string _cachedOnlineUsersText = "0";

    #endregion

    #region Constructor

    public CompactUi(
        ILogger<CompactUi> logger,
        UiSharedService uiShared,
        BlacklistService blacklistService,
        LightlessConfigService configService,
        ApiController apiController,
        PairUiService pairUiService,
        ServerConfigurationManager serverManager,
        LightlessMediator mediator,
        FileUploadManager fileTransferManager,
        DownloadUiState downloadUiState,
        TagHandler tagHandler,
        PairUiEntryFactory pairUiEntryFactory,
        PairLocationIndicatorRenderer pairLocationIndicator,
        PairListFlyoutMenuRenderer pairListMenus,
        IdDisplayHandler idDisplayHandler,
        SelectTagForPairUi selectTagForPairUi,
        SelectPairForTagUi selectPairForTagUi,
        RenamePairTagUi renameTagUi,
        SelectTagForSyncshellUi selectTagForSyncshellUi,
        SelectSyncshellForTagUi selectSyncshellForTagUi,
        RenameSyncshellTagUi renameSyncshellTagUi,
        PerformanceCollectorService performanceCollectorService,
        IpcManager ipcManager,
        LightFinderService broadcastService,
        CharacterAnalyzer characterAnalyzer,
        PlayerPerformanceConfigService playerPerformanceConfig,
        PairRequestService pairRequestService,
        DalamudUtilService dalamudUtilService,
        NotificationService lightlessNotificationService,
        LightFinderScannerService lightFinderScannerService,
        ChatConfigService chatConfigService,
        ZoneChatUi zoneChatUi,
        LightFinderPanel lightFinderPanel,
        LightFinderPopoutUi lightFinderPopoutUi,
        LightFinderPlayerService lightFinderPlayerService,
        LightFinderSyncshellService lightFinderSyncshellService,
        LightFinderPlayerRowRenderer lightFinderPlayerRowRenderer,
        LightFinderSyncshellRowRenderer lightFinderSyncshellRowRenderer,
        CommunityBoardPromotionUi communityBoardPromotion,
        TextureProcessingQueue textureProcessingQueue,
        ModelProcessingQueue modelProcessingQueue,
        ITextureProvider textureProvider,
        OAuth2StatusPanel oauthPanel,
        OAuth2StateService oauthState,
        IntonerLayoutUiService intonerLayouts)
        : base(logger, mediator, "###LightlessSyncMainUI", performanceCollectorService)
    {
        _uiSharedService = uiShared;
        _textureProvider = textureProvider;
        _chatConfigService = chatConfigService;
        _configService = configService;
        _apiController = apiController;
        _intonerLayouts = intonerLayouts;
        _pairUiService = pairUiService;
        _serverManager = serverManager;
        _fileTransferManager = fileTransferManager;
        _downloadUiState = downloadUiState;
        _tagHandler = tagHandler;
        _pairUiEntryFactory = pairUiEntryFactory;
        _pairLocationIndicator = pairLocationIndicator;
        _pairListMenus = pairListMenus;
        _idDisplayHandler = idDisplayHandler;
        _selectTagForPairUi = selectTagForPairUi;
        _selectTagForSyncshellUi = selectTagForSyncshellUi;
        _selectSyncshellForTagUi = selectSyncshellForTagUi;
        _renameSyncshellTagUi = renameSyncshellTagUi;
        _selectPairsForGroupUi = selectPairForTagUi;
        _renamePairTagUi = renameTagUi;
        _ipcManager = ipcManager;
        _broadcastService = broadcastService;
        _dalamudUtilService = dalamudUtilService;
        _zoneChatUi = zoneChatUi;
        _lightFinderPanel = lightFinderPanel;
        _lightFinderPopoutUi = lightFinderPopoutUi;
        _lightFinderPlayerService = lightFinderPlayerService;
        _lightFinderSyncshellService = lightFinderSyncshellService;
        _lightFinderPlayerRowRenderer = lightFinderPlayerRowRenderer;
        _lightFinderSyncshellRowRenderer = lightFinderSyncshellRowRenderer;
        _oauthPanel = oauthPanel;
        _oauthState = oauthState;
        _tabMenu = new TopTabMenu(
            Mediator,
            _apiController,
            _uiSharedService,
            pairRequestService,
            broadcastService,
            lightFinderScannerService,
            chatConfigService,
            configService,
            textureProvider,
            communityBoardPromotion,
            ToggleCompactChat,
            IsCompactChatOpen,
            ToggleCompactLightfinder,
            IsCompactLightfinderOpen,
            IsLightfinderPoppedOut,
            () => _ipcManager.IsIntonerInstalled,
            GetCompactSidebarPosition);
        SubscribeUi<PairFocusCharacterMessage>(msg => RegisterFocusCharacter(msg.Pair));

        WindowBuilder.For(this)
            .AllowPinning(true)
            .AllowClickthrough(false)
            .SetSizeConstraints(new Vector2(CompactUiWidth, 480), new Vector2(CompactUiWidth, 2000))
            .AddFlags(ImGuiWindowFlags.NoDocking)
            .AddTitleBarButton(FontAwesomeIcon.Cog, "Open Lightless Settings", () => Mediator.Publish(new UiToggleMessage(typeof(SettingsUi))))
            .AddTitleBarButton(FontAwesomeIcon.Book, "Open Lightless Event Viewer", () => Mediator.Publish(new UiToggleMessage(typeof(EventViewerUI))))
            .Apply();

        InvalidatePairList(immediate: true);

        _animatedHeader.Height = 120f;

#if DEBUG
        string dev = "Dev Build";
        WindowName = $"Lightless {dev} ({GetTitlebarBuildVersion()})###LightlessSyncMainUI";
        Toggle();
#else
        WindowName = $"Lightless {Assembly.GetExecutingAssembly().GetName().Version}###LightlessSyncMainUI";
#endif
        SubscribeUi<SwitchToMainUiMessage>((_) => IsOpen = true);
        SubscribeUi<SwitchToIntroUiMessage>((_) => IsOpen = false);
        SubscribeUi<CutsceneStartMessage>((_) => UiSharedService_GposeStart());
        SubscribeUi<CutsceneEndMessage>((_) => UiSharedService_GposeEnd());
        SubscribeUi<OpenCompactChatPanelMessage>(_ =>
        {
            if (!_chatConfigService.Current.UseCompactUiChat)
            {
                return;
            }

            IsOpen = true;
            _mainSection = CompactMainSection.Chat;
            _zoneChatUi.IsOpen = false;
        });
        SubscribeUi<OpenCompactLightfinderPanelMessage>(_ =>
        {
            if (_configService.Current.LightfinderPoppedOut)
            {
                OpenLightfinderPopout();
                return;
            }

            IsOpen = true;
            _mainSection = CompactMainSection.Lightfinder;
            _zoneChatUi.IsOpen = false;
            _lightFinderPanel.Open();
        });
        Mediator.Subscribe<RefreshUiMessage>(this, message => InvalidatePairEntries(message.PairUid, immediate: message.PairUid is null));
        Mediator.Subscribe<PairListFolderStyleChangedMessage>(this, _ => InvalidatePairList(immediate: true));
        Mediator.Subscribe<PairDataChangedMessage>(this, _ => InvalidatePairEntries());
        Mediator.Subscribe<IntonerLayoutStateChangedMessage>(this, _ => InvalidatePairEntries());
        Mediator.Subscribe<PairPerformanceMetricsChangedMessage>(this, _ =>
        {
            if (PairSortUi.UsesPerformanceMetrics(_configService.Current.VisiblePairSortMode))
                InvalidatePairList();
        });
        Mediator.Subscribe<LocationShareStateChangedMessage>(this, _ => InvalidatePairEntries());
        Mediator.Subscribe<SoundActivityChangedMessage>(this, _ => InvalidatePairListForSoundActivity());
        Mediator.Subscribe<ConnectedMessage>(this, _ => InvalidatePairEntries(immediate: true));
        Mediator.Subscribe<LightfinderNearbyPlayersChangedMessage>(this, _ =>
            InvalidateLightfinderPairList(_configService.Current.ShowLightfinderPlayersInPairList));
        Mediator.Subscribe<LightfinderNearbySyncshellsChangedMessage>(this, _ =>
            InvalidateLightfinderPairList(_configService.Current.ShowLightfinderSyncshellsInPairList));

        _characterAnalyzer = characterAnalyzer;
        _playerPerformanceConfig = playerPerformanceConfig;
        _lightlessMediator = mediator;
        _optimizationSummaryCard = new OptimizationSummaryCard(
            _uiSharedService,
            _pairUiService,
            _playerPerformanceConfig,
            _fileTransferManager,
            _lightlessMediator,
            textureProcessingQueue,
            modelProcessingQueue);
        _freyjaBanner = new Banner(_uiSharedService);
    }

    #endregion

    #region Lifecycle

    public override void OnClose()
    {
        _idDisplayHandler.CancelQuickProfileHover();
        ForceReleaseFocus();
        _animatedHeader.ClearParticles();
        base.OnClose();
    }

    protected override void DrawInternal()
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.MainUIDraw);
        _idDisplayHandler.BeginQuickProfileHoverFrame();

        var drawList = ImGui.GetWindowDrawList();

        _windowContentWidth = UiSharedService.GetWindowContentRegionWidth();
        var style = ImGui.GetStyle();
        var deltaTime = ImGui.GetIO().DeltaTime;
        var gradientInset = 4f * ImGuiHelpers.GlobalScale;

        try
        {
            if (_apiController.ServerState is ServerState.Connected)
            {
                var pairSnapshot = _pairUiService.GetSnapshot();

                _animatedHeader.EnableParticles = _configService.Current.EnableParticleEffects;
                _animatedHeader.EnableBottomGradient = true;
                _animatedHeader.GradientOpacity = Math.Clamp(_configService.Current.MainWindowHeaderGradientOpacity, 0f, 1f);
                _animatedHeader.GradientHeight = 250f;

                var startCursorY = ImGui.GetCursorPosY();
                _animatedHeader.DrawCached(_windowContentWidth, _textureProvider, (_, _) => { });
                ImGui.SetCursorPosY(startCursorY);

                if (!_chatConfigService.Current.UseCompactUiChat)
                {
                    if (_mainSection == CompactMainSection.Chat)
                    {
                        _mainSection = CompactMainSection.Pairs;
                    }
                }

                if (IsLightfinderPoppedOut() && _mainSection == CompactMainSection.Lightfinder)
                {
                    _mainSection = CompactMainSection.Pairs;
                }

                Vector2 sidebarRailWindowPos;
                Vector2 sidebarRailWindowSize;
                _lightfinderOverlayMin = Vector2.Zero;
                _lightfinderOverlayMax = Vector2.Zero;
                _lightfinderOverlayDrawList = null;
                _lightfinderSidebarButtonDrawList = null;
                var bodyHeight = MathF.Max(1f, ImGui.GetContentRegionAvail().Y);
                var availableBodyWidth = UiSharedService.GetWindowContentRegionWidth();
                var sidebarWidth = _tabMenu.GetSidebarWidth();
                var sidebarGap = style.ItemSpacing.X;
                var mainColumnWidth = MathF.Max(1f, availableBodyWidth - sidebarWidth - sidebarGap);

                if (IsCompactSidebarOnRight())
                {
                    DrawCompactMainColumn(drawList, mainColumnWidth, bodyHeight, gradientInset, deltaTime);

                    ImGui.SameLine(0f, sidebarGap);
                    DrawCompactSidebarColumn(pairSnapshot, drawList, sidebarWidth, bodyHeight, deltaTime, out sidebarRailWindowPos, out sidebarRailWindowSize);
                }
                else
                {
                    DrawCompactSidebarColumn(pairSnapshot, drawList, sidebarWidth, bodyHeight, deltaTime, out sidebarRailWindowPos, out sidebarRailWindowSize);

                    ImGui.SameLine(0f, sidebarGap);
                    DrawCompactMainColumn(drawList, mainColumnWidth, bodyHeight, gradientInset, deltaTime);
                }

                DrawSidebarRailHighlight(drawList, sidebarRailWindowPos, sidebarRailWindowSize);
                DrawLightfinderOverlayChrome();
                using (ImRaii.PushId("group-pair-popup")) _selectPairsForGroupUi.Draw(pairSnapshot.DirectPairs);
                using (ImRaii.PushId("group-syncshell-popup")) _selectSyncshellForTagUi.Draw(pairSnapshot.Groups);
                using (ImRaii.PushId("group-pair-edit")) _renamePairTagUi.Draw();
                using (ImRaii.PushId("group-syncshell-edit")) _renameSyncshellTagUi.Draw();
                using (ImRaii.PushId("grouping-pair-popup")) _selectTagForPairUi.Draw();
                using (ImRaii.PushId("grouping-syncshell-popup")) _selectTagForSyncshellUi.Draw();
            }
            else
            {
                using var selune = Selune.Begin(_seluneBrush, drawList, ImGui.GetWindowPos(), ImGui.GetWindowSize());
                using (ImRaii.PushId("disconnected-state")) DrawCompactDisconnectedStateScreen();
                selune.DrawHighlightOnly(deltaTime);
            }
        }
        finally
        {
            _idDisplayHandler.EndQuickProfileHoverFrame();
        }

        _lightFinderSyncshellRowRenderer.ProcessJoinRequest();
        ProcessFocusTracker();

        var lastAddedPair = _pairUiService.GetLastAddedPair();
        if (_configService.Current.OpenPopupOnAdd && lastAddedPair is not null)
        {
            _lastAddedUser = lastAddedPair;
            _pairUiService.ClearLastAddedPair();
            ImGui.OpenPopup("Set Notes for New User");
            _showModalForUserAddition = true;
            _lastAddedUserComment = _serverManager.GetNoteForUid(lastAddedPair.UserData.UID) ?? string.Empty;
        }

        if (ImGui.BeginPopupModal("Set Notes for New User", ref _showModalForUserAddition, UiSharedService.PopupWindowFlags))
        {
            if (_lastAddedUser == null)
            {
                _showModalForUserAddition = false;
            }
            else
            {
                UiSharedService.TextWrapped($"You have successfully added {_lastAddedUser.UserData.AliasOrUID}. Set a local note for the user in the field below:");
                ImGui.InputTextWithHint("##noteforuser", $"Note for {_lastAddedUser.UserData.AliasOrUID}", ref _lastAddedUserComment, 100);
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Save Note"))
                {
                    // Saving an empty box must not wipe a name that was filled in while the popup was open.
                    if (!string.IsNullOrWhiteSpace(_lastAddedUserComment))
                        _serverManager.SetNoteForUid(_lastAddedUser.UserData.UID, _lastAddedUserComment);
                    _lastAddedUser = null;
                    _lastAddedUserComment = string.Empty;
                    _showModalForUserAddition = false;
                }
            }
            UiSharedService.SetScaledWindowSize(275);
            ImGui.EndPopup();
        }

        var pos = ImGui.GetWindowPos();
        var size = ImGui.GetWindowSize();
        if (_lastSize != size || _lastPosition != pos)
        {
            _lastSize = size;
            _lastPosition = pos;
            Mediator.Publish(new CompactUiBoundsChangedMessage(_lastSize, _lastPosition));
        }
    }

    private void InvalidatePairList(bool immediate = false)
        => _pairListRefresh.Invalidate(DateTime.UtcNow, immediate);

    private void InvalidatePairEntries(string? uid = null, bool immediate = false)
    {
        _pairUiEntries.Invalidate(uid);
        InvalidatePairList(immediate);
    }

    private void InvalidatePairListForSoundActivity()
    {
        var config = _configService.Current;
        if (!config.ShowRecentSoundActivityInPairList)
        {
            return;
        }

        InvalidatePairEntries();
    }

    private void InvalidateLightfinderPairList(bool visible)
    {
        if (visible)
        {
            InvalidatePairList();
        }
    }

    private void RefreshPairListIfNeeded()
    {
        if (!_pairListRefresh.TryBeginRefresh(DateTime.UtcNow, _pairList.Rows.Count > 0, _tabMenu.Filter, out long revision))
        {
            return;
        }

        using var profile = LightlessProfiler.Measure(ProfileZone.MainUiPairListBuild);
        try
        {
            _pairList = BuildPairList(_pairUiService.GetSnapshot());
            _pairListRefresh.CompleteRefresh(revision);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh compact pair list, will retry");
        }
    }

    #endregion

    #region Content Drawing

    protected override void OnLayoutResetRequested()
    {
        if (_configService.Current.HasValidSetup())
            IsOpen = true;
    }

    private CompactUiSidebarPosition GetCompactSidebarPosition()
        => _configService.Current.CompactUiSidebarPosition;

    private bool IsCompactSidebarOnRight()
        => GetCompactSidebarPosition() == CompactUiSidebarPosition.Right;

    private void ToggleCompactSidebarSide()
    {
        _configService.Current.CompactUiSidebarPosition = GetCompactSidebarPosition() == CompactUiSidebarPosition.Right
            ? CompactUiSidebarPosition.Left
            : CompactUiSidebarPosition.Right;
        _configService.Save();
    }

    private void DrawCompactSidebarColumn(
        PairCollectionView pairSnapshot,
        ImDrawListPtr drawList,
        float sidebarWidth,
        float bodyHeight,
        float deltaTime,
        out Vector2 sidebarRailWindowPos,
        out Vector2 sidebarRailWindowSize)
    {
        sidebarRailWindowPos = Vector2.Zero;
        sidebarRailWindowSize = Vector2.Zero;

        using var sidebarColumn = ImRaii.Child("compact-sidebar-column", new Vector2(sidebarWidth, bodyHeight), false);
        if (sidebarColumn)
        {
            DrawSidebarColumnPattern(ImGui.GetWindowDrawList(), ImGui.GetWindowPos(), ImGui.GetWindowSize());

            using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, CompactSidebarRailRounding * ImGuiHelpers.GlobalScale))
            using (ImRaii.PushColor(ImGuiCol.ChildBg, UIColors.Get("ButtonDefault").WithAlpha(CompactSidebarRailBackgroundAlpha)))
            using (ImRaii.PushColor(ImGuiCol.Border, UIColors.Get("LightlessPurple").WithAlpha(CompactSidebarRailBorderAlpha)))
            {
                using var sidebarRail = ImRaii.Child("compact-sidebar-rail", new Vector2(0f, 0f), true);
                if (sidebarRail)
                {
                    using var sidebarButtonSelune = Selune.Begin(_sidebarButtonBrush, drawList, ImGui.GetWindowPos(), ImGui.GetWindowSize());
                    sidebarRailWindowPos = ImGui.GetWindowPos();
                    sidebarRailWindowSize = ImGui.GetWindowSize();

                    var scale = ImGuiHelpers.GlobalScale;
                    var footerReserve = (CompactSidebarToggleHeight + CompactSidebarToggleBottomPadding) * scale;
                    var sidebarContentHeight = MathF.Max(1f, ImGui.GetContentRegionAvail().Y - footerReserve);
                    using (var sidebarButtons = ImRaii.Child("compact-sidebar-buttons-content", new Vector2(0f, sidebarContentHeight), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
                    {
                        if (sidebarButtons)
                        {
                            _lightfinderSidebarButtonDrawList = ImGui.GetWindowDrawList();
                            using (ImRaii.PushId("compact-sidebar-buttons"))
                            {
                                _tabMenu.DrawSidebar(pairSnapshot);
                            }
                        }
                    }

                    var toggleHeight = CompactSidebarToggleHeight * scale;
                    var remainingHeight = ImGui.GetContentRegionAvail().Y;
                    if (remainingHeight > toggleHeight)
                    {
                        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (remainingHeight - toggleHeight));
                    }

                    DrawCompactSidebarSideToggleButton();
                    sidebarButtonSelune.DrawHighlightOnly(deltaTime);
                }
            }
        }
    }

    private void DrawCompactMainColumn(ImDrawListPtr drawList, float mainColumnWidth, float bodyHeight, float gradientInset, float deltaTime)
    {
        using var mainColumn = ImRaii.Child("compact-main-column", new Vector2(mainColumnWidth, bodyHeight), false);
        if (mainColumn)
        {
            using var mainColumnSelune = Selune.Begin(_mainColumnBrush, drawList, ImGui.GetWindowPos(), ImGui.GetWindowSize());
            _windowContentWidth = UiSharedService.GetWindowContentRegionWidth();
            var style = ImGui.GetStyle();

            var drewTopWarnings = DrawCompactTopWarnings();
            if (drewTopWarnings)
            {
                ImGuiHelpers.ScaledDummy(CompactWarningBannerSpacing);
            }

            using (ImRaii.PushId("header"))
            {
                DrawUIDHeader();
            }

            var contentMinY = ImGui.GetWindowPos().Y + ImGui.GetWindowContentRegionMin().Y;
            var gradientTop = MathF.Max(contentMinY, ImGui.GetCursorScreenPos().Y - style.ItemSpacing.Y + gradientInset);

            if (_mainSection == CompactMainSection.Chat)
            {
                ImGui.Dummy(new Vector2(1f, style.ItemSpacing.Y));
                using (ImRaii.PushId("compact-chat-panel")) DrawCompactChatPanel();
                var chatBottom = ImGui.GetCursorScreenPos().Y;
                var gradientBottom = MathF.Max(gradientTop, chatBottom - style.ItemSpacing.Y - gradientInset);
                mainColumnSelune.DrawBackground(gradientTop, gradientBottom, deltaTime);
                _footerPartHeight = 0f;
                _hasFooterPartHeight = true;
            }
            else
            {
                var overlayMin = ImGui.GetCursorScreenPos() + new Vector2(0f, style.ItemSpacing.Y);
                var overlaySize = new Vector2(
                    _windowContentWidth,
                    MathF.Max(1f, ImGui.GetContentRegionAvail().Y - style.ItemSpacing.Y));
                bool lightfinderOverlayOpen = _mainSection == CompactMainSection.Lightfinder;
                bool underlayInteractive = !lightfinderOverlayOpen;

                using (ImRaii.PushStyle(
                        ImGuiStyleVar.DisabledAlpha,
                        1f,
                        lightfinderOverlayOpen))
                using (ImRaii.Disabled(lightfinderOverlayOpen))
                {
                    using (ImRaii.PushId("compact-main-controls"))
                    {
                        _tabMenu.DrawMainControls(_windowContentWidth);
                    }

                    _tabMenu.DrawIncomingPairRequestsSection(_windowContentWidth);
                    RefreshPairListIfNeeded();

                    ImGui.Dummy(new Vector2(1f, style.ItemSpacing.Y));
                    using (ImRaii.PushId("pairlist"))
                    {
                        DrawPairs(underlayInteractive);
                    }

                    var footerTop = ImGui.GetCursorScreenPos().Y;
                    var gradientBottom = MathF.Max(gradientTop, footerTop - style.ItemSpacing.Y - gradientInset);
                    mainColumnSelune.DrawBackground(gradientTop, gradientBottom, deltaTime);
                    float pairlistEnd = ImGui.GetCursorPosY();
                    bool drewFooter;
                    using (ImRaii.PushId("optimization-summary"))
                    {
                        var downloadSummary = GetDownloadSummary();
                        drewFooter = _optimizationSummaryCard.Draw(downloadSummary);
                    }
                    _footerPartHeight = drewFooter ? ImGui.GetCursorPosY() - pairlistEnd : 0f;
                    _hasFooterPartHeight = true;
                }

                if (lightfinderOverlayOpen)
                {
                    using (ImRaii.PushId("compact-lightfinder-panel"))
                    {
                        DrawCompactLightfinderOverlay(overlayMin, overlaySize);
                    }
                }
            }

            mainColumnSelune.DrawHighlightOnly(deltaTime);
        }
    }

    private void DrawCompactSidebarSideToggleButton()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var buttonHeight = CompactSidebarToggleHeight * scale;
        var contentWidth = UiSharedService.GetWindowContentRegionWidth();
        var buttonWidth = MathF.Max(1f, contentWidth - (CompactSidebarToggleHorizontalInset * 2f * scale));
        var contentMinX = ImGui.GetWindowContentRegionMin().X;
        var offsetX = MathF.Max(0f, (contentWidth - buttonWidth) * 0.5f);
        var buttonLabel = IsCompactSidebarOnRight() ? "<<" : ">>";
        var tooltip = IsCompactSidebarOnRight()
            ? "Move to the left"
            : "Move to the right";
        var rounding = CompactSidebarToggleRounding * scale;
        var buttonSize = new Vector2(buttonWidth, buttonHeight);

        ImGui.SetCursorPosX(contentMinX + offsetX);
        var clicked = ImGui.InvisibleButton("##compact_sidebar_side_toggle", buttonSize);
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        var active = ImGui.IsItemActive();
        var drawList = ImGui.GetWindowDrawList();
        var fillColor = active
            ? UIColors.Get("LightlessPurple").WithAlpha(0.22f)
            : hovered
                ? UIColors.Get("ButtonDefault").WithAlpha(0.26f)
                : UIColors.Get("ButtonDefault").WithAlpha(0.14f);

        drawList.AddRectFilled(rectMin, rectMax, ImGui.GetColorU32(fillColor), rounding);

        var textSize = ImGui.CalcTextSize(buttonLabel);
        var textPos = new Vector2(
            rectMin.X + ((buttonSize.X - textSize.X) * 0.5f),
            rectMin.Y + ((buttonSize.Y - textSize.Y) * 0.5f));
        drawList.AddText(textPos, ImGui.GetColorU32(ImGuiCol.Text), buttonLabel);

        if (clicked)
        {
            ToggleCompactSidebarSide();
        }

        if (hovered || active)
        {
            Selune.RegisterHighlight(
                rectMin,
                rectMax,
                SeluneHighlightMode.Both,
                borderOnly: true,
                borderThicknessOverride: 4f,
                exactSize: true,
                clipToElement: true,
                roundingOverride: rounding,
                highlightColorOverride: UIColors.Get("LightlessPurple"),
                highlightAlphaOverride: active ? 1.2f : 0.8f);
        }

        _uiSharedService.AttachLightlessToolTip(tooltip, "compact_sidebar_side_toggle");
    }

    private void DrawSidebarColumnPattern(ImDrawListPtr drawList, Vector2 columnWindowPos, Vector2 columnWindowSize)
    {
        if (columnWindowSize.X <= 0f || columnWindowSize.Y <= 0f)
            return;

        var scale = ImGuiHelpers.GlobalScale;
        var inset = CompactSidebarDotInset * scale;
        var patternWidth = columnWindowSize.X - inset * 2f;
        var dotColumns = Math.Max(2, CompactSidebarDotColumns);
        var dynamicSpacing = patternWidth / (dotColumns - 1);

        _sidebarDotRenderer.DrawCached(
            drawList,
            columnWindowPos,
            columnWindowSize,
            new DotBackdropStyle(UIColors.Get("LightlessPurple").WithAlpha(CompactSidebarDotAlpha))
            {
                Inset = CompactSidebarDotInset,
                Spacing = dynamicSpacing / scale, // DotBackdropStyle spacing is pre-scale
                Radius = CompactSidebarDotRadius,
            },
            _textureProvider);
    }

    private void DrawSidebarRailHighlight(ImDrawListPtr drawList, Vector2 railWindowPos, Vector2 railWindowSize)
    {
        if (railWindowSize.X <= 0f || railWindowSize.Y <= 0f)
        {
            return;
        }

        drawList.AddRect(
            railWindowPos,
            railWindowPos + railWindowSize,
            ImGui.GetColorU32(UIColors.Get("LightlessPurple").WithAlpha(CompactSidebarRailHighlightAlpha)),
            CompactSidebarRailRounding * ImGuiHelpers.GlobalScale,
            ImDrawFlags.None,
            MathF.Max(1f, CompactSidebarRailBorderThickness * 0.12f * ImGuiHelpers.GlobalScale));
    }

    private void DrawPairs(bool inputEnabled)
    {
        var footerHeight = _hasFooterPartHeight
            ? _footerPartHeight
            : InitialFooterHeightEstimate * ImGuiHelpers.GlobalScale;
        float ySize = MathF.Max(1f, ImGui.GetContentRegionAvail().Y - footerHeight);

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 2f * ImGuiHelpers.GlobalScale))
        using (var list = ImRaii.Child("list", new Vector2(_windowContentWidth, ySize), border: false))
        {
            if (list)
            {
                _compactRowRightClickHandledThisFrame = false;
                DrawCompactPairList(_pairList, inputEnabled);

                if (inputEnabled
                    && !_compactRowRightClickHandledThisFrame
                    && ImGui.IsWindowHovered()
                    && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                {
                    ImGui.OpenPopup("create-folder-popup");
                }

                PopupRenderer.Draw("create-folder-popup", FontAwesomeIcon.FolderPlus, "Create folder", () =>
                {
                    if (inputEnabled)
                    {
                        DrawCreateFolderPopup();
                    }
                    else
                    {
                        ImGui.CloseCurrentPopup();
                    }
                });
            }
        }
    }

    private void DrawCreateFolderPopup()
    {
        float typeButtonWidth = MathF.Max(110f * ImGuiHelpers.GlobalScale,
            MathF.Max(ImGui.CalcTextSize(CreateFolderTypeLabels[0]).X, ImGui.CalcTextSize(CreateFolderTypeLabels[1]).X)
            + ImGui.GetStyle().FramePadding.X * 2f);
        if (DrawCreateFolderTypeButton(CreateFolderType.Pair, CreateFolderTypeLabels[0], typeButtonWidth))
        {
            _createFolderType = CreateFolderType.Pair;
        }

        ImGui.SameLine();
        if (DrawCreateFolderTypeButton(CreateFolderType.Syncshell, CreateFolderTypeLabels[1], typeButtonWidth))
        {
            _createFolderType = CreateFolderType.Syncshell;
        }

        var create = false;
        if (_uiSharedService.IconButton(FontAwesomeIcon.Plus))
        {
            create = true;
        }

        float createButtonWidth = ImGui.GetItemRectSize().X;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(typeButtonWidth * 2f - createButtonWidth);
        if (ImGui.IsWindowAppearing())
        {
            ImGui.SetKeyboardFocusHere();
        }

        if (ImGui.InputTextWithHint("##new-folder-name", "New folder name", ref _newFolderName, 20, ImGuiInputTextFlags.EnterReturnsTrue))
        {
            create = true;
        }

        if (create && TryCreateFolder(_newFolderName, _createFolderType))
        {
            _newFolderName = string.Empty;
            ImGui.CloseCurrentPopup();
        }
    }

    private bool DrawCreateFolderTypeButton(CreateFolderType type, string label, float width)
    {
        var selected = _createFolderType == type;
        using var selectedColor = selected
            ? ImRaii.PushColor(ImGuiCol.Button, ImGui.GetStyle().Colors[(int)ImGuiCol.ButtonActive])
            : null;
        return ImGui.Button(label + "##create-folder-type-" + type, new Vector2(width, 0f));
    }

    private bool TryCreateFolder(string rawName, CreateFolderType folderType)
    {
        var name = rawName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        // Reserved internal tag ids must not be used as folder names.
        if (name is TagHandler.CustomAllTag
            or TagHandler.CustomOnlineTag
            or TagHandler.CustomOfflineTag
            or TagHandler.CustomOfflineSyncshellTag
            or TagHandler.CustomTemporaryTag
            or TagHandler.CustomUnpairedTag
            or TagHandler.CustomVisibleTag)
        {
            return false;
        }

        if (folderType == CreateFolderType.Syncshell
            && string.Equals(name, TagHandler.CustomAllSyncshellsTag, StringComparison.Ordinal))
        {
            return false;
        }

        if (folderType == CreateFolderType.Pair)
        {
            _tagHandler.AddPairTag(name);
        }
        else
        {
            _tagHandler.AddSyncshellTag(name);
        }

        Mediator.Publish(new RefreshUiMessage());
        return true;
    }

    private void DrawCompactChatPanel()
    {
        float availableHeight = MathF.Max(1f, ImGui.GetContentRegionAvail().Y);
        using var chat = ImRaii.Child("compact_chat_content", new Vector2(-1f, availableHeight), false);
        if (chat)
        {
            _zoneChatUi.DrawEmbedded();
        }
    }

    private bool IsCompactChatOpen()
        => _mainSection == CompactMainSection.Chat;

    private void ToggleCompactChat()
    {
        if (!_chatConfigService.Current.UseCompactUiChat)
        {
            return;
        }

        _mainSection = _mainSection == CompactMainSection.Chat ? CompactMainSection.Pairs : CompactMainSection.Chat;
        if (_mainSection == CompactMainSection.Chat)
        {
            _zoneChatUi.IsOpen = false;
        }
    }

    private void DrawCompactLightfinderOverlay(Vector2 position, Vector2 size)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float rounding = LightfinderOverlayRounding * scale;
        var accent = UIColors.Get("LightlessPurpleActive");
        var background = Vector4.Lerp(
            ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg],
            UIColors.Get("LightlessPurple"),
            0.08f) with { W = 0.30f };

        ImGui.SetCursorScreenPos(position);
        using var childRounding = ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, rounding);
        using var childPadding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(6f, 5f) * scale);
        using var childBackground = ImRaii.PushColor(ImGuiCol.ChildBg, background);
        using var panel = ImRaii.Child(
            "compact_lightfinder_overlay",
            size,
            false,
            ImGuiWindowFlags.AlwaysUseWindowPadding | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!panel)
        {
            return;
        }

        _lightfinderOverlayMin = ImGui.GetWindowPos();
        _lightfinderOverlayMax = _lightfinderOverlayMin + ImGui.GetWindowSize();
        _lightfinderOverlayDrawList = ImGui.GetWindowDrawList();
        ImGuiHelpers.PrependBlurBehind(
            ImGui.GetWindowDrawList(),
            _lightfinderOverlayMin,
            _lightfinderOverlayMax,
            2.4f,
            rounding,
            tintColor: accent.WithAlpha(0.05f),
            noiseOpacity: 0.10f * ImGui.GetStyle().Alpha);

        _lightFinderPanel.Draw();
    }

    private void DrawLightfinderOverlayChrome()
    {
        if (_mainSection != CompactMainSection.Lightfinder
            || _lightfinderOverlayDrawList is not { } panelDrawList
            || _lightfinderOverlayMax.X <= _lightfinderOverlayMin.X
            || _lightfinderOverlayMax.Y <= _lightfinderOverlayMin.Y)
        {
            return;
        }

        var (buttonMin, buttonMax) = _tabMenu.LightfinderSidebarButtonRect;
        if (buttonMax.X <= buttonMin.X || buttonMax.Y <= buttonMin.Y)
        {
            return;
        }

        float scale = ImGuiHelpers.GlobalScale;
        float rounding = LightfinderOverlayRounding * scale;
        float thickness = MathF.Max(1f, scale) * 1.15f;
        float centerY = (buttonMin.Y + buttonMax.Y) * 0.5f;
        float centerX = (buttonMin.X + buttonMax.X) * 0.5f;
        float buttonRadius = MathF.Min(buttonMax.X - buttonMin.X, buttonMax.Y - buttonMin.Y) * 0.5f;
        float panelHalfHeight = buttonRadius + 8f * scale;
        bool sidebarOnRight = IsCompactSidebarOnRight();
        var connectorDrawList = sidebarOnRight
            ? _lightfinderSidebarButtonDrawList
            : panelDrawList;
        if (connectorDrawList is not { } bridgeDrawList)
        {
            return;
        }

        float horizontalDirection = sidebarOnRight ? -1f : 1f;
        float overlayEdgeX = sidebarOnRight ? _lightfinderOverlayMax.X : _lightfinderOverlayMin.X;
        var buttonTop = new Vector2(centerX, centerY - buttonRadius);
        var buttonBottom = new Vector2(centerX, centerY + buttonRadius);
        var overlayTop = new Vector2(overlayEdgeX, centerY - panelHalfHeight);
        var overlayBottom = new Vector2(overlayEdgeX, centerY + panelHalfHeight);
        float connectorSpan = MathF.Abs(overlayEdgeX - buttonTop.X);
        float circleTangentLength = MathF.Min(
            10f * scale,
            connectorSpan * 0.45f);
        float borderTangentLength = MathF.Min(
            4f * scale,
            connectorSpan * 0.25f);
        var buttonTopControl = buttonTop + new Vector2(horizontalDirection * circleTangentLength, 0f);
        var buttonBottomControl = buttonBottom + new Vector2(horizontalDirection * circleTangentLength, 0f);
        var overlayTopControl = overlayTop + new Vector2(0f, borderTangentLength);
        var overlayBottomControl = overlayBottom - new Vector2(0f, borderTangentLength);
        var accent = UIColors.Get("LightlessPurpleActive");

        uint borderColor = ImGui.GetColorU32(accent.WithAlpha(LightfinderOverlayBorderAlpha));
        DrawLightfinderOverlayBorder(
            panelDrawList,
            _lightfinderOverlayMin,
            _lightfinderOverlayMax,
            overlayTop,
            overlayBottom,
            sidebarOnRight,
            rounding,
            borderColor,
            thickness);

        var viewport = ImGui.GetMainViewport();
        bridgeDrawList.PushClipRect(viewport.Pos, viewport.Pos + viewport.Size, false);
        DrawLightfinderConnector(
            bridgeDrawList,
            buttonTop,
            buttonTopControl,
            overlayTopControl,
            overlayTop,
            accent,
            borderColor,
            thickness);
        DrawLightfinderConnector(
            bridgeDrawList,
            buttonBottom,
            buttonBottomControl,
            overlayBottomControl,
            overlayBottom,
            accent,
            borderColor,
            thickness);
        bridgeDrawList.PopClipRect();
    }

    private static void DrawLightfinderConnector(
        ImDrawListPtr drawList,
        Vector2 start,
        Vector2 startControl,
        Vector2 endControl,
        Vector2 end,
        Vector4 accent,
        uint borderColor,
        float thickness)
    {
        const int segments = 16;
        const float fadeEnd = 0.55f;
        const float startAlpha = 0.12f;

        for (int i = 0; i < segments; i++)
        {
            float segmentStart = fadeEnd * i / segments;
            float segmentEnd = fadeEnd * (i + 1f) / segments;
            var segment = GetBezierSegment(start, startControl, endControl, end, segmentStart, segmentEnd);
            float fade = (i + 0.5f) / segments;
            fade = fade * fade * (3f - 2f * fade);
            float alpha = startAlpha + (LightfinderOverlayBorderAlpha - startAlpha) * fade;
            drawList.AddBezierCubic(
                segment.Start,
                segment.StartControl,
                segment.EndControl,
                segment.End,
                ImGui.GetColorU32(accent.WithAlpha(alpha)),
                thickness);
        }

        var remainder = SplitBezier(start, startControl, endControl, end, fadeEnd).Right;
        drawList.AddBezierCubic(
            remainder.Start,
            remainder.StartControl,
            remainder.EndControl,
            remainder.End,
            borderColor,
            thickness);
    }

    private static BezierCurve GetBezierSegment(
        Vector2 start,
        Vector2 startControl,
        Vector2 endControl,
        Vector2 end,
        float segmentStart,
        float segmentEnd)
    {
        var prefix = SplitBezier(start, startControl, endControl, end, segmentEnd).Left;
        if (segmentStart <= 0f)
        {
            return prefix;
        }

        return SplitBezier(
            prefix.Start,
            prefix.StartControl,
            prefix.EndControl,
            prefix.End,
            segmentStart / segmentEnd).Right;
    }

    private static (BezierCurve Left, BezierCurve Right) SplitBezier(
        Vector2 start,
        Vector2 startControl,
        Vector2 endControl,
        Vector2 end,
        float amount)
    {
        var first = Vector2.Lerp(start, startControl, amount);
        var second = Vector2.Lerp(startControl, endControl, amount);
        var third = Vector2.Lerp(endControl, end, amount);
        var fourth = Vector2.Lerp(first, second, amount);
        var fifth = Vector2.Lerp(second, third, amount);
        var split = Vector2.Lerp(fourth, fifth, amount);
        return (
            new BezierCurve(start, first, fourth, split),
            new BezierCurve(split, fifth, third, end));
    }

    private readonly record struct BezierCurve(
        Vector2 Start,
        Vector2 StartControl,
        Vector2 EndControl,
        Vector2 End);

    private static void DrawLightfinderOverlayBorder(
        ImDrawListPtr drawList,
        Vector2 min,
        Vector2 max,
        Vector2 gapTop,
        Vector2 gapBottom,
        bool gapOnRight,
        float rounding,
        uint color,
        float thickness)
    {
        rounding = Math.Clamp(rounding, 0f, MathF.Min(max.X - min.X, max.Y - min.Y) * 0.5f);
        drawList.PathClear();

        if (gapOnRight)
        {
            drawList.PathLineTo(gapBottom);
            drawList.PathLineTo(new Vector2(max.X, max.Y - rounding));
            drawList.PathArcTo(new Vector2(max.X - rounding, max.Y - rounding), rounding, 0f, MathF.PI * 0.5f);
            drawList.PathLineTo(new Vector2(min.X + rounding, max.Y));
            drawList.PathArcTo(new Vector2(min.X + rounding, max.Y - rounding), rounding, MathF.PI * 0.5f, MathF.PI);
            drawList.PathLineTo(new Vector2(min.X, min.Y + rounding));
            drawList.PathArcTo(new Vector2(min.X + rounding, min.Y + rounding), rounding, MathF.PI, MathF.PI * 1.5f);
            drawList.PathLineTo(new Vector2(max.X - rounding, min.Y));
            drawList.PathArcTo(new Vector2(max.X - rounding, min.Y + rounding), rounding, -MathF.PI * 0.5f, 0f);
            drawList.PathLineTo(gapTop);
        }
        else
        {
            drawList.PathLineTo(gapTop);
            drawList.PathLineTo(new Vector2(min.X, min.Y + rounding));
            drawList.PathArcTo(new Vector2(min.X + rounding, min.Y + rounding), rounding, MathF.PI, MathF.PI * 1.5f);
            drawList.PathLineTo(new Vector2(max.X - rounding, min.Y));
            drawList.PathArcTo(new Vector2(max.X - rounding, min.Y + rounding), rounding, -MathF.PI * 0.5f, 0f);
            drawList.PathLineTo(new Vector2(max.X, max.Y - rounding));
            drawList.PathArcTo(new Vector2(max.X - rounding, max.Y - rounding), rounding, 0f, MathF.PI * 0.5f);
            drawList.PathLineTo(new Vector2(min.X + rounding, max.Y));
            drawList.PathArcTo(new Vector2(min.X + rounding, max.Y - rounding), rounding, MathF.PI * 0.5f, MathF.PI);
            drawList.PathLineTo(gapBottom);
        }

        drawList.PathStroke(color, ImDrawFlags.None, thickness);
    }

    private bool IsCompactLightfinderOpen()
        => _mainSection == CompactMainSection.Lightfinder
        || (IsLightfinderPoppedOut() && _lightFinderPopoutUi.IsOpen);

    private bool IsLightfinderPoppedOut()
        => _configService.Current.LightfinderPoppedOut;

    private void ToggleCompactLightfinder()
    {
        if (UiSharedService.ShiftPressed())
        {
            ToggleLightfinderPopoutMode();
            return;
        }

        if (IsLightfinderPoppedOut())
        {
            if (_lightFinderPopoutUi.IsOpen)
            {
                _lightFinderPopoutUi.IsOpen = false;
            }
            else
            {
                OpenLightfinderPopout();
            }

            return;
        }

        _mainSection = _mainSection == CompactMainSection.Lightfinder
            ? CompactMainSection.Pairs
            : CompactMainSection.Lightfinder;
        if (_mainSection == CompactMainSection.Lightfinder)
        {
            _zoneChatUi.IsOpen = false;
            _lightFinderPanel.Open();
        }
    }

    private void ToggleLightfinderPopoutMode()
    {
        bool poppedOut = !_configService.Current.LightfinderPoppedOut;
        _configService.Current.LightfinderPoppedOut = poppedOut;
        _configService.Save();

        if (poppedOut)
        {
            if (_mainSection == CompactMainSection.Lightfinder)
            {
                _mainSection = CompactMainSection.Pairs;
            }

            OpenLightfinderPopout();
            return;
        }

        _lightFinderPopoutUi.IsOpen = false;
        IsOpen = true;
        _mainSection = CompactMainSection.Lightfinder;
        _zoneChatUi.IsOpen = false;
        _lightFinderPanel.Open();
    }

    private void OpenLightfinderPopout()
    {
        _lightFinderPopoutUi.IsOpen = true;
        _lightFinderPopoutUi.Collapsed = false;
        _lightFinderPopoutUi.CollapsedCondition = ImGuiCond.Appearing;
        _lightFinderPanel.Open();
    }

    private OptimizationSummaryCard.DownloadSummary GetDownloadSummary()
    {
        var totals = _downloadUiState.GetDownloadTotals();
        return new(totals.TotalFiles, totals.TransferredFiles, totals.TransferredBytes, totals.TotalBytes);
    }

    #endregion

    #region Header Drawing



    private UiFormattedText ResolveFormattedUidText(string key, string text)
        => _formattedTextCache.Resolve(
            key,
            text,
            _configService.Current.useColoredUIDs && _apiController.HasVanity,
            _apiController.TextColorHex,
            _apiController.TextGlowColorHex);

    private string GetOnlineUsersText()
    {
        var onlineUsers = _apiController.OnlineUsers;
        if (onlineUsers == _cachedOnlineUsers)
        {
            return _cachedOnlineUsersText;
        }

        _cachedOnlineUsers = onlineUsers;
        _cachedOnlineUsersText = onlineUsers.ToString(CultureInfo.InvariantCulture);
        return _cachedOnlineUsersText;
    }

    private void DrawSelfPerfTooltip(string stableId, bool showCopyHint, bool hoveredThisFrame)
    {
        if (!_uiSharedService.LightlessTooltipReady(stableId, hoveredThisFrame))
            return;

        var analysisSummary = _characterAnalyzer.LatestSummary;
        if (_apiController.ServerState is not ServerState.Connected || !analysisSummary.HasData)
        {
            if (showCopyHint)
                TooltipRenderer.Draw(new TooltipContent().Shortcut("Left click", "Copy UID"));
            return;
        }

        var obj = analysisSummary.Objects.TryGetValue(ObjectKind.Player, out var playerSummary)
            ? playerSummary
            : analysisSummary.FirstObjectWithEntries;
        if (!obj.HasEntries)
        {
            if (showCopyHint)
                TooltipRenderer.Draw(new TooltipContent().Shortcut("Left click", "Copy UID"));
            return;
        }

        long vramBytes = obj.TexOriginalBytes;
        long tris = obj.TotalTriangles;

        long vramLimit = _playerPerformanceConfig.Current.VRAMSizeWarningThresholdMiB * 1024L * 1024L;
        long trisLimit = _playerPerformanceConfig.Current.TrisWarningThresholdThousands * 1000L;

        TooltipRenderer.Draw(BuildSelfLoadTooltip(vramBytes, tris, vramLimit, trisLimit, showCopyHint), maximumWidth: 460f);
    }

    internal static TooltipContent BuildSelfLoadTooltip(long vramBytes, long triangles, long vramLimit, long triangleLimit, bool showCopyHint)
    {
        TooltipContent content = new("Your player load", FontAwesomeIcon.TachometerAlt);
        content.Row("VRAM usage", UiSharedService.ByteToString(vramBytes),
                tone: LoadTone(vramBytes, vramLimit), valueSuffix: " / " + UiSharedService.ByteToString(vramLimit) + " limit")
            .Row("Triangles", triangles.ToString("N0", CultureInfo.InvariantCulture),
                tone: LoadTone(triangles, triangleLimit), valueSuffix: " / " + triangleLimit.ToString("N0", CultureInfo.InvariantCulture) + " limit");
        if (showCopyHint)
            content.Shortcut("Left click", "Copy UID");
        return content;
    }

    private static TooltipTone LoadTone(long used, long limit)
        => limit > 0 && used >= limit ? TooltipTone.Negative
            : limit > 0 && used >= limit * 0.85 ? TooltipTone.Warning : TooltipTone.Positive;

    internal static TooltipContent BuildLightfinderTooltip(bool enabled, TimeSpan? remaining, TimeSpan? cooldown)
    {
        TooltipContent content = new("Lightfinder", FontAwesomeIcon.Wifi);
        content.Warning("Other users can see you while Lightfinder is active.")
            .Text("Only use it if you're comfortable being visible. You're responsible for your own experience.", TooltipTone.Muted)
            .Section("Visibility");
        if (enabled && remaining is { } ttl && ttl > TimeSpan.Zero)
            content.Row("Visibility expires in", ttl.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture), tone: TooltipTone.Positive)
                .Text("Refresh to extend your visibility.", TooltipTone.Muted);
        else
            content.Row("Visibility", enabled ? "Expired" : "Inactive", tone: TooltipTone.Muted);
        if (cooldown is { } wait && wait > TimeSpan.Zero)
            content.Row("Available again in", $"{Math.Ceiling(wait.TotalSeconds):0}s", tone: TooltipTone.Warning);
        return content;
    }

    private static string GetTitlebarBuildVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            return FormatTitlebarBuildVersion(informationalVersion);
        }

        var version = assembly.GetName().Version;
        return version is null
            ? "unknown"
            : $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
    }

    private static string FormatTitlebarBuildVersion(string informationalVersion)
    {
        const string dirtySuffix = "-dirty";

        bool isDirty = informationalVersion.EndsWith(dirtySuffix, StringComparison.Ordinal);
        if (isDirty)
        {
            informationalVersion = informationalVersion[..^dirtySuffix.Length];
        }

        int metadataIndex = informationalVersion.IndexOf('+', StringComparison.Ordinal);
        if (metadataIndex < 0 || metadataIndex >= informationalVersion.Length - 1)
        {
            return isDirty ? informationalVersion + "*" : informationalVersion;
        }

        string version = informationalVersion[..metadataIndex];
        string sourceRevision = informationalVersion[(metadataIndex + 1)..];
        int hashIndex = sourceRevision.LastIndexOf("-g", StringComparison.Ordinal);
        int countIndex = hashIndex > 0 ? sourceRevision.LastIndexOf('-', hashIndex - 1) : -1;
        string displayVersion = countIndex >= 0
            && int.TryParse(sourceRevision[(countIndex + 1)..hashIndex], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? $"{version}-{sourceRevision[(countIndex + 1)..]}"
            : $"{version}+{sourceRevision}";

        return isDirty ? displayVersion + "*" : displayVersion;
    }

    private void DrawUIDHeader()
    {
        var uidText = _apiController.ServerState.GetUidText(_apiController.DisplayName);
        var uidColor = _apiController.ServerState.GetUidColor();
        var formattedUidText = ResolveFormattedUidText("uid-header", uidText);

        //Getting information of character and triangles threshold to show overlimit status in UID bar.
        var analysisSummary = _characterAnalyzer.LatestSummary;

        Vector2 uidTextSize;
        using (_uiSharedService.UidFont.Push())
            uidTextSize = ImGui.CalcTextSize(uidText);

        var iconSize = _uiSharedService.GetIconSize(FontAwesomeIcon.PersonCirclePlus);

        float uidStartX = 25f;
        float cursorY = ImGui.GetCursorPosY();

        ImGui.SetCursorPosY(cursorY);
        ImGui.SetCursorPosX(uidStartX);

        bool headerItemClicked;
        using (_uiSharedService.UidFont.Push())
        {
            if (formattedUidText.HasColor)
            {
                var cursorPos = ImGui.GetCursorScreenPos();
                var targetFontSize = ImGui.GetFontSize();
                var font = ImGui.GetFont();
                UiText.DrawWithHitbox(formattedUidText, cursorPos, targetFontSize, font, "uid-header");
            }
            else
            {
                ImGui.TextColored(uidColor, uidText);
            }
        }

        // Get the actual rendered text rect for proper icon alignment
        var uidTextRect = ImGui.GetItemRectMax() - ImGui.GetItemRectMin();
        var uidTextRectMin = ImGui.GetItemRectMin();
        var uidTextHovered = ImGui.IsItemHovered();
        headerItemClicked = ImGui.IsItemClicked();

        // Track position for icons next to UID text
        float nextIconX = uidTextRectMin.X + uidTextRect.X + 10f;
        float iconYOffset = (uidTextSize.Y - iconSize.Y) * 0.5f;
        float textVerticalOffset = (uidTextRect.Y - uidTextSize.Y) * 0.5f;
        var buttonSize = new Vector2(iconSize.X, uidTextSize.Y);

        var broadcastState = _broadcastService.State;
        if (broadcastState.Current.Enabled && _apiController.IsConnected)
        {
            ImGui.SetCursorScreenPos(new Vector2(nextIconX, uidTextRectMin.Y + textVerticalOffset));
            ImGui.InvisibleButton("lightfinder_icon_header", buttonSize);

            var rectMin = ImGui.GetItemRectMin();
            var rectMax = ImGui.GetItemRectMax();

            var hovered = ImGui.IsItemHovered();
            var clicked = ImGui.IsItemClicked();

            var iconPos = ImGui.GetItemRectMin() + new Vector2(0f, iconYOffset);
            using (_uiSharedService.IconFont.Push())
                ImGui.GetWindowDrawList().AddText(iconPos, ImGui.GetColorU32(UIColors.Get("LightlessGreen")), _uiSharedService.GetIconText(FontAwesomeIcon.Wifi));

            nextIconX = rectMax.X + 6f;
            var tooltipReady = _uiSharedService.LightlessTooltipReady("lightfinder_icon_hover", hovered);

            if (hovered)
            {
                var padding = new Vector2(10f * ImGuiHelpers.GlobalScale);
                Selune.RegisterHighlight(rectMin - padding, rectMax + padding, SeluneHighlightMode.Point,
                    exactSize: true, clipToElement: true, clipPadding: padding,
                    highlightColorOverride: UIColors.Get("LightlessGreen"),
                    highlightAlphaOverride: 0.2f);

                if (tooltipReady)
                {
                    TooltipRenderer.Draw(BuildLightfinderTooltip(broadcastState.Current.Enabled,
                        _broadcastService.RemainingTtl, _broadcastService.RemainingCooldown));
                }
            }

            if (clicked)
                ToggleCompactLightfinder();
        }

        // Warning threshold icon (next to lightfinder or UID text)
        if (_apiController.ServerState is ServerState.Connected && analysisSummary.HasData)
        {
            var objectSummary = analysisSummary.FirstObjectWithEntries;
            if (objectSummary.HasEntries)
            {
                var actualVramUsage = objectSummary.TexOriginalBytes;
                var actualTriCount = objectSummary.TotalTriangles;

                var isOverVRAMUsage = _playerPerformanceConfig.Current.VRAMSizeWarningThresholdMiB * 1024 * 1024 < actualVramUsage;
                var isOverTriHold = actualTriCount > (_playerPerformanceConfig.Current.TrisWarningThresholdThousands * 1000);

                if ((isOverTriHold || isOverVRAMUsage) && _playerPerformanceConfig.Current.WarnOnExceedingThresholds)
                {
                    ImGui.SetCursorScreenPos(new Vector2(nextIconX, uidTextRectMin.Y + textVerticalOffset));

                    ImGui.InvisibleButton("WarningThresholdIcon", buttonSize);
                    var warningIconPos = ImGui.GetItemRectMin() + new Vector2(0f, iconYOffset);
                    using (_uiSharedService.IconFont.Push())
                        ImGui.GetWindowDrawList().AddText(warningIconPos, ImGui.GetColorU32(UIColors.Get("LightlessYellow")), _uiSharedService.GetIconText(FontAwesomeIcon.ExclamationTriangle));


                    var isHovered = ImGui.IsItemHovered();
                    if (_uiSharedService.LightlessTooltipReady("warning-tris-vram", isHovered))
                    {
                        TooltipRenderer.Draw(BuildOwnThresholdTooltip(
                            isOverTriHold, actualTriCount - _playerPerformanceConfig.Current.TrisWarningThresholdThousands * 1000L,
                            isOverVRAMUsage, actualVramUsage - _playerPerformanceConfig.Current.VRAMSizeWarningThresholdMiB * 1024L * 1024L));
                    }

                    if (ImGui.IsItemClicked())
                    {
                        _lightlessMediator.Publish(new UiToggleMessage(typeof(DataAnalysisUi)));
                    }
                }
            }
        }

        if (uidTextHovered)
        {
            var padding = new Vector2(35f * ImGuiHelpers.GlobalScale);
            Selune.RegisterHighlight(
                uidTextRectMin - padding,
                uidTextRectMin + uidTextRect + padding,
                SeluneHighlightMode.Point,
                exactSize: true,
                clipToElement: true,
                clipPadding: padding,
                highlightColorOverride: formattedUidText.GlowColor,
                highlightAlphaOverride: 0.05f);

            DrawSelfPerfTooltip("self-alias-perf", showCopyHint: true, hoveredThisFrame: uidTextHovered);
        }

        if (headerItemClicked)
        {
            ImGui.SetClipboardText(uidText);
        }

        // Connect/Disconnect button next to big UID (use screen pos to avoid affecting layout)
        DrawConnectButton(uidTextRectMin.Y + textVerticalOffset, uidTextSize.Y);

        // Add spacing below the big UID
        ImGuiHelpers.ScaledDummy(5f);

        if (_apiController.ServerState is ServerState.Connected)
        {
            if (headerItemClicked)
            {
                ImGui.SetClipboardText(_apiController.DisplayName);
            }

            // Only show smaller UID line if DisplayName differs from UID (custom vanity name)
            bool hasCustomName = !string.Equals(_apiController.DisplayName, _apiController.UID, StringComparison.OrdinalIgnoreCase);

            if (hasCustomName)
            {
                ImGui.SetCursorPosX(uidStartX);

                var formattedFooterText = ResolveFormattedUidText("uid-footer", _apiController.UID);
                if (formattedFooterText.HasColor)
                {
                    var cursorPos = ImGui.GetCursorScreenPos();
                    var targetFontSize = ImGui.GetFontSize();
                    var font = ImGui.GetFont();
                    UiText.DrawWithHitbox(formattedFooterText, cursorPos, targetFontSize, font, "uid-footer");
                }
                else
                {
                    ImGui.TextColored(uidColor, _apiController.UID);
                }

                if (ImGui.IsItemHovered())
                {
                    var padding = new Vector2(30f * ImGuiHelpers.GlobalScale);
                    Selune.RegisterHighlight(
                        ImGui.GetItemRectMin() - padding,
                        ImGui.GetItemRectMax() + padding,
                        SeluneHighlightMode.Point,
                        exactSize: true,
                        clipToElement: true,
                        clipPadding: padding,
                        highlightColorOverride: formattedFooterText.GlowColor,
                        highlightAlphaOverride: 0.05f);
                }

                bool uidFooterClicked = ImGui.IsItemClicked();
                bool uidFooterHovered = ImGui.IsItemHovered();

                if (_uiSharedService.LightlessTooltipReady("self-footer-uid", uidFooterHovered, 0.15f))
                {
                    TooltipRenderer.Draw(new TooltipContent().Shortcut("Left click", "Copy UID"));
                }

                if (uidFooterClicked)
                {
                    ImGui.SetClipboardText(_apiController.UID);
                }

                // Users Online on same line as smaller UID (with separator)
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("|");
                ImGui.SameLine();
                ImGui.TextColored(UIColors.Get("LightlessGreen"), GetOnlineUsersText());
                ImGui.SameLine();
                ImGui.TextUnformatted("Users Online");
            }
            else
            {
                // No custom name - just show Users Online aligned to uidStartX
                ImGui.SetCursorPosX(uidStartX);
                ImGui.TextColored(UIColors.Get("LightlessGreen"), GetOnlineUsersText());
                ImGui.SameLine();
                ImGui.TextUnformatted("Users Online");
            }
        }
    }

    internal static TooltipContent BuildOwnThresholdTooltip(bool overTriangles, long excessTriangles, bool overVram, long excessVramBytes)
    {
        TooltipContent content = new("Your thresholds exceeded", FontAwesomeIcon.ExclamationTriangle);
        if (overTriangles)
            content.Row("Triangles", excessTriangles.ToString("N0", CultureInfo.InvariantCulture),
                tone: TooltipTone.Negative, valueSuffix: " over limit");
        if (overVram)
            content.Row("VRAM usage", UiSharedService.ByteToString(excessVramBytes),
                tone: TooltipTone.Negative, valueSuffix: " over limit");
        return content;
    }

    private bool DrawCompactTopWarnings()
    {
        var drewBanner = false;

        if (TryCreateCompactVersionBannerContent(out var versionBanner))
        {
            DrawCompactWarningBanner(versionBanner);
            drewBanner = true;
        }

        if (TryCreateCompactDependencyBannerContent(out var dependencyBanner))
        {
            if (drewBanner)
            {
                ImGuiHelpers.ScaledDummy(CompactWarningBannerSpacing);
            }

            DrawCompactWarningBanner(dependencyBanner);
            drewBanner = true;
        }

        if (_configService.Current.GlobalVanillaMode)
        {
            if (drewBanner)
            {
                ImGuiHelpers.ScaledDummy(CompactWarningBannerSpacing);
            }

            DrawCompactWarningBanner(CreateCompactVanillaModeBannerContent());
            drewBanner = true;
        }

        var server = _serverManager.CurrentServer;
        if (_oauthState.GetPendingSignInConfirmation(server) is { } confirmation)
        {
            if (drewBanner) ImGuiHelpers.ScaledDummy(CompactWarningBannerSpacing);
            OAuth2StatusPanel.DrawSignInConfirmation(_oauthState, server, confirmation);
            drewBanner = true;
        }

        return drewBanner;
    }

    private BannerContent CreateCompactVanillaModeBannerContent()
    {
        return new BannerContent(
            "compact-warning-vanilla-mode",
            "VANILLA MODE ON",
            "Everyone can see your mods, but you can't see theirs.",
            UIColors.Get("LightlessYellow"))
        {
            TitleIcon = FontAwesomeIcon.None,
            Button = new BannerButton(
                "compact-warning-vanilla-mode-off",
                FontAwesomeIcon.PowerOff,
                new Vector4(0f, 0f, 0f, 0.92f),
                () => GlobalModFilterUi.SetVanillaMode(_configService, _lightlessMediator, false))
            {
                TooltipText = "Turn vanilla mode off and reapply everyone's mods",
            },
        };
    }

    private bool TryCreateCompactVersionBannerContent(out BannerContent content)
    {
        if (_apiController.IsCurrentVersion)
        {
            content = default;
            return false;
        }

        var ver = _apiController.CurrentClientVersion;
        content = new BannerContent(
            "compact-warning-version",
            "UNSUPPORTED VERSION",
            $"Your Lightless installation is out of date, the current version is {ver.Major}.{ver.Minor}.{ver.Build}. Open /xlplugins and update the plugin.",
            UIColors.Get("DimRed"));
        return true;
    }

    private bool TryCreateCompactDependencyBannerContent(out BannerContent content)
        => TryCreateCompactDependencyBannerContent(_ipcManager.Penumbra.InteropState, _ipcManager.Glamourer.InteropState, out content);

    internal static bool TryCreateCompactDependencyBannerContent(IpcConnectionState penumbra, IpcConnectionState glamourer, out BannerContent content)
    {
        if (penumbra == IpcConnectionState.Available && glamourer == IpcConnectionState.Available)
        {
            content = default;
            return false;
        }

        var first = Guidance("Penumbra", penumbra);
        var second = Guidance("Glamourer", glamourer);
        var title = penumbra == IpcConnectionState.MissingPlugin || glamourer == IpcConnectionState.MissingPlugin
            ? "MISSING ESSENTIAL PLUGINS" : "ESSENTIAL PLUGINS UNAVAILABLE";
        var guidance = first is not null && second is not null ? $"{first} {second}" : first ?? second;
        content = new BannerContent("compact-warning-dependencies", title,
            $"One or more plugins essential for Lightless operation are unavailable. {guidance}", UIColors.Get("DimRed"));
        return true;

        static string? Guidance(string name, IpcConnectionState state) => state switch
        {
            IpcConnectionState.Available => null,
            IpcConnectionState.Unknown or IpcConnectionState.NotReady => $"Waiting for {name} to become ready.",
            IpcConnectionState.MissingPlugin => $"Check that {name} is installed in /xlplugins.",
            IpcConnectionState.PluginDisabled => $"Enable {name} in /xlplugins.",
            IpcConnectionState.VersionMismatch => $"Update {name} in /xlplugins.",
            IpcConnectionState.ModsDisabled => "Enable mods in Penumbra.",
            _ => $"Lightless could not check {name}.",
        };
    }

    private BannerContent CreateCompactServerStateBannerContent()
    {
        var state = _apiController.ServerState;
        var baseContent = new BannerContent(
            "compact-warning-server-state",
            state.GetUidText(_apiController.DisplayName),
            state.GetServerError(_apiController.AuthFailureMessage),
            state.GetUidColor());

        var server = _serverManager.CurrentServer;
        if (server.UseOAuth2 && (_oauthState.GetPendingSignInConfirmation(server) is not null
            || _oauthState.ComputeState(server) == OAuth2UiState.SigningIn))
        {
            return baseContent with
            {
                CustomActionRenderer = () => _oauthPanel.Draw(server, verbose: false, centered: true),
            };
        }
        switch (state)
        {
            case ServerState.OAuthNotSignedIn:
                return baseContent with { Button = _oauthPanel.CreateSignInBannerButton(server, signInAgain: false) };

            case ServerState.OAuthLoginTokenStale:
                return baseContent with { Button = _oauthPanel.CreateSignInBannerButton(server, signInAgain: true) };

            case ServerState.OAuthCharacterNotRegistered:
                return baseContent with { Button = _oauthPanel.CreateAddCharacterBannerButton(server) };

            case ServerState.OAuthUidNotAssigned:
                return baseContent with
                {
                    CustomActionRenderer = () => _oauthPanel.Draw(server, verbose: false, centered: true),
                };

            case ServerState.OAuthUidNotOnAccount:
                return baseContent with
                {
                    CustomActionRenderer = () => _oauthPanel.Draw(server, verbose: false, centered: true),
                };

            case ServerState.Unauthorized when server.UseOAuth2:
                // 401s invalidate the OAuth session, so show the sign-in button now
                return baseContent with { Button = _oauthPanel.CreateSignInBannerButton(server, signInAgain: true) };

            case ServerState.Forbidden:
                // No way to recover from Forbidden, either their Discord/Xivauth account(s) are gone
                // or they've been banned from the service. But re-signing in isn't going to help.
                return baseContent;
        }

        return baseContent with { Button = CreateCompactConnectBannerButton() };
    }

    private BannerContent CreateCompactDisconnectedBannerContent()
    {
        if (TryCreateCompactVersionBannerContent(out var versionBanner))
        {
            return versionBanner;
        }

        if (TryCreateCompactDependencyBannerContent(out var dependencyBanner))
        {
            return dependencyBanner;
        }

        return CreateCompactServerStateBannerContent();
    }

    private void DrawCompactWarningBanner(in BannerContent content)
    {
        _freyjaBanner.DrawFullWidthChild(content);
    }

    private void DrawCompactDisconnectedStateScreen()
    {
        _freyjaBanner.DrawCenteredStateScreen(CreateCompactDisconnectedBannerContent());
    }

    private BannerButton? CreateCompactConnectBannerButton()
    {
        if (_apiController.ServerState is ServerState.Disconnecting)
        {
            return null;
        }

        bool isConnectingOrConnected = _apiController.ServerState is ServerState.Connected or ServerState.Connecting or ServerState.Reconnecting;
        var color = UiSharedService.GetBoolColor(!isConnectingOrConnected);
        var connectedIcon = isConnectingOrConnected ? FontAwesomeIcon.Unlink : FontAwesomeIcon.Link;
        var textTooltip = isConnectingOrConnected ? "Click to disconnect from " + _serverManager.CurrentServer.ServerName : "Click to connect " + _serverManager.CurrentServer.ServerName;

        return new BannerButton(
            "compact-warning-connect",
            connectedIcon,
            color,
            ToggleCompactBannerConnection)
        {
            Text = isConnectingOrConnected ? "Disconnect" : "Connect",
            TooltipText = textTooltip,
            HighlightThickness = ConnectButtonHighlightThickness,
        };
    }

    private void ToggleCompactBannerConnection()
    {
        _ = _apiController.SetConnectionPausedAsync(_apiController.ServerState is ServerState.Connected or ServerState.Connecting or ServerState.Reconnecting);
    }

    private void DrawConnectButton(float screenY, float textHeight)
    {
        if (_apiController.ServerState is ServerState.Disconnecting)
        {
            return;
        }

        var buttonSize = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Link);
        bool isConnectingOrConnected = _apiController.ServerState is ServerState.Connected or ServerState.Connecting or ServerState.Reconnecting;
        var color = UiSharedService.GetBoolColor(!isConnectingOrConnected);
        var connectedIcon = isConnectingOrConnected ? FontAwesomeIcon.Unlink : FontAwesomeIcon.Link;
        var windowPos = ImGui.GetWindowPos();
        var screenX = windowPos.X + UiSharedService.GetWindowContentRegionWidth() - buttonSize.X - 13f;
        var yOffset = (textHeight - buttonSize.Y) * 0.5f;
        ImGui.SetCursorScreenPos(new Vector2(screenX, screenY + yOffset));

        using (ImRaii.PushColor(ImGuiCol.Text, color))
        using (ImRaii.PushColor(ImGuiCol.Button, ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0f))))
        {
            if (_uiSharedService.IconButton(connectedIcon, buttonSize.Y))
            {
                ToggleCompactBannerConnection();
            }
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive())
        {
            Selune.RegisterHighlight(
                ImGui.GetItemRectMin(),
                ImGui.GetItemRectMax(),
                SeluneHighlightMode.Both,
                borderOnly: true,
                borderThicknessOverride: ConnectButtonHighlightThickness,
                exactSize: true,
                clipToElement: true,
                roundingOverride: ImGui.GetStyle().FrameRounding);
        }

        var hovered = ImGui.IsItemHovered();
        if (hovered)
        {
            if (_uiSharedService.LightlessTooltipReady("lightless_connected_tooltip", hovered))
                TooltipRenderer.Draw(new TooltipContent()
                    .Shortcut("Left click", isConnectingOrConnected ? "Disconnect from server" : "Connect to server")
                    .Text(_serverManager.CurrentServer.ServerName));
        }
    }

    #endregion

    #region GPose Handlers

    private void UiSharedService_GposeEnd() => IsOpen = _wasOpen;

    private void UiSharedService_GposeStart()
    {
        _wasOpen = IsOpen;
        IsOpen = false;
    }

    #endregion

    #region Focus Tracking

    private void RegisterFocusCharacter(Pair pair)
    {
        _pendingFocusPair = pair;
        _pendingFocusFrame = ImGui.GetFrameCount();
    }

    private void ProcessFocusTracker()
    {
        var frame = ImGui.GetFrameCount();
        Pair? character = _pendingFocusFrame == frame ? _pendingFocusPair : null;
        if (!ReferenceEquals(character, _focusedPair))
        {
            if (character is null)
            {
                _dalamudUtilService.ReleaseVisiblePairFocus();
            }
            else
            {
                _dalamudUtilService.FocusVisiblePair(character);
            }

            _focusedPair = character;
        }

        if (_pendingFocusFrame == frame)
        {
            _pendingFocusPair = null;
            _pendingFocusFrame = -1;
        }
    }

    private void ForceReleaseFocus()
    {
        if (_focusedPair is null)
        {
            _pendingFocusPair = null;
            _pendingFocusFrame = -1;
            return;
        }

        _dalamudUtilService.ReleaseVisiblePairFocus();
        _focusedPair = null;
        _pendingFocusPair = null;
        _pendingFocusFrame = -1;
    }

    #endregion

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animatedHeader.Dispose();
            _tabMenu.Dispose();
            _sidebarDotRenderer.Dispose();
        }

        base.Dispose(disposing);
    }

}
