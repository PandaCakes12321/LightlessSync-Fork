using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.OAuth;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI
{
    public partial class IntroUi : WindowMediatorSubscriberBase
    {
        private enum SetupPage { Welcome, Agreement, Storage, Account, Ready }
        private static readonly string[] PageNames = ["Welcome", "Agreement", "Storage", "Account", "Ready"];
        private readonly LightlessConfigService _configService;
        private readonly PlayerPerformanceConfigService _performanceConfig;
        private readonly CacheMonitor _cacheMonitor;
        private readonly BtrfsCompressionManager _btrfsCompressionManager;
        private readonly ServerConfigurationManager _servers;
        private readonly DalamudUtilService _dalamudUtil;
        private readonly UiSharedService _uiShared;
        private readonly SetupWidgets _widgets;
        private readonly CacheFolderSelection _cacheFolderSelection;
        private readonly IpcManager _ipc;
        private readonly OAuth2StateService _oauth;
        private SetupPage _page;
        private bool _agreement;
        private SetupPage? _drawnPage;
        private SetupStyle? _setupStyle;
        private float _bodyHeight = 650;

        public IntroUi(ILogger<IntroUi> logger, UiSharedService uiShared, LightlessConfigService configService,
            CacheMonitor cacheMonitor, BtrfsCompressionManager btrfsCompressionManager,
            ServerConfigurationManager serverConfigurationManager, LightlessMediator mediator,
            PerformanceCollectorService performanceCollector, DalamudUtilService dalamudUtilService,
            OAuth2StateService oauth, IpcManager ipc, PlayerPerformanceConfigService performanceConfig, CacheFolderValidator cacheFolderValidator)
            : base(logger, mediator, "Lightless Setup", performanceCollector)
        {
            _uiShared = uiShared;
            _widgets = new SetupWidgets(uiShared);
            _configService = configService;
            _cacheMonitor = cacheMonitor;
            _btrfsCompressionManager = btrfsCompressionManager;
            _servers = serverConfigurationManager;
            _dalamudUtil = dalamudUtilService;
            _oauth = oauth;
            _ipc = ipc;
            _performanceConfig = performanceConfig;
            _cacheFolderSelection = new CacheFolderSelection(cacheFolderValidator, cacheMonitor);
            ShowCloseButton = false;
            RespectCloseHotkey = false;
            Flags = ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar;
            SubscribeUi<SwitchToMainUiMessage>(_ => IsOpen = false);
            SubscribeUi<SwitchToIntroUiMessage>(_ =>
            {
                IsOpen = true;
                BringToFront();
            });
        }

        public override void OnOpen()
        {
            var config = _configService.Current;
            _agreement = config.AcceptedAgreement;
            _nextPenumbraCheck = 0;
            _page = !_agreement ? SetupPage.Welcome
                : VerifyStorage() ? SetupPage.Account : SetupPage.Storage;
            if (!config.SetupPending)
            {
                if (!_agreement)
                {
                    config.UseCompactor = !_dalamudUtil.IsWine;
                    if (_btrfsCompressionManager.IsCliAvailable && !_btrfsCompressionManager.IsCompressionEnabled)
                        _btrfsCompressionManager.SetEnabled(true);
                }
                config.SetupPending = true;
                _configService.Save();
            }
        }

        public override void OnClose()
        {
            _scanRequested = false;
            _folderSelectionId++;
            _folderDialogOpen = false;
            _cacheFolderSelection.Reset();
        }

        public override void PreDraw()
        {
            _setupStyle = new SetupStyle(_uiShared);
            float scale = ImGuiHelpers.GlobalScale;
            ImGui.SetNextWindowSize(new Vector2(440 * scale, 0));
        }

        public override void PostDraw()
        {
            _setupStyle?.Dispose();
            _setupStyle = null;
        }

        protected override void DrawInternal()
        {
            if (_uiShared.IsInGpose) return;
            float scale = ImGuiHelpers.GlobalScale;
            Vector2 window = ImGui.GetWindowPos();
            ImGui.GetWindowDrawList().AddRectFilled(window + new Vector2(scale, ImGui.GetFrameHeight()),
                window + ImGui.GetWindowSize() - new Vector2(scale), ImGui.GetColorU32(SetupStyle.Surface));
            DrawNavigation();
            if (_page == SetupPage.Storage && _cacheFolderSelection.TryComplete(out _))
                _scanRequested = false;
            bool folderExists = _page is SetupPage.Storage or SetupPage.Ready
                && _configService.CacheDirectory.IsAvailable(_configService.Current.CacheFolder);
            float maxBodyHeight = MathF.Max(120 * scale, ImGui.GetMainViewport().WorkSize.Y - 150 * scale);
            using (ImRaii.ChildDisposable body = ImRaii.Child("setup-content", new Vector2(0, MathF.Min(_bodyHeight * scale, maxBodyHeight)), false))
            {
                if (body)
                {
                    if (_drawnPage != _page)
                    {
                        ImGui.SetScrollY(0);
                        _drawnPage = _page;
                    }
                    switch (_page)
                    {
                        case SetupPage.Welcome: DrawWelcome(); break;
                        case SetupPage.Agreement: DrawAgreement(); break;
                        case SetupPage.Storage: DrawStorage(folderExists); break;
                        case SetupPage.Account: DrawAccount(); break;
                        case SetupPage.Ready: DrawReady(); break;
                    }
                    _bodyHeight = ImGui.GetCursorPosY() / scale;
                }
            }
            ImGui.Separator();
            DrawFooter(folderExists);
        }

        private void DrawNavigation()
        {
            float scale = ImGuiHelpers.GlobalScale;
            float gap = 2 * scale;
            float width = (ImGui.GetContentRegionAvail().X - gap * 4) / 5;
            using IDisposable spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(gap, 6 * scale));
            using IDisposable border = ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 0);
            for (int index = 0; index < PageNames.Length; index++)
            {
                if (index != 0) ImGui.SameLine();
                bool current = index == (int)_page;
                using IDisposable disabled = ImRaii.Disabled(index > (int)_page || SelectingCacheFolder);
                using IDisposable color = ImRaii.PushColor(ImGuiCol.Button,
                    current ? PopupSurfaceStyle.Header : Vector4.Zero)
                    .Push(ImGuiCol.Text, current ? PopupSurfaceStyle.TextColor : PopupSurfaceStyle.Muted);
                string label = $"{index + 1} {PageNames[index]}";
                if (ImGui.Button($"{label}###setup-page-{index}", new Vector2(width, 27 * scale)) && index <= (int)_page)
                    _page = (SetupPage)index;
                Vector2 min = ImGui.GetItemRectMin(), max = ImGui.GetItemRectMax();
                Vector4 rule = current ? PopupSurfaceStyle.Accent : index < (int)_page ? new Vector4(98 / 255f, 81 / 255f, 111 / 255f, 1) : PopupSurfaceStyle.Rule;
                ImGui.GetWindowDrawList().AddLine(new Vector2(min.X, max.Y), max, ImGui.GetColorU32(rule), 2 * scale);
            }
        }

        private void DrawFooter(bool folderExists)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted($"Step {(int)_page + 1} of 5");
            bool storageReady = folderExists && _configService.Current.HasConfiguredStorage();
            string next = _page == SetupPage.Ready ? "Open Lightless" : "Continue";
            float buttonsWidth = ImGui.CalcTextSize("Back").X + ImGui.CalcTextSize(next).X
                + ImGui.GetStyle().FramePadding.X * 4 + ImGui.GetStyle().ItemSpacing.X;
            ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - buttonsWidth));
            using (ImRaii.Disabled(_page == SetupPage.Welcome || SelectingCacheFolder))
            {
                if (ImGui.Button("Back")) _page--;
            }
            ImGui.SameLine();
            bool canContinue = _page switch
            {
                SetupPage.Welcome => _ipc.Initialized,
                SetupPage.Agreement => _agreement && _ipc.Initialized,
                SetupPage.Storage => storageReady && !_cacheMonitor.HasPendingScan,
                SetupPage.Account => _uiShared.ApiController.IsConnected,
                SetupPage.Ready => _ipc.Initialized && storageReady && _uiShared.ApiController.IsConnected,
                _ => false,
            };
            using (ImRaii.Disabled(!canContinue || SelectingCacheFolder))
            using (ImRaii.PushColor(ImGuiCol.Button, PopupSurfaceStyle.Header))
            {
                if (!ImGui.Button(next)) return;
                if (_page is SetupPage.Storage or SetupPage.Ready && !VerifyStorage())
                {
                    _page = SetupPage.Storage;
                    return;
                }
                if (_page == SetupPage.Ready)
                {
                    _servers.ShownCensusPopup = true;
                    _configService.Current.SetupPending = false;
                    _configService.Save();
                    Mediator.Publish(new SwitchToMainUiMessage());
                    IsOpen = false;
                }
                else
                {
                    if (_page == SetupPage.Agreement)
                    {
                        _configService.Current.AcceptedAgreement = true;
                        _configService.Save();
                    }
                    _page++;
                }
            }
        }

    }
}
