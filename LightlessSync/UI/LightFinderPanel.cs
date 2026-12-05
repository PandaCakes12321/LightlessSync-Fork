using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.CommunityBoard;
using LightlessSync.UI.Components;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.UI.Optimization;
using LightlessSync.UI.Optimization.Rows;
using LightlessSync.UI.PairList;
using LightlessSync.UI.Services;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using LightlessSync.WebAPI.SignalR;
using System.Numerics;

namespace LightlessSync.UI;

public sealed class LightFinderPanel
{
    private const string NearbySyncConfirmationId = "##nearby_sync_confirmation";
    private const string NearbySyncEnableLabel = "Enable " + UiSharedService.WorldSyncLabel;
    private const string NearbySyncUnavailable = UiSharedService.WorldSyncLabel + " is unavailable on the current connection.";
    private const string SettingsPopupId = "Lightfinder Settings##lightfinder_settings";
    private const string InformationTooltipId = "lightfinder_information";

    private static readonly string[] NearbySyncWarning =
        ["Severe, repeated, or intentional violations will lead to a permanent ban from the service."];

    private const ImGuiHoveredFlags RowInputHoverFlags =
        ImGuiHoveredFlags.AllowWhenBlockedByActiveItem | ImGuiHoveredFlags.AllowWhenDisabled;

    private readonly LightFinderService _lightFinderService;
    private readonly LightFinderSyncshellService _syncshellService;
    private readonly LightlessConfigService _configService;
    private readonly LightFinderPlayerService _playerService;
    private readonly LightFinderPlayerRowRenderer _playerRowRenderer;
    private readonly LightFinderSyncshellRowRenderer _syncshellRowRenderer;
    private readonly PairUiEntryFactory _pairUiEntryFactory;
    private readonly PairUiEntryRowRenderer _pairRowRenderer;
    private readonly PairUiService _pairUiService;
    private readonly UiSharedService _uiSharedService;
    private readonly LightlessMediator _mediator;
    private readonly CommunityBoardPromotionUi _communityBoardPromotion;
    private readonly ApiConnectionSessionSource _sessions;
    private readonly IClientState _clientState;

    private readonly UiFlatRowClickState _nearbyRowClickState = new();
    private bool _playersExpanded = true;
    private bool _syncshellsExpanded = true;
    private bool _temporaryExpanded = true;
    private IReadOnlyList<PairUiEntry> _temporaryPairs = [];
    private int _temporaryPairStateVersion = -1;
    private Action<LightFinderPlayer, int>? _drawNearbyPlayerRow;
    private Action<LightFinderNearbySyncshell, int>? _drawNearbySyncshellRow;
    private Action<PairUiEntry, int>? _drawTemporaryPairRow;
    private int _currentListCount;

    public LightFinderPanel(
        LightlessMediator mediator,
        LightFinderService lightFinderService,
        LightFinderSyncshellService syncshellService,
        LightlessConfigService configService,
        LightFinderPlayerService playerService,
        LightFinderPlayerRowRenderer playerRowRenderer,
        LightFinderSyncshellRowRenderer syncshellRowRenderer,
        PairUiEntryFactory pairUiEntryFactory,
        PairUiEntryRowRenderer pairRowRenderer,
        PairUiService pairUiService,
        UiSharedService uiSharedService,
        CommunityBoardPromotionUi communityBoardPromotion,
        ApiConnectionSessionSource sessions,
        IClientState clientState)
    {
        _lightFinderService = lightFinderService;
        _syncshellService = syncshellService;
        _configService = configService;
        _playerService = playerService;
        _playerRowRenderer = playerRowRenderer;
        _syncshellRowRenderer = syncshellRowRenderer;
        _pairUiEntryFactory = pairUiEntryFactory;
        _pairRowRenderer = pairRowRenderer;
        _pairUiService = pairUiService;
        _uiSharedService = uiSharedService;
        _mediator = mediator;
        _communityBoardPromotion = communityBoardPromotion;
        _sessions = sessions;
        _clientState = clientState;
    }

    public void Open()
        => _syncshellService.RequestNearbyRefresh();

    public void Draw()
    {
        _communityBoardPromotion.Update();
        IReadOnlyList<LightFinderPlayer> players = [];
        IReadOnlyList<LightFinderNearbySyncshell> syncshells = [];
        IReadOnlyList<PairUiEntry> temporaryPairs = GetTemporaryPairs();
        if (_lightFinderService.IsBroadcasting)
        {
            players = _playerService.GetNearbyPlayers();
            syncshells = _syncshellService.GetNearbySyncshells();
        }

        DrawFeatureControls();
        ImGuiHelpers.ScaledDummy(6f);
        DrawNearbyToolbar();
        ImGuiHelpers.ScaledDummy(2f);
        DrawNearbyContent(players, syncshells, temporaryPairs);

        DrawSettingsPopup();
    }

    private void DrawFeatureControls()
    {
        float scale = ImGuiHelpers.GlobalScale;
        float availableWidth = ImGui.GetContentRegionAvail().X;
        float buttonHeight = 36f * scale;
        var cooldown = _lightFinderService.RemainingCooldown.GetValueOrDefault();
        bool lightFinderAvailable = _lightFinderService.IsLightFinderAvailable;
        bool lightFinderEnabled = _lightFinderService.IsBroadcasting;
        bool coolingDown = !lightFinderEnabled && cooldown > TimeSpan.Zero;

        int unseen = _communityBoardPromotion.UnseenCount;
        if (DrawFeatureButton(
            "community_board",
            FontAwesomeIcon.Bullhorn,
            "Community Board",
            unseen > 0,
            false,
            new Vector2(availableWidth, 32f * scale),
            unseen > 0 ? $"{unseen} NEW" : "OPEN",
            UIColors.Get("LightlessPurpleActive")))
        {
            _communityBoardPromotion.Open();
        }
        _communityBoardPromotion.DrawTooltip(
            "community_board_lightfinder",
            ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem));

        DrawSyncshellBroadcastButton();

        if (DrawFeatureButton(
            "lightfinder",
            FontAwesomeIcon.Compass,
            "Lightfinder",
            lightFinderEnabled,
            !lightFinderAvailable || coolingDown,
            new Vector2(availableWidth, buttonHeight)))
        {
            _lightFinderService.ToggleBroadcast();
        }

        UiSharedService.AttachToolTip(!lightFinderAvailable
            ? "Lightfinder is not available on this server."
            : coolingDown ? $"Lightfinder can be enabled again in {Math.Ceiling(cooldown.TotalSeconds)} seconds."
            : "Enable or disable Lightfinder.");

        DrawTemporarySyncControls(new Vector2((availableWidth - ImGui.GetStyle().ItemSpacing.X) * 0.5f, buttonHeight));
    }

    private void DrawTemporarySyncControls(Vector2 buttonSize)
    {
        var config = _configService.Current;
        bool partyClicked = DrawFeatureButton("party_sync", FontAwesomeIcon.Users, "Party Sync", config.PartySyncEnabled, false, buttonSize);
        UiSharedService.AttachToolTip("Enable or disable Party Sync.");

        bool serverSupportsNearbySync = _sessions.Current?.GetTemporarySyncCapability(TemporarySyncSource.Nearby) is not null;
        bool nearbyEnabled = config.NearbySyncEnabled;
        ImGui.SameLine();
        bool nearbyClicked = DrawFeatureButton("nearby_sync", FontAwesomeIcon.MapMarkerAlt, UiSharedService.WorldSyncLabel,
            nearbyEnabled && serverSupportsNearbySync, !serverSupportsNearbySync && !nearbyEnabled, buttonSize,
            serverSupportsNearbySync ? null : "--");
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            UiSharedService.DrawLightlessTooltipText(GetNearbySyncTooltip(serverSupportsNearbySync, nearbyEnabled));

        if (nearbyClicked && !nearbyEnabled)
            ImGui.OpenPopup(NearbySyncConfirmationId);

        bool enableConfirmed = DrawNearbySyncConfirmation(serverSupportsNearbySync);
        if (enableConfirmed || (nearbyClicked && nearbyEnabled))
            config.NearbySyncEnabled = enableConfirmed;
        if (partyClicked)
            config.PartySyncEnabled = !config.PartySyncEnabled;
        if (partyClicked || config.NearbySyncEnabled != nearbyEnabled)
            _configService.Save();
    }

    private string GetNearbySyncTooltip(bool serverSupportsNearbySync, bool nearbyEnabled)
    {
        if (!serverSupportsNearbySync)
            return nearbyEnabled ? NearbySyncUnavailable + " Click to turn it off." : NearbySyncUnavailable;

        if (!nearbyEnabled)
            return $"Click to enable {UiSharedService.WorldSyncLabel}.";

        uint territory = _clientState.TerritoryType;
        return NearbySyncTerritories.IsSupported(territory)
            ? $"{UiSharedService.WorldSyncLabel} is on. You can sync with other players who have it on when you can see each other."
            : $"{UiSharedService.WorldSyncLabel} is on. Pairing is paused in this area.";
    }

    private static bool DrawNearbySyncConfirmation(bool available)
    {
        if (!ImGui.IsPopupOpen(NearbySyncConfirmationId))
            return false;

        float scale = ImGuiHelpers.GlobalScale;
        ImGui.SetNextWindowPos(ImGui.GetMainViewport().GetCenter(), ImGuiCond.Appearing, new Vector2(0.5f));
        ImGui.SetNextWindowSize(new Vector2(380f * scale, 0f));
        using var style = new PopupStyle(PopupLayout.Form);
        using var popup = ImRaii.PopupModal(NearbySyncConfirmationId,
            UiSharedService.PopupWindowFlags | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar);
        if (!popup)
            return false;

        PopupRenderer.DrawHeader(FontAwesomeIcon.MapMarkerAlt, NearbySyncEnableLabel + "?");
        UiSharedService.TextWrapped($"Follow the Lightless Guidelines when using {UiSharedService.WorldSyncLabel}.");
        var warning = UIColors.Get("LightlessYellow");
        InfoCallout.Draw(NearbySyncWarning, warning,
            styleOverride: new InfoCalloutStyle { TextColor = warning, BorderAlpha = 0.24f });
        if (PopupRenderer.ActionButton(FontAwesomeIcon.BookOpen, "Read the Guidelines here", ImGui.GetContentRegionAvail().X))
            Util.OpenLink(UiSharedService.SyncGuidelinesUrl);

        ImGui.Separator();
        float actionWidth = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f;
        bool cancelled = PopupRenderer.ActionButton(FontAwesomeIcon.Times, "Cancel", actionWidth);
        ImGui.SetItemDefaultFocus();
        ImGui.SameLine();
        bool confirmed;
        using (ImRaii.Disabled(!available))
            confirmed = PopupRenderer.ActionButton(FontAwesomeIcon.Check, NearbySyncEnableLabel, actionWidth, primary: true);
        if (!available)
            UiSharedService.AttachToolTip(NearbySyncUnavailable);
        if (cancelled || confirmed)
            ImGui.CloseCurrentPopup();

        return confirmed;
    }

    private void DrawSyncshellBroadcastButton()
    {
        var selectedGid = _configService.Current.SelectedFinderSyncshell;
        var broadcastState = _lightFinderService.State;
        var desired = broadcastState.Desired;
        var automatic = broadcastState.Automatic;
        var estateOwnsBroadcast = automatic is not null;
        var currentSyncshellGid = broadcastState.Current.Enabled
            ? broadcastState.Current.ActiveGid
            : null;
        var syncshellTransitioning = !estateOwnsBroadcast
            && !broadcastState.IsSettled
            && (currentSyncshellGid is not null || desired.Gid is not null);
        var estateControlsTarget = estateOwnsBroadcast
            && desired is { Enabled: true, Gid: not null };
        var estateBroadcastActive = estateControlsTarget
            && broadcastState.IsSettled;
        var estateTakeoverReady = broadcastState.Current.Known;
        var displayedGid = estateOwnsBroadcast
            ? automatic!.Gid
            : syncshellTransitioning ? desired.Gid ?? currentSyncshellGid : selectedGid;
        var options = _syncshellService.Options;
        var hasAvailableSyncshell = options.Any(option => option.Gid is not null && option.Available);
        var displayedOption = options.FirstOrDefault(option =>
            string.Equals(option.Gid, displayedGid, StringComparison.Ordinal));
        var configuredOption = options.FirstOrDefault(option =>
            string.Equals(option.Gid, selectedGid, StringComparison.Ordinal));
        var displayedAvailable = displayedOption.Gid is not null && displayedOption.Available;
        var configuredAvailable = configuredOption.Gid is not null && configuredOption.Available;
        var configuredEnabled = _configService.Current.SyncshellFinderEnabled;
        var enabled = estateOwnsBroadcast
            ? estateBroadcastActive
            : currentSyncshellGid is not null || configuredEnabled;
        var broadcastDisabled = estateOwnsBroadcast
            ? !estateTakeoverReady
            : syncshellTransitioning || (!configuredEnabled && !configuredAvailable);
        var label = displayedAvailable
            ? $"Broadcast: {displayedOption.Label}"
            : estateOwnsBroadcast || syncshellTransitioning
                ? $"Broadcast: {displayedGid}"
                : hasAvailableSyncshell ? "Choose Syncshell" : "No Syncshell Available";
        var state = estateBroadcastActive
            ? "AUTO (ESTATE)"
            : estateOwnsBroadcast ? "AUTO..."
            : syncshellTransitioning
                ? desired.Gid is null ? "STOPPING..." : "UPDATING..."
            : broadcastDisabled ? (hasAvailableSyncshell ? "SET UP" : "--") : null;
        if (DrawFeatureButton(
            "syncshell_broadcast",
            FontAwesomeIcon.BroadcastTower,
            label,
            enabled,
            broadcastDisabled,
            new Vector2(ImGui.GetContentRegionAvail().X, 32f * ImGuiHelpers.GlobalScale),
            state))
        {
            if (estateOwnsBroadcast)
            {
                _syncshellService.SetBroadcastingEnabled(false);
                _lightFinderService.TakeManualControl();
            }
            else
            {
                _syncshellService.SetBroadcastingEnabled(!configuredEnabled);
            }
        }
        if (estateOwnsBroadcast)
        {
            var shellName = displayedAvailable ? displayedOption.Label : displayedGid ?? "the estate Syncshell";
            UiSharedService.AttachToolTip(
                !estateTakeoverReady
                    ? "Waiting for the current Lightfinder state before manual control is available."
                    : estateBroadcastActive
                    ? $"Automatically broadcasting {shellName} for the registered estate. Click to take manual control and stop Syncshell broadcasting."
                    : $"Reconciling automatic estate broadcast {shellName}. Click to take manual control instead.");
        }
        else if (syncshellTransitioning)
        {
            var shellName = displayedAvailable ? displayedOption.Label : displayedGid ?? "the current Syncshell";
            UiSharedService.AttachToolTip(desired.Gid is null
                ? $"Stopping the automatic {shellName} broadcast and retrying if needed."
                : $"Updating the current {shellName} broadcast and retrying if needed.");
        }
        else if (configuredAvailable)
        {
            UiSharedService.AttachToolTip($"Enable or disable broadcasting for {configuredOption.Label}. Use settings below to change the Syncshell.");
        }
        else if (configuredEnabled)
        {
            UiSharedService.AttachToolTip("The selected Syncshell is unavailable. Disable broadcasting or use settings below to choose another.");
        }
        else if (hasAvailableSyncshell)
        {
            UiSharedService.AttachToolTip("Choose a Syncshell from settings below before enabling broadcasting.");
        }
        else
        {
            UiSharedService.AttachToolTip("No owned or moderated Syncshells are available. Use settings below to refresh.");
        }
    }

    private static bool DrawFeatureButton(
        string id,
        FontAwesomeIcon icon,
        string label,
        bool enabled,
        bool disabled,
        Vector2 size,
        string? stateOverride = null,
        Vector4? accentOverride = null)
    {
        using var buttonId = ImRaii.PushId(id);
        using var disabledScope = ImRaii.Disabled(disabled);
        ImGui.InvisibleButton("##feature", size);

        bool clicked = ImGui.IsItemClicked();
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        Vector2 min = ImGui.GetItemRectMin();
        Vector2 max = ImGui.GetItemRectMax();
        float scale = ImGuiHelpers.GlobalScale;
        float rounding = 5f * scale;
        var accent = accentOverride ?? (enabled ? UIColors.Get("LightlessGreen") : UIColors.Get("LightlessPurple"));
        float alpha = disabled ? 0.16f : hovered ? 0.42f : enabled ? 0.34f : 0.22f;
        var left = accent.WithAlpha(alpha * 0.45f);
        var right = accent.WithAlpha(alpha);
        var drawList = ImGui.GetWindowDrawList();

        drawList.AddRectFilled(min, max, ImGui.GetColorU32(left), rounding);
        Vector2 inset = new(1f * scale);
        drawList.AddRectFilledMultiColor(
            min + inset,
            max - inset,
            ImGui.GetColorU32(left),
            ImGui.GetColorU32(right),
            ImGui.GetColorU32(right),
            ImGui.GetColorU32(left));
        drawList.AddRect(min, max, ImGui.GetColorU32(accent.WithAlpha(enabled ? 0.9f : 0.45f)), rounding, ImDrawFlags.None, 1f * scale);

        string iconText = icon.ToIconString();
        Vector2 iconSize;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            iconSize = ImGui.CalcTextSize(iconText);
            drawList.AddText(
                new Vector2(min.X + (10f * scale), min.Y + ((size.Y - iconSize.Y) * 0.5f)),
                ImGui.GetColorU32(disabled ? ImGuiColors.DalamudGrey : accent),
                iconText);
        }

        string state = stateOverride ?? (enabled ? "ON" : "OFF");
        Vector2 stateSize = ImGui.CalcTextSize(state);
        float textStart = min.X + (34f * scale);
        float labelMaxWidth = MathF.Max(1f, max.X - stateSize.X - (18f * scale) - textStart);
        string visibleLabel = UiText.ClipToWidth(label, labelMaxWidth);
        Vector2 labelSize = ImGui.CalcTextSize(visibleLabel);
        drawList.AddText(
            new Vector2(textStart, min.Y + ((size.Y - labelSize.Y) * 0.5f)),
            ImGui.GetColorU32(disabled ? ImGuiColors.DalamudGrey : ImGui.GetStyle().Colors[(int)ImGuiCol.Text]),
            visibleLabel);
        drawList.AddText(
            new Vector2(max.X - stateSize.X - (10f * scale), min.Y + ((size.Y - stateSize.Y) * 0.5f)),
            ImGui.GetColorU32(accentOverride ?? (enabled ? UIColors.Get("LightlessGreen") : ImGuiColors.DalamudGrey)),
            state);

        return clicked && !disabled;
    }

    private void DrawNearbyToolbar()
    {
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (6f * ImGuiHelpers.GlobalScale));
        ImGui.AlignTextToFramePadding();
        _uiSharedService.IconText(FontAwesomeIcon.Compass, UIColors.Get("LightlessPurple"));
        ImGui.SameLine();
        ImGui.TextUnformatted("Nearby");

        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float settingsWidth = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Cog).X;
        float infoWidth = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.InfoCircle).X;
        float right = ImGui.GetWindowContentRegionMin().X + UiSharedService.GetWindowContentRegionWidth();
        right -= infoWidth;
        _ = UiRowActionButton.DrawHighlightedIcon(
            _uiSharedService,
            FontAwesomeIcon.InfoCircle,
            right,
            RowInputHoverFlags,
            out bool informationHovered);

        DrawInformationTooltip(informationHovered);

        right -= spacing + settingsWidth;
        if (UiRowActionButton.DrawHighlightedIcon(
            _uiSharedService,
            FontAwesomeIcon.Cog,
            right,
            RowInputHoverFlags,
            out _))
        {
            ImGui.OpenPopup(SettingsPopupId);
        }
        UiSharedService.AttachToolTip("Open Lightfinder settings.");

        ImGuiHelpers.ScaledDummy(2f);
        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple").WithAlpha(0.55f));
    }

    private void DrawSettingsPopup()
    {
        float scale = ImGuiHelpers.GlobalScale;
        ImGui.SetNextWindowSize(new Vector2(300f * scale, 0f), ImGuiCond.Appearing);
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10f, 8f) * scale);
        using var popup = ImRaii.Popup(SettingsPopupId, UiSharedService.PopupWindowFlags | ImGuiWindowFlags.AlwaysAutoResize);
        if (!popup)
        {
            return;
        }

        ImGui.AlignTextToFramePadding();
        _uiSharedService.IconText(FontAwesomeIcon.BroadcastTower, UIColors.Get("LightlessPurpleActive"));
        ImGui.SameLine();
        _uiSharedService.MediumText("Syncshell Broadcasting", ImGuiColors.DalamudWhite);

        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float actionWidth = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Sync).X
            + spacing
            + _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Cog).X;
        float actionsX = ImGui.GetWindowContentRegionMin().X + UiSharedService.GetWindowContentRegionWidth() - actionWidth;
        ImGui.SameLine(actionsX);
        if (_uiSharedService.IconButton(FontAwesomeIcon.Sync))
        {
            _syncshellService.Refresh();
        }
        UiSharedService.AttachToolTip("Refresh nearby and owned Syncshells.");

        ImGui.SameLine(0f, spacing);
        if (_uiSharedService.IconButton(FontAwesomeIcon.Cog))
        {
            _mediator.Publish(new OpenLightfinderSettingsMessage());
            ImGui.CloseCurrentPopup();
        }
        UiSharedService.AttachToolTip("Open the full Lightfinder settings page.");

        ImGuiHelpers.ScaledDummy(2f);
        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple").WithAlpha(0.4f));
        ImGuiHelpers.ScaledDummy(2f);

        var enabled = _configService.Current.SyncshellFinderEnabled;
        var selectedGid = _configService.Current.SelectedFinderSyncshell;
        var estateControlsTarget = _lightFinderService.State.Automatic is not null;
        var selectedAvailable = _syncshellService.Options.Any(option =>
            option.Gid is not null
            && option.Available
            && string.Equals(option.Gid, selectedGid, StringComparison.Ordinal));
        using (ImRaii.Disabled(estateControlsTarget || (!enabled && !selectedAvailable)))
        {
            if (UiSharedService.ToggleSwitch("Enable Syncshell broadcasting", ref enabled))
            {
                _syncshellService.SetBroadcastingEnabled(enabled);
            }
        }
        UiSharedService.AttachToolTip(estateControlsTarget
            ? "The matched estate currently controls Syncshell broadcasting. Use the main Broadcast row to take manual control."
            : selectedAvailable
                ? "Advertise the selected Syncshell to nearby Lightfinder users."
                : "Select an available Syncshell below before enabling broadcasting.");

        ImGuiHelpers.ScaledDummy(4f);
        ImGui.TextColored(ImGuiColors.DalamudGrey, "Syncshell to broadcast");
        DrawSyncshellSelector();
    }

    private void DrawInformationTooltip(bool hovered)
    {
        if (!_uiSharedService.LightlessTooltipReady(InformationTooltipId, hovered, 0.1f))
        {
            return;
        }

        UiSharedService.DrawLightlessTooltip(
            DrawInformationTooltipContent,
            unscaledFixedWidth: 455f);
    }

    private void DrawInformationTooltipContent()
    {
        float scale = ImGuiHelpers.GlobalScale;
        using var spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(4f, 4f) * scale);

        DrawInformationSection(
            "What is Lightfinder?",
            "Lightfinder lets other Lightless users know you use Lightless. While enabled, you and others can discover each other nearby and see a Lightfinder nameplate label.",
            topSpacing: false);

        DrawInformationSection(
            "Pairing",
            "Pairing can be initiated from the nearby player list or the right click context menu on another player. The process requires mutual confirmation from both users.");

        _uiSharedService.DrawNoteLine("", UIColors.Get("LightlessGreen"),
            new SeStringUtils.RichTextEntry("If Lightfinder is "),
            new SeStringUtils.RichTextEntry("ENABLED", UIColors.Get("LightlessGreen"), true),
            new SeStringUtils.RichTextEntry(", the receiving user will be notified about pair requests."));
        _uiSharedService.DrawNoteLine("", UIColors.Get("DimRed"),
            new SeStringUtils.RichTextEntry("If Lightfinder is "),
            new SeStringUtils.RichTextEntry("DISABLED", UIColors.Get("DimRed"), true),
            new SeStringUtils.RichTextEntry(", pair requests will not be visible to the recipient."));

        DrawInformationSection("Privacy", string.Empty);
        _uiSharedService.DrawNoteLine("! ", UIColors.Get("LightlessYellow"),
            new SeStringUtils.RichTextEntry("Lightfinder is entirely "),
            new SeStringUtils.RichTextEntry("opt in", UIColors.Get("LightlessYellow"), true),
            new SeStringUtils.RichTextEntry(" and does not share personal data with other users."));
        DrawInformationParagraph("All identifying information remains private to the server. Use Lightfinder when you are comfortable being visible to other users.");

        DrawInformationSection(
            "Syncshell Broadcasting",
            "You can optionally broadcast one Syncshell you own or moderate to nearby Lightfinder users. Toggle it from the button above; use the settings button beside this tooltip to choose which Syncshell is advertised.");

        DrawInformationSection(
            "Party Sync",
            "Party Sync is separate from Lightfinder. It temporarily syncs party or alliance members who also opt in, uses the normal individual permission controls, and ends when the shared party no longer applies.");

        DrawInformationSection(
            UiSharedService.WorldSyncLabel,
            "Turn this on to temporarily sync with nearby players who have it on as well. "
            + "It works across the open world and in duties. Housing wards and interiors are excluded. You'll pair when you can see each other's characters in the same area, World, and instance. "
            + "The pairing expires if either of you drops out of view, leaves the area, or turns this off.",
            bottomSpacing: false);
    }

    private void DrawInformationSection(string heading, string body, bool topSpacing = true, bool bottomSpacing = true)
    {
        if (topSpacing)
        {
            ImGuiHelpers.ScaledDummy(6f);
        }

        _uiSharedService.MediumText(heading, UIColors.Get("PairBlue"));
        if (!string.IsNullOrEmpty(body))
        {
            DrawInformationParagraph(body);
        }

        if (bottomSpacing)
        {
            ImGuiHelpers.ScaledDummy(2f);
        }
    }

    private static void DrawInformationParagraph(string text)
    {
        ImGui.PushTextWrapPos();
        ImGui.TextColored(ImGuiColors.DalamudGrey, text);
        ImGui.PopTextWrapPos();
    }

    private void DrawSyncshellSelector()
    {
        var selectedGid = _configService.Current.SelectedFinderSyncshell;
        var options = _syncshellService.Options;
        var hasAvailableSyncshell = options.Any(option => option.Gid is not null && option.Available);
        var preview = hasAvailableSyncshell
            ? options.FirstOrDefault(option => string.Equals(option.Gid, selectedGid, StringComparison.Ordinal)).Label
                ?? "Select a Syncshell..."
            : "None Available";

        using var disabled = ImRaii.Disabled(!hasAvailableSyncshell);
        ImGui.SetNextItemWidth(-1f);
        using var combo = ImRaii.Combo("##lightfinder_syncshell", preview);
        if (!combo)
        {
            return;
        }

        foreach (LightFinderSyncshellOption option in options)
        {
            var selected = string.Equals(option.Gid, selectedGid, StringComparison.Ordinal);
            using var unavailable = ImRaii.Disabled(!option.Available);
            if (ImGui.Selectable(option.Label, selected))
            {
                _syncshellService.SelectSyncshell(option.Gid);
            }

            if (!option.Available)
            {
                UiSharedService.AttachToolTip("This Syncshell is not available on the current service.");
            }

            if (selected)
            {
                ImGui.SetItemDefaultFocus();
            }
        }
    }

    private void DrawNearbyContent(
        IReadOnlyList<LightFinderPlayer> players,
        IReadOnlyList<LightFinderNearbySyncshell> syncshells,
        IReadOnlyList<PairUiEntry> temporaryPairs)
    {
        using var content = ImRaii.Child("nearby_content", new Vector2(-1f, -1f), false);
        if (!content)
        {
            return;
        }

        _nearbyRowClickState.ResetIfIdle();
        DrawNearbySectionHeader("players", FontAwesomeIcon.User, "Nearby Players", players.Count, ref _playersExpanded);
        if (_playersExpanded)
        {
            DrawNearbyPlayers(players);
        }

        DrawNearbySectionHeader("syncshells", FontAwesomeIcon.UsersRectangle, "Nearby Syncshells", syncshells.Count, ref _syncshellsExpanded);
        if (_syncshellsExpanded)
        {
            DrawNearbySyncshells(syncshells);
        }

        DrawNearbySectionHeader("temporary", FontAwesomeIcon.Clock, "Temporary", temporaryPairs.Count, ref _temporaryExpanded);
        if (_temporaryExpanded)
        {
            DrawTemporaryPairs(temporaryPairs);
        }
    }

    private void DrawNearbySectionHeader(
        string id,
        FontAwesomeIcon icon,
        string label,
        int count,
        ref bool expanded)
    {
        using var rowId = ImRaii.PushId(id);
        float stride = GetNearbyRowStride();
        UiFlatRowFrame frame = UiFlatRow.Begin(
            id,
            UiFlatRowOptions.Current(ImGui.GetFrameHeight(), stride) with
            {
                DrawSeparator = true,
                SeparatorOffsetY = ImGui.GetStyle().ItemSpacing.Y * 0.5f,
            });

        RegisterNearbyRowHighlight(frame);
        ImGui.AlignTextToFramePadding();
        _uiSharedService.IconText(expanded ? FontAwesomeIcon.CaretDown : FontAwesomeIcon.CaretRight);
        ImGui.SameLine();
        _uiSharedService.IconText(icon);
        ImGui.SameLine();
        ImGui.TextUnformatted($"[{count}] {label}");
        UiFlatRow.End(frame);

        if (frame.Hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            expanded = !expanded;
        }
    }

    private void DrawNearbyPlayers(IReadOnlyList<LightFinderPlayer> players)
    {
        if (!_lightFinderService.IsBroadcasting)
        {
            DrawEmptyRow("players_empty", "Enable Lightfinder to discover nearby players.");
            return;
        }

        if (players.Count == 0)
        {
            DrawEmptyRow("players_empty", "No nearby Lightfinder players found.");
            return;
        }

        _currentListCount = players.Count;
        UiVirtualList.Draw(
            players,
            UiVirtualListOptions.Rows(GetNearbyRowStride()),
            _drawNearbyPlayerRow ??= DrawNearbyPlayerRow);
    }

    private void DrawNearbyPlayerRow(LightFinderPlayer player, int index)
    {
        using var id = ImRaii.PushId(player.HashedCid);
        UiFlatRowFrame frame = BeginNearbyRow(player.HashedCid, index + 1 == _currentListCount);
        bool suppressRowClick = false;

        _playerRowRenderer.Draw(player, RowInputHoverFlags, ref suppressRowClick);

        if (_nearbyRowClickState.End(frame, suppressRowClick) || UiFlatRow.IsMiddleClicked(frame, suppressRowClick))
        {
            _ = _playerService.OpenProfileAsync(player);
        }

        UiFlatRow.AttachTooltip(_uiSharedService, "nearby_player_profile", frame, suppressRowClick, "Click or middle click to open the player's profile.");
    }

    private void DrawNearbySyncshells(IReadOnlyList<LightFinderNearbySyncshell> syncshells)
    {
        if (!_lightFinderService.IsBroadcasting)
        {
            DrawEmptyRow("syncshells_empty", "Enable Lightfinder to discover nearby Syncshells.");
            return;
        }

        if (syncshells.Count == 0)
        {
            DrawEmptyRow("syncshells_empty", "No nearby Syncshells found.");
            return;
        }

        UiVirtualList.Draw(
            syncshells,
            UiVirtualListOptions.Rows(LightFinderSyncshellCardRenderer.GetStride()),
            _drawNearbySyncshellRow ??= DrawNearbySyncshellRow);
    }

    private void DrawNearbySyncshellRow(LightFinderNearbySyncshell entry, int _)
    {
        using var id = ImRaii.PushId(entry.Shell.Group.GID);
        UiFlatRowFrame frame = BeginNearbySyncshellCard(entry.Shell.Group.GID);
        bool suppressRowClick = false;

        _syncshellRowRenderer.DrawCard(entry, frame, RowInputHoverFlags, ref suppressRowClick);
        if (_nearbyRowClickState.End(frame, suppressRowClick) || UiFlatRow.IsMiddleClicked(frame, suppressRowClick))
        {
            _syncshellRowRenderer.OpenProfile(entry);
        }

        UiFlatRow.AttachTooltip(
            _uiSharedService,
            "nearby_syncshell_profile",
            frame,
            suppressRowClick,
            _syncshellRowRenderer.GetProfileTooltip(entry));
    }

    private static UiFlatRowFrame BeginNearbySyncshellCard(string id)
    {
        float scale = ImGuiHelpers.GlobalScale;
        return UiFlatRow.Begin(
            id,
            UiFlatRowOptions.Current(
                LightFinderSyncshellCardRenderer.GetHeight(),
                LightFinderSyncshellCardRenderer.GetStride()) with
            {
                Indent = 20f * scale,
            });
    }

    private void DrawTemporaryPairs(IReadOnlyList<PairUiEntry> pairs)
    {
        if (pairs.Count == 0)
        {
            DrawEmptyRow("temporary_empty", "No active Temporary Sync pairs.");
            return;
        }

        _currentListCount = pairs.Count;
        UiVirtualList.Draw(
            pairs,
            UiVirtualListOptions.Rows(GetNearbyRowStride()),
            _drawTemporaryPairRow ??= DrawTemporaryPairRow);
    }

    private void DrawTemporaryPairRow(PairUiEntry entry, int index)
    {
        using var id = ImRaii.PushId(entry.Ident.UserId);
        UiFlatRowFrame frame = BeginNearbyRow(entry.Ident.UserId, index + 1 == _currentListCount);
        bool suppressRowClick = false;

        _pairRowRenderer.Draw(entry, RowInputHoverFlags, ref suppressRowClick);
        if (_nearbyRowClickState.End(frame, suppressRowClick) || UiFlatRow.IsMiddleClicked(frame, suppressRowClick))
        {
            _pairRowRenderer.OpenProfile(entry);
        }

        UiFlatRow.AttachTooltip(_uiSharedService, "temporary_pair_profile", frame, suppressRowClick, "Click or middle click to open the player's profile.");
    }

    private IReadOnlyList<PairUiEntry> GetTemporaryPairs()
    {
        int pairStateVersion = _pairUiService.PairStateVersion;
        if (pairStateVersion == _temporaryPairStateVersion)
        {
            return _temporaryPairs;
        }

        _temporaryPairs = _pairUiEntryFactory
            .GetEntries(
                _pairUiService.GetSnapshot(),
                new PairUiEntryBuildOptions(false, IncludePairContext: false),
                static pair => pair.IsTemporaryOnly)
            .OrderBy(
                static entry => string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.AliasOrUid : entry.DisplayName,
                StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _temporaryPairStateVersion = pairStateVersion;
        return _temporaryPairs;
    }

    private UiFlatRowFrame BeginNearbyRow(string id, bool drawSeparator)
    {
        float scale = ImGuiHelpers.GlobalScale;
        UiFlatRowFrame frame = UiFlatRow.Begin(
            id,
            UiFlatRowOptions.Current(ImGui.GetFrameHeight(), GetNearbyRowStride()) with
            {
                Indent = 20f * scale,
                DrawSeparator = drawSeparator,
                SeparatorIndent = 20f * scale,
                SeparatorOffsetY = ImGui.GetStyle().ItemSpacing.Y * 0.5f,
            });
        RegisterNearbyRowHighlight(frame);
        return frame;
    }

    private static void RegisterNearbyRowHighlight(UiFlatRowFrame frame)
    {
        if (frame.Hovered)
        {
            Selune.RegisterHighlight(frame.Min, frame.Max, spanFullWidth: true);
        }
    }

    private static void DrawEmptyRow(string id, string message)
    {
        float scale = ImGuiHelpers.GlobalScale;
        UiFlatRowFrame frame = UiFlatRow.Begin(
            id,
            UiFlatRowOptions.Current(ImGui.GetFrameHeight(), GetNearbyRowStride()) with { Indent = 20f * scale });
        ImGui.AlignTextToFramePadding();
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
        {
            float width = MathF.Max(1f, UiSharedService.GetWindowContentRegionWidth() - (20f * scale));
            ImGui.TextUnformatted(UiText.ClipToWidth(message, width));
        }
        UiFlatRow.End(frame);
    }

    private static float GetNearbyRowStride()
        => ImGui.GetFrameHeightWithSpacing() + MathF.Max(1f, ImGuiHelpers.GlobalScale);
}
