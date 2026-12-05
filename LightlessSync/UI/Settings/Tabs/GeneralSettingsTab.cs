using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Factories;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.UI.Models;
using LightlessSync.UI.Style;
using LightlessSync.UtilsEnum.Enum;
using System.Numerics;

namespace LightlessSync.UI.Settings.Tabs;

public sealed partial class GeneralSettingsTab
{
    private readonly SettingsContext _ctx;
    private static readonly LightlessConfig _defaultConfig = new();
    private static readonly SettingsGridTableStyle _settingsColorTableStyle = new()
    {
        BackdropFill = new Vector4(0f, 0f, 0f, 0f),
        GridStep = 8f,
        PaddingX = 6f,
        PaddingY = 1f,
        CellInsetX = 1f,
        CellInsetY = 1f,
        Rounding = 0f,
        BodyAccentMix = 0.08f,
        HeaderAccentMix = 0.18f,
        BackdropGridAlpha = 0.13f,
        MinBodyHeight = 24f,
        MinHeaderHeight = 24f,
    };

    // Navigation state
    private readonly string[] _generalTreeNavOrder =
    [
        "Import & Export",
        "Popup & Auto Fill",
        "Behavior",
        "Lightfinder",
        "Pair List",
        "Blacklist",
        "Profiles",
        "Colors",
        "Server Info Bar",
        "Nameplate",
        "Animation & Bones",
        "Shaders"
    ];
    private static readonly (AnimationValidationMode Mode, string Label, string Detail)[] _animationValidationOptions =
    [
        (AnimationValidationMode.Off, "Off", "No validation. No performance impact. Maximum crashes."),
        (AnimationValidationMode.Validate, "Validate", "Block animations that aren't compatible with the target skeleton. Minimal performance impact."),
        (AnimationValidationMode.Repair, "Repair", "Attempt to repair invalid animations by rebuilding them to fit the target skeleton. Moderate performance impact, but allows you to still see animations that would otherwise be blocked."),
    ];

    // Lightfinder state
    private string _lightfinderIconInput = string.Empty;
    private bool _lightfinderIconInputInitialized = false;
    private int _lightfinderIconPresetIndex = -1;
    private static readonly (string Label, SeIconChar Icon)[] LightfinderIconPresets =
    [
        ("Link Marker", SeIconChar.LinkMarker), ("Hyadelyn", SeIconChar.Hyadelyn), ("Gil", SeIconChar.Gil),
        ("Quest Sync", SeIconChar.QuestSync), ("Glamoured", SeIconChar.Glamoured),
        ("Glamoured (Dyed)", SeIconChar.GlamouredDyed), ("Auto-Translate Open", SeIconChar.AutoTranslateOpen),
        ("Auto-Translate Close", SeIconChar.AutoTranslateClose), ("Boxed Star", SeIconChar.BoxedStar),
        ("Boxed Plus", SeIconChar.BoxedPlus)
    ];

    // Blacklist state
    private bool _blacklistAddInFlight;
    private string _blacklistUidInput = string.Empty;

    // Notes state
    private bool? _notesSuccessfullyApplied = null;
    private bool _overwriteExistingLabels = false;

    private string? _scrollTarget = null;

    public GeneralSettingsTab(SettingsContext ctx)
    {
        _ctx = ctx;
    }

    internal static string GetSearchSectionKeywords(string sectionKey)
        => sectionKey switch
        {
            "Import & Export" => "notes clipboard user notes export import",
            "Popup & Auto Fill" => "popup auto fill autofill notes player character names",
            "Behavior" => "window ui hidden gpose particles right click context menu dtr tooltip sidebar panel backdrop readable",
            "Lightfinder" => "light finder broadcast nameplate indicator icon renderer connection dtr colors estate housing house apartment yard automatic syncshell venue notifications",
            "Pair List" => "pair list uid alias notes online visible sort display performance stats",
            "Blacklist" => "blacklist block blocked uid ignore hide",
            "Profiles" => "profiles profile collection automatic clear enable disable",
            "Colors" => "theme colors ui palette gradient accent overrides",
            "Server Info Bar" => "server info bar dtr online count connected service",
            "Nameplate" => "nameplate label colors alignment visibility text renderer",
            "Animation & Bones" => "animation bones skeleton validation validate repair crash invalid pap",
            "Shaders" => "shader shaders crash",
            _ => string.Empty,
        };

    internal static SettingsSearchTarget[] GetSearchTargets(string sectionKey)
        => sectionKey switch
        {
            "Import & Export" =>
            [
                SettingsSearchTarget.ForSection("Import & Export", "Export all your user notes to clipboard", "export backup notes clipboard user notes"),
                SettingsSearchTarget.ForSection("Import & Export", "Import notes from clipboard", "import restore notes clipboard user notes"),
                SettingsSearchTarget.ForSection("Import & Export", "Overwrite existing notes", "overwrite replace existing notes import"),
            ],
            "Popup & Auto Fill" =>
            [
                SettingsSearchTarget.ForSection("Popup & Auto Fill", "Open Notes Popup on user addition", "popup notes user addition pair added"),
                SettingsSearchTarget.ForSection("Popup & Auto Fill", "Automatically populate notes using player names", "auto fill autofill populate notes player character names"),
            ],
            "Behavior" =>
            [
                SettingsSearchTarget.ForSection("Behavior", "Show Lightless windows when game UI is hidden", "window hidden game ui gpose visibility"),
                SettingsSearchTarget.ForSection("Behavior", "Show Lightless windows in group pose", "gpose group pose window visibility"),
                SettingsSearchTarget.ForSection("Behavior", "Enable Particle Effects", "particles effects ui visuals"),
                SettingsSearchTarget.ForSection("Behavior", "Enable Game Right Click Menu Entries", "context menu right click game ui entries"),
                SettingsSearchTarget.ForSection("Behavior", "Show settings sidebar background panel", "settings sidebar panel background backdrop readable navigation dots box"),
                SettingsSearchTarget.ForSection("Behavior", "Show Community Board preview", "community board hover tooltip promotion preview posts"),
            ],
            "Lightfinder" =>
            [
                SettingsSearchTarget.ForSection("Lightfinder", "Auto-enable Lightfinder on server connection", "auto enable lightfinder reconnect server connection"),
                SettingsSearchTarget.ForCard("Automatic estate broadcasting", "Automatic estate broadcasting", "estate housing house apartment yard venue automatic syncshell broadcast"),
                SettingsSearchTarget.ForCard("Automatic estate broadcasting", "Notify when automatic estate broadcasting starts", "estate matched start notification"),
                SettingsSearchTarget.ForCard("Automatic estate broadcasting", "Notify when automatic estate broadcasting stops", "estate left stop notification"),
                SettingsSearchTarget.ForCard("Register current estate", "Register current estate", "current location house apartment yard syncshell mapping"),
                SettingsSearchTarget.ForCard("Register current estate", "Include yard", "outside plot outdoor estate gate"),
                SettingsSearchTarget.ForCard("Registered estates", "Registered estates", "estate shell mappings edit update remove delete"),
                SettingsSearchTarget.ForSection("Lightfinder", "Show nearby Lightfinder players in the main pair list", "nearby players main pair list folder"),
                SettingsSearchTarget.ForSection("Lightfinder", "Show nearby Lightfinder Syncshells in the main pair list", "nearby syncshells main pair list folder"),
                SettingsSearchTarget.ForSection("Lightfinder", "Lightfinder Nameplate Colors", "nameplate text outline color lightfinder"),
                SettingsSearchTarget.Create("Show Lightfinder status in Server info bar", "dtr nearby pending pair requests lightfinder status"),
                SettingsSearchTarget.Create("Color-code the Lightfinder info bar according to status", "dtr colors enabled disabled cooldown unavailable status"),
                SettingsSearchTarget.Create("Render mode", "nameplate label renderer native nativeui imgui overlay signature hook sig"),
                SettingsSearchTarget.Create("Manual label adjustments", "nameplate label offset scale position"),
                SettingsSearchTarget.Create("Automatically align with nameplate", "auto align nameplate label position"),
                SettingsSearchTarget.ForSection("Lightfinder", "Lightfinder label visibility", "own paired player labels no nameplate visible"),
                SettingsSearchTarget.ForSection("Lightfinder", "Lightfinder label text", "custom label text icon presets"),
                SettingsSearchTarget.Create("Show icon instead of text", "lightfinder icon nameplate text label"),
            ],
            "Pair List" =>
            [
                SettingsSearchTarget.ForSection("Pair List", "Group up all syncshells in one folder", "syncshell group folder pair list"),
                SettingsSearchTarget.ForSection("Pair List", "Show grouped syncshells in main screen/all syncshells", "syncshell group main screen all syncshells"),
                SettingsSearchTarget.Create("Show separate Visible group", "visible users group syncshells pair list"),
                SettingsSearchTarget.Create("Show separate Offline group", "offline users group syncshells pair list"),
                SettingsSearchTarget.Create("Show player name for visible players", "character name notes alias visible players"),
                SettingsSearchTarget.Create("Set visible pairs as focus targets when clicking the eye", "focus target visible pairs eye click"),
                SettingsSearchTarget.Create("Set visible pair icon to an green color", "green eye visible pair icon"),
                SettingsSearchTarget.Create("Show recent sound activity in pair list", "sound activity recent sorting audio pair list"),
            ],
            "Blacklist" =>
            [
                SettingsSearchTarget.ForSection("Blacklist", "Manually blacklist a UID", "blacklist block uid manual"),
                SettingsSearchTarget.ForSection("Blacklist", "Unblock blacklisted UID", "unblock remove blacklist uid"),
                SettingsSearchTarget.ForSection("Blacklist", "Blacklisted UID list", "blocked uid notes list"),
            ],
            "Profiles" =>
            [
                SettingsSearchTarget.Create("Show quick profiles on hover", "profiles hover profile quick portrait"),
                SettingsSearchTarget.Create("Quick profiles on the right", "profiles popout quick portrait right side layout"),
                SettingsSearchTarget.ForSection("Profiles", "Show profiles marked as NSFW", "profile nsfw show hidden"),
            ],
            "Colors" =>
            [
                SettingsSearchTarget.ForSection("Colors", "UI Theme Colors", "theme primary secondary color"),
                SettingsSearchTarget.ForSection("Colors", "Reset All Theme Colors", "reset theme colors defaults"),
                SettingsSearchTarget.Create("Use the redesign of the UI for Lightless client", "redesign theme ui colors"),
                SettingsSearchTarget.ForSection("Colors", "Main window header gradient opacity", "main window header gradient opacity transparency"),
                SettingsSearchTarget.Create("Toggle the colored UID's in pair list", "colored uid vanity pair list colors"),
                SettingsSearchTarget.ForSection("Colors", "Lightless Theme Overrides", "theme overrides spacing padding radius colors"),
            ],
            "Server Info Bar" =>
            [
                SettingsSearchTarget.ForSection("Server Info Bar", "Color-code the Server Info Bar entry according to status", "dtr server info bar color connection status"),
                SettingsSearchTarget.ForSection("Server Info Bar", "Default status color", "dtr connected color"),
                SettingsSearchTarget.ForSection("Server Info Bar", "Not Connected status color", "dtr disconnected color"),
                SettingsSearchTarget.ForSection("Server Info Bar", "Pairs in Range status color", "dtr visible pairs range color"),
                SettingsSearchTarget.Create("Display status and visible pair count in Server Info Bar", "dtr connection status visible pair count tooltip uid notes"),
            ],
            "Nameplate" =>
            [
                SettingsSearchTarget.Create("Override name color of visible paired players", "nameplate name color friend party override visible paired players"),
            ],
            "Animation & Bones" =>
            [
                SettingsSearchTarget.Create("Animation validation mode", "animation validation repair validate block invalid skeleton bones crash"),
            ],
            "Shaders" =>
            [
                SettingsSearchTarget.ForSection("Shaders", "Block characterlegacy.shpk", "shader characterlegacy shpk reshade crash block sync"),
            ],
            _ => [],
        };

    public void FocusSection(string label)
    {
        _scrollTarget = label;
    }

    public void Draw(ref string lastTab, string? unifiedSection = null)
    {
        if (!string.Equals(lastTab, "General", StringComparison.OrdinalIgnoreCase))
        {
            _notesSuccessfullyApplied = null;
        }

        lastTab = "General";
        DrawUnifiedSectionPage(unifiedSection);
    }

    private void DrawUnifiedSectionPage(string? unifiedSection)
    {
        var section = ResolveUnifiedSection(unifiedSection);
        var accent = GetUnifiedSectionColor(section);

        _ctx.DrawSearchHighlightHeader(section, section, accent);
        MarkAnchor(section);
        ImGui.Dummy(new Vector2(0f, 8f * ImGuiHelpers.GlobalScale));

        switch (section)
        {
            case "Import & Export":
                DrawImportExportSection(unifiedSection);
                break;
            case "Popup & Auto Fill":
                DrawPopupAutoFillSection(unifiedSection);
                break;
            case "Behavior":
                DrawBehaviorSection(unifiedSection);
                break;
            case "Lightfinder":
                DrawLightfinderSection(unifiedSection);
                break;
            case "Pair List":
                DrawPairListSection(unifiedSection);
                break;
            case "Blacklist":
                DrawBlacklistSection(unifiedSection);
                break;
            case "Profiles":
                DrawProfilesSection(unifiedSection);
                break;
            case "Colors":
                DrawColorsSection(unifiedSection);
                break;
            case "Server Info Bar":
                DrawServerInfoBarSection(unifiedSection);
                break;
            case "Nameplate":
                DrawNameplateSection(unifiedSection);
                break;
            case "Animation & Bones":
                DrawAnimationBonesSection(unifiedSection);
                break;
            case "Shaders":
                DrawShadersSection(unifiedSection);
                break;
        }
    }

    private void MarkAnchor(string label)
    {
        if (string.Equals(_scrollTarget, label, StringComparison.Ordinal))
        {
            ImGui.SetScrollHereY(0f);
            _scrollTarget = null;
        }
    }

    private string ResolveUnifiedSection(string? unifiedSection)
        => _generalTreeNavOrder.Contains(unifiedSection ?? string.Empty, StringComparer.Ordinal)
            ? unifiedSection!
            : _generalTreeNavOrder[0];

    private static Vector4 GetUnifiedSectionColor(string section)
        => section switch
        {
            "Colors" => UIColors.Get("LightlessYellow"),
            "Animation & Bones" => UIColors.Get("LightlessBlue"),
            "Shaders" => UIColors.Get("LightlessOrange"),
            _ => UIColors.Get("LightlessPurple"),
        };

    private GeneralSectionScope BeginGeneralSection(string label, string? unifiedSection = null)
        => new(string.Equals(ResolveUnifiedSection(unifiedSection), label, StringComparison.Ordinal));

    private void DrawImportExportSection(string? unifiedSection = null)
    {
        using var importExportSection = BeginGeneralSection("Import & Export", unifiedSection);
        if (importExportSection.Visible)
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.StickyNote, "Export all your user notes to clipboard"))
            {
                var snapshot = _ctx.PairUiService.GetSnapshot();
                ImGui.SetClipboardText(UiSharedService.GetNotes([.. snapshot.DirectPairs
                    .UnionBy(snapshot.GroupPairs.SelectMany(p => p.Value), p => p.UserData,
                        API.Data.Comparer.UserDataComparer.Instance)]));
            }

            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.FileImport, "Import notes from clipboard"))
            {
                _notesSuccessfullyApplied = null;
                var notes = ImGui.GetClipboardText();
                _notesSuccessfullyApplied = _ctx.UiShared.ApplyNotesFromClipboard(notes, _overwriteExistingLabels);
            }

            ImGui.SameLine();
            UiSharedService.ToggleSwitch("Overwrite existing notes", ref _overwriteExistingLabels);
            _ctx.UiShared.DrawHelpText(
                "If this option is selected all already existing notes for UIDs will be overwritten by the imported notes.");
            if (_notesSuccessfullyApplied.HasValue && _notesSuccessfullyApplied.Value)
            {
                UiSharedService.ColorTextWrapped("User Notes successfully imported", UIColors.Get("LightlessBlue"));
            }
            else if (_notesSuccessfullyApplied.HasValue && !_notesSuccessfullyApplied.Value)
            {
                UiSharedService.ColorTextWrapped(
                    "Attempt to import notes from clipboard failed. Check formatting and try again",
                    ImGuiColors.DalamudRed);
            }

            importExportSection.CloseWithSeparator(UIColors.Get("LightlessPurple"));
        }
    }

    private void DrawPopupAutoFillSection(string? unifiedSection = null)
    {
        var openPopupOnAddition = _ctx.ConfigService.Current.OpenPopupOnAdd;

        using var popupSection = BeginGeneralSection("Popup & Auto Fill", unifiedSection);
        if (popupSection.Visible)
        {
            if (UiSharedService.ToggleSwitch("Open Notes Popup on user addition", ref openPopupOnAddition))
            {
                _ctx.ConfigService.Current.OpenPopupOnAdd = openPopupOnAddition;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText(
                "This will open a popup that allows you to set the notes for a user after successfully adding them to your individual pairs.");

            var autoPopulateNotes = _ctx.ConfigService.Current.AutoPopulateEmptyNotesFromCharaName;
            if (UiSharedService.ToggleSwitch("Automatically populate notes using player names", ref autoPopulateNotes))
            {
                _ctx.ConfigService.Current.AutoPopulateEmptyNotesFromCharaName = autoPopulateNotes;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText(
                "This will automatically populate user notes using the first encountered player name if the note was not set prior");

            popupSection.CloseWithSeparator(UIColors.Get("LightlessPurple"));
        }
    }

    private void DrawBehaviorSection(string? unifiedSection = null)
    {
        var showUiWhenUiHidden = _ctx.ConfigService.Current.ShowUiWhenUiHidden;
        var showUiInGpose = _ctx.ConfigService.Current.ShowUiInGpose;
        var enableParticleEffects = _ctx.ConfigService.Current.EnableParticleEffects;
        var enableRightClickMenu = _ctx.ConfigService.Current.EnableRightClickMenus;
        var showSettingsSidebarPanel = _ctx.ConfigService.Current.ShowSettingsSidebarPanel;
        var showCommunityBoardBadge = _ctx.ConfigService.Current.ShowCommunityBoardBadge;
        var showCommunityBoardPreview = _ctx.ConfigService.Current.ShowCommunityBoardPreview;

        using var behaviorSection = BeginGeneralSection("Behavior", unifiedSection);
        if (behaviorSection.Visible)
        {
            if (UiSharedService.ToggleSwitch("Show Lightless windows when game UI is hidden", ref showUiWhenUiHidden))
            {
                _ctx.ConfigService.Current.ShowUiWhenUiHidden = showUiWhenUiHidden;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("When disabled, Lightless windows (except chat) are hidden when the game UI is hidden.");

            if (UiSharedService.ToggleSwitch("Show Lightless windows in group pose", ref showUiInGpose))
            {
                _ctx.ConfigService.Current.ShowUiInGpose = showUiInGpose;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("When disabled, Lightless windows (except chat) are hidden while in group pose.");

            if (UiSharedService.ToggleSwitch("Enable Particle Effects", ref enableParticleEffects))
            {
                _ctx.ConfigService.Current.EnableParticleEffects = enableParticleEffects;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("This will enable particle effects in the UI.");

            if (UiSharedService.ToggleSwitch("Enable Game Right Click Menu Entries", ref enableRightClickMenu))
            {
                _ctx.ConfigService.Current.EnableRightClickMenus = enableRightClickMenu;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("This will add all Lightless related right click menu entries in the game UI.");

            if (UiSharedService.ToggleSwitch("Show settings sidebar background panel", ref showSettingsSidebarPanel))
            {
                _ctx.ConfigService.Current.ShowSettingsSidebarPanel = showSettingsSidebarPanel;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("Draws a panel behind the settings window's navigation list so the dotted background is muted, making the section labels easier to read.");

            if (UiSharedService.ToggleSwitch("Show community board badge", ref showCommunityBoardBadge))
            {
                _ctx.ConfigService.Current.ShowCommunityBoardBadge = showCommunityBoardBadge;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("Shows a badge and highlight on the Community Board button when there are new postings you haven't seen yet.");

            if (UiSharedService.ToggleSwitch("Show Community Board preview", ref showCommunityBoardPreview))
            {
                _ctx.ConfigService.Current.ShowCommunityBoardPreview = showCommunityBoardPreview;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("Shows Community Board posts when hovering over the button.");

            behaviorSection.CloseWithSeparator(UIColors.Get("LightlessPurple"));
        }
    }

    private void DrawServerInfoBarBehaviorCard()
    {
        var config = _ctx.ConfigService.Current;
        bool enableDtrEntry = config.EnableDtrEntry;
        bool showUidInDtrTooltip = config.ShowUidInDtrTooltip;
        bool preferNoteInDtrTooltip = config.PreferNoteInDtrTooltip;
        const string title = "Display status and visible pair count in Server Info Bar";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (UiSharedService.ToggleSwitch("##behavior-dtr-entry", ref enableDtrEntry))
        {
            _ctx.ConfigService.Current.EnableDtrEntry = enableDtrEntry;
            _ctx.ConfigService.Save();
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "This will add Lightless connection status and visible pair count in the Server Info Bar.",
            "You can further configure this through your Dalamud Settings.");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        using (ImRaii.Disabled(!enableDtrEntry))
        {
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##behavior-dtr-tooltip-uid",
                "Show visible character's UID in tooltip",
                ref showUidInDtrTooltip,
                value =>
                {
                    _ctx.ConfigService.Current.ShowUidInDtrTooltip = value;
                    _ctx.ConfigService.Save();
                });

            ImGui.Dummy(new Vector2(0f, 8f * layout.Scale));

            DrawNestedToggleRow(
                layout.ContentStartX,
                "##behavior-dtr-tooltip-notes",
                "Prefer notes over player names in tooltip",
                ref preferNoteInDtrTooltip,
                value =>
                {
                    _ctx.ConfigService.Current.PreferNoteInDtrTooltip = value;
                    _ctx.ConfigService.Save();
                });
        }

        EndSettingsCard(title, accent, layout);
    }

    private static void DrawNestedToggleRow(float contentStartX, string id, string label, ref bool value, Action<bool> onChanged)
        => SettingsToggleRow.Draw(contentStartX, id, label, ref value, onChanged);

    private void DrawLightfinderSection(string? unifiedSection = null)
    {
        using var lightfinderSection = BeginGeneralSection("Lightfinder", unifiedSection);
        if (lightfinderSection.Visible)
        {
            bool autoEnable = _ctx.ConfigService.Current.LightfinderAutoEnableOnConnect;
            bool autoRefresh = _ctx.ConfigService.Current.LightfinderAutoRefresh;
            bool showPlayersInPairList = _ctx.ConfigService.Current.ShowLightfinderPlayersInPairList;
            bool showSyncshellsInPairList = _ctx.ConfigService.Current.ShowLightfinderSyncshellsInPairList;
            var autoAlign = _ctx.ConfigService.Current.LightfinderAutoAlign;
            var offsetX = (int)_ctx.ConfigService.Current.LightfinderLabelOffsetX;
            var offsetY = (int)_ctx.ConfigService.Current.LightfinderLabelOffsetY;
            var labelScale = _ctx.ConfigService.Current.LightfinderLabelScale;

            SubcategoryChip.Draw("Connection", UIColors.Get("LightlessPurple"));
            if (UiSharedService.ToggleSwitch("Auto-enable Lightfinder on server connection", ref autoEnable))
            {
                _ctx.ConfigService.Current.LightfinderAutoEnableOnConnect = autoEnable;
                _ctx.ConfigService.Save();
            }
            _ctx.UiShared.DrawHelpText("When enabled, Lightfinder will automatically turn on after reconnecting to the Lightless server.");

            if (UiSharedService.ToggleSwitch("Keep Lightfinder enabled until turned off", ref autoRefresh))
            {
                _ctx.ConfigService.Current.LightfinderAutoRefresh = autoRefresh;
                _ctx.ConfigService.Save();
            }
            _ctx.UiShared.DrawHelpText("When enabled, the client will automatically refresh Lightfinder, keeping it enabled until turned off.");

            if (UiSharedService.ToggleSwitch("Show nearby Lightfinder players in the main pair list", ref showPlayersInPairList))
            {
                _ctx.ConfigService.Current.ShowLightfinderPlayersInPairList = showPlayersInPairList;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new RefreshUiMessage());
            }
            _ctx.UiShared.DrawHelpText("Adds a Lightfinder Players folder to the main pair list.");

            if (UiSharedService.ToggleSwitch("Show nearby Lightfinder Syncshells in the main pair list", ref showSyncshellsInPairList))
            {
                _ctx.ConfigService.Current.ShowLightfinderSyncshellsInPairList = showSyncshellsInPairList;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new RefreshUiMessage());
            }
            _ctx.UiShared.DrawHelpText("Adds a Lightfinder Syncshells folder to the main pair list.");

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurpleDefault"), 1.5f);

            DrawEstateBroadcastSettings();
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurpleDefault"), 1.5f);

            DrawLightfinderNameplateColors();
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurpleDefault"), 1.5f);

            DrawLightfinderInfoBar();
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurpleDefault"), 1.5f);

            DrawLightfinderRenderMode();
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurpleDefault"), 1.5f);

            DrawLightfinderAlignment(autoAlign, ref offsetX, ref offsetY, ref labelScale);
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurpleDefault"), 1.5f);

            DrawLightfinderVisibility();
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurpleDefault"), 1.5f);

            DrawLightfinderLabel();

            lightfinderSection.CloseWithSeparator(UIColors.Get("LightlessPurple"));
        }
    }

    private void DrawLightfinderNameplateColors()
    {
        SubcategoryChip.Draw("Lightfinder Nameplate Colors", UIColors.Get("LightlessPurple"));
        var accent = UIColors.Get("LightlessPurple");
        var headerHeight = SettingsGridTable.CalcCellHeight(ImGui.GetTextLineHeight(), true, _settingsColorTableStyle);
        var rowHeight = SettingsGridTable.CalcCellHeight(MathF.Max(ImGui.GetFrameHeight(), ImGui.GetTextLineHeight()), false, _settingsColorTableStyle);
        var backdropPadding = SettingsGridTable.GetBackdropPadding(_settingsColorTableStyle);
        var tableMin = ImGui.GetCursorScreenPos() + new Vector2(backdropPadding, backdropPadding);
        var tableWidth = MathF.Max(1f, ImGui.GetContentRegionAvail().X - (backdropPadding * 2f));
        var tableHeight = headerHeight + (rowHeight * 2f);
        SettingsGridTable.DrawBackdrop(
            tableMin,
            tableWidth,
            tableHeight,
            accent,
            _settingsColorTableStyle);

        ImGui.SetCursorScreenPos(tableMin);
        using var cellPadding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, Vector2.Zero);
        if (ImGui.BeginTable("##LightfinderColorTable", 3, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoHostExtendX, new Vector2(tableWidth, tableHeight)))
        {
            ImGui.TableSetupColumn("Color", ImGuiTableColumnFlags.WidthFixed, 240f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("Description", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Reset", ImGuiTableColumnFlags.WidthFixed, 56f * ImGuiHelpers.GlobalScale);
            DrawSettingsGridHeaderRow(accent, "Color", "Description", "Reset");

            var lightfinderColors = new (string Key, string Label, string Description)[]
            {
                ("Lightfinder", "Nameplate Text", "Color used for Lightfinder nameplate text."),
                ("LightfinderEdge", "Nameplate Outline", "Outline color applied around Lightfinder nameplate text.")
            };

            foreach (var (key, label, description) in lightfinderColors)
            {
                DrawUiThemeColorRow(key, label, description, accent);
            }

            ImGui.EndTable();
        }

        ImGui.Dummy(new Vector2(0f, backdropPadding + ImGui.GetStyle().ItemSpacing.Y));
    }

    private void DrawLightfinderInfoBar()
    {
        SubcategoryChip.Draw("Lightfinder Info Bar", UIColors.Get("LightlessPurple"));
        const string title = "Show Lightfinder status in Server info bar";

        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        var showInDtr = _ctx.ConfigService.Current.ShowLightfinderInDtr;
        if (UiSharedService.ToggleSwitch("##lightfinder-dtr-visible", ref showInDtr))
        {
            _ctx.ConfigService.Current.ShowLightfinderInDtr = showInDtr;
            _ctx.ConfigService.Save();
        }
        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, "Adds a Lightfinder status to the Server info bar. Left click toggles Lightfinder when visible.");

        var lightfinderDisplayMode = _ctx.ConfigService.Current.LightfinderDtrDisplayMode;
        static string DisplayLabel(LightfinderDtrDisplayMode mode) => mode == LightfinderDtrDisplayMode.PendingPairRequests
            ? "Pending pair requests" : "Nearby Lightfinder users";

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        using (ImRaii.Disabled(!showInDtr))
        {
            ImGui.SetCursorPosX(layout.ContentStartX);
            using (var combo = UiSharedService.BeginCombo("Info display", DisplayLabel(lightfinderDisplayMode)))
            {
                if (combo)
                {
                    foreach (var option in Enum.GetValues<LightfinderDtrDisplayMode>())
                    {
                        var selected = option == lightfinderDisplayMode;
                        if (ImGui.Selectable(DisplayLabel(option), selected))
                        {
                            _ctx.ConfigService.Current.LightfinderDtrDisplayMode = option;
                            _ctx.ConfigService.Save();
                        }

                        if (selected)
                            ImGui.SetItemDefaultFocus();
                    }
                }
            }
        }
        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, "Choose what the Lightfinder info bar displays while Lightfinder is active.");

        EndSettingsCard(title, accent, layout);

        bool useLightfinderColors = _ctx.ConfigService.Current.UseLightfinderColorsInDtr;
        DrawStandaloneToggleCard(
            "Color-code the Lightfinder info bar according to status",
            "##lightfinder-dtr-use-colors",
            ref useLightfinderColors,
            value =>
            {
                _ctx.ConfigService.Current.UseLightfinderColorsInDtr = value;
                _ctx.ConfigService.Save();
            });

        ImGui.Dummy(new Vector2(0f, ImGui.GetStyle().ItemSpacing.Y));

        using (ImRaii.Disabled(!showInDtr || !useLightfinderColors))
            DrawDtrColorTable("##LightfinderInfoBarColorTable", LightfinderColorSettings, swapChannels: true);
    }

    private void DrawLightfinderRenderMode()
    {
        SubcategoryChip.Draw("Nameplate Label Rendering", UIColors.Get("LightlessPurple"));
        const string title = "Render mode";

        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        var labelRenderer = _ctx.ConfigService.Current.LightfinderLabelRenderer;
        var labelRendererLabel = labelRenderer switch
        {
            LightfinderLabelRenderer.SignatureHook => "Native Nameplate Rendering",
            _ => "ImGui Overlay",
        };

        using (var combo = UiSharedService.BeginCombo("##lightfinder-render-mode", labelRendererLabel))
        {
            if (combo)
            {
                foreach (var option in Enum.GetValues<LightfinderLabelRenderer>())
                {
                    var optionLabel = option switch
                    {
                        LightfinderLabelRenderer.SignatureHook => "Native Nameplate Rendering",
                        _ => "ImGui Overlay",
                    };

                    var selected = option == labelRenderer;
                    if (ImGui.Selectable(optionLabel, selected))
                    {
                        _ctx.ConfigService.Current.LightfinderLabelRenderer = option;
                        _ctx.ConfigService.Save();
                        _ctx.NameplateService.RequestRedraw();
                    }

                    if (selected)
                    {
                        ImGui.SetItemDefaultFocus();
                    }
                }
            }
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Choose how Lightfinder labels render: native nameplates (default) or an ImGui overlay.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawLightfinderAlignment(bool autoAlign, ref int offsetX, ref int offsetY, ref float labelScale)
    {
        SubcategoryChip.Draw("Alignment", UIColors.Get("LightlessPurple"));
        var currentAutoAlign = autoAlign;
        DrawLightfinderOffsetEditorCard(currentAutoAlign, ref offsetX, ref offsetY, ref labelScale);
        DrawLightfinderAutoAlignCard(ref currentAutoAlign);
    }

    private void DrawLightfinderOffsetEditorCard(bool autoAlign, ref int offsetX, ref int offsetY, ref float labelScale)
    {
        const string title = "Manual label adjustments";

        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        DrawLightfinderOffsetEditorContent(autoAlign, ref offsetX, ref offsetY, ref labelScale, layout.ContentStartX, layout.ContentWidth);
        EndSettingsCard(title, accent, layout);
    }

    private void DrawLightfinderAutoAlignCard(ref bool currentAutoAlign)
    {
        const string title = "Automatically align with nameplate";
        const string helpText = "Automatically position the label relative to the in-game nameplate. Turn off to rely entirely on manual offsets.";

        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (UiSharedService.ToggleSwitch("##lightfinder-auto-align", ref currentAutoAlign))
        {
            _ctx.ConfigService.Current.LightfinderAutoAlign = currentAutoAlign;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }

        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, helpText);

        if (currentAutoAlign)
        {
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawLightfinderAlignmentContent();
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawLightfinderAlignmentContent()
    {
        var alignmentOption = _ctx.ConfigService.Current.LabelAlignment;
        var alignmentLabel = alignmentOption switch
        {
            LabelAlignment.Left => "Left",
            LabelAlignment.Right => "Right",
            _ => "Center",
        };

        using var combo = UiSharedService.BeginCombo("Horizontal Alignment", alignmentLabel);
        if (combo)
        {
            foreach (LabelAlignment option in Enum.GetValues<LabelAlignment>())
            {
                var optionLabel = option switch
                {
                    LabelAlignment.Left => "Left",
                    LabelAlignment.Right => "Right",
                    _ => "Center",
                };
                var selected = option == alignmentOption;
                if (ImGui.Selectable(optionLabel, selected))
                {
                    _ctx.ConfigService.Current.LabelAlignment = option;
                    _ctx.ConfigService.Save();
                    _ctx.NameplateService.RequestRedraw();
                }

                if (selected)
                {
                    ImGui.SetItemDefaultFocus();
                }
            }
        }
    }

    private void DrawLightfinderOffsetEditorContent(bool autoAlign, ref int offsetX, ref int offsetY, ref float labelScale, float contentStartX, float contentWidth)
    {
        const string offsetHelpText = "Moves the Lightfinder label horizontally and vertically on player nameplates.\nUnavailable when automatic alignment is enabled.";
        const string sizeHelpText = "Adjusts the Lightfinder label size for both text and icon modes.";

        using (ImRaii.Disabled(autoAlign))
        {
            ImGui.SetCursorPosX(contentStartX);
            if (UiSharedService.SliderInt("Label Offset X", ref offsetX, -200, 200))
            {
                _ctx.ConfigService.Current.LightfinderLabelOffsetX = (short)offsetX;
                _ctx.ConfigService.Save();
                _ctx.NameplateService.RequestRedraw();
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _ctx.ConfigService.Current.LightfinderLabelOffsetX = 0;
                _ctx.ConfigService.Save();
                _ctx.NameplateService.RequestRedraw();
            }

            if (ImGui.IsItemHovered())
                UiSharedService.DrawLightlessTooltipText("Right click to reset to default.");

            ImGui.SetCursorPosX(contentStartX);
            if (UiSharedService.SliderInt("Label Offset Y", ref offsetY, -200, 200))
            {
                _ctx.ConfigService.Current.LightfinderLabelOffsetY = (short)offsetY;
                _ctx.ConfigService.Save();
                _ctx.NameplateService.RequestRedraw();
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _ctx.ConfigService.Current.LightfinderLabelOffsetY = 0;
                _ctx.ConfigService.Save();
                _ctx.NameplateService.RequestRedraw();
            }

            if (ImGui.IsItemHovered())
                UiSharedService.DrawLightlessTooltipText("Right click to reset to default.");
        }

        DrawSettingsCardInfoCallout(contentStartX, contentWidth, offsetHelpText);

        ImGui.SetCursorPosX(contentStartX);
        if (UiSharedService.SliderFloat("Label Size", ref labelScale, 0.5f, 2.0f, "%.2fx"))
        {
            _ctx.ConfigService.Current.LightfinderLabelScale = labelScale;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }

        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            _ctx.ConfigService.Current.LightfinderLabelScale = 1.0f;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }

        if (ImGui.IsItemHovered())
            UiSharedService.DrawLightlessTooltipText("Right click to reset to default.");

        DrawSettingsCardInfoCallout(contentStartX, contentWidth, sizeHelpText);
    }

    private void DrawLightfinderVisibility()
    {
        SubcategoryChip.Draw("Visibility", UIColors.Get("LightlessPurple"));
        var showOwn = _ctx.ConfigService.Current.LightfinderLabelShowOwn;
        if (UiSharedService.ToggleSwitch("Show your own Lightfinder label", ref showOwn))
        {
            _ctx.ConfigService.Current.LightfinderLabelShowOwn = showOwn;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }

        _ctx.UiShared.DrawHelpText("Toggles your own Lightfinder label.");

        var showPaired = _ctx.ConfigService.Current.LightfinderLabelShowPaired;
        if (UiSharedService.ToggleSwitch("Show paired player(s) Lightfinder label", ref showPaired))
        {
            _ctx.ConfigService.Current.LightfinderLabelShowPaired = showPaired;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }

        _ctx.UiShared.DrawHelpText("Toggles paired player(s) Lightfinder label.");

        var showHidden = _ctx.ConfigService.Current.LightfinderLabelShowHidden;
        if (UiSharedService.ToggleSwitch("Show Lightfinder label when no nameplate(s) is visible", ref showHidden))
        {
            _ctx.ConfigService.Current.LightfinderLabelShowHidden = showHidden;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }
        _ctx.UiShared.DrawHelpText("Toggles Lightfinder label when no nameplate(s) is visible.");
    }

    private void DrawLightfinderLabel()
    {
        SubcategoryChip.Draw("Label", UIColors.Get("LightlessPurple"));
        var useIcon = _ctx.ConfigService.Current.LightfinderLabelUseIcon;
        DrawLightfinderIconPreferenceCard(ref useIcon);
    }

    private readonly record struct SettingsCardLayout(
        SettingsCardStyle Style,
        Vector2 Min,
        float Width,
        float Scale,
        float ContentStartX,
        float ContentWidth);

    private static SettingsCardLayout BeginSettingsCard(string title)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var style = new SettingsCardStyle();
        var min = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var contentInsetX = style.ContentInsetX * scale;
        var contentWidth = MathF.Max(1f, width - (contentInsetX * 2f));
        var contentStartX = ImGui.GetCursorPosX() + contentInsetX;

        ImGui.Dummy(new Vector2(0f, SettingsCard.CalcHeaderReserve(title, style)));
        ImGui.SetCursorPosX(contentStartX);
        return new SettingsCardLayout(style, min, width, scale, contentStartX, contentWidth);
    }

    private void EndSettingsCard(string title, Vector4 accent, in SettingsCardLayout layout)
    {
        ImGui.Dummy(new Vector2(0f, layout.Style.BottomPadding * layout.Scale));
        var cardMax = new Vector2(layout.Min.X + layout.Width, ImGui.GetItemRectMax().Y);
        _ctx.RegisterSearchHighlight(title, accent, layout.Min, cardMax);
        SettingsCardScope.DrawBackgroundCard(title, accent, layout.Min, cardMax, layout.Style);
    }

    private static void AddSettingsCardSectionSpacing(float contentStartX)
    {
        ImGui.Dummy(new Vector2(0f, ImGui.GetStyle().ItemSpacing.Y));
        ImGui.SetCursorPosX(contentStartX);
    }

    private void DrawSettingsCardInfoCallout(float contentStartX, float contentWidth, params string[] sections)
    {
        AddSettingsCardSectionSpacing(contentStartX);
        InfoCallout.Draw(sections, UIColors.Get("LightlessPurpleActive"), contentWidth, InfoCalloutStyle.InsideCard);
    }

    private void DrawLightfinderIconPreferenceCard(ref bool useIcon)
    {
        const string title = "Show icon instead of text";
        const string helpText = "Switch between the Lightfinder text label and an icon on nameplates.";

        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (UiSharedService.ToggleSwitch("##lightfinder-use-icon", ref useIcon))
        {
            _ctx.ConfigService.Current.LightfinderLabelUseIcon = useIcon;
            _ctx.ConfigService.Save();

            if (useIcon)
            {
                RefreshLightfinderIconState();
            }
            else
            {
                _lightfinderIconInputInitialized = false;
                _lightfinderIconPresetIndex = -1;
            }
        }

        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, helpText);

        if (useIcon)
        {
            if (!_lightfinderIconInputInitialized)
            {
                RefreshLightfinderIconState();
            }

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawLightfinderIconEditorContent(layout.ContentStartX, layout.ContentWidth);
        }
        else
        {
            _lightfinderIconInputInitialized = false;
            _lightfinderIconPresetIndex = -1;
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawLightfinderIconEditorContent(float contentStartX, float contentWidth)
    {
        const string iconHelpText = "Enter a hex code (e.g. E0BB), pick a preset, or paste an icon character directly.";
        const string presetLabel = "Preset Icon";
        const string glyphLabel = "Icon Glyph";

        var style = ImGui.GetStyle();
        var scale = ImGuiHelpers.GlobalScale;
        var accent = UIColors.Get("LightlessPurpleActive");
        var rowGap = 8f * scale;
        var rowSpacing = style.ItemSpacing.Y;
        var contentStartScreenX = ImGui.GetCursorScreenPos().X;
        var actionButtonStyle = new ActionButtonStyle
        {
            Height = 26f,
            PaddingX = 9f,
            ContentGap = 7f,
            Rounding = 4f,
            FillAlpha = 0.10f,
            HoverFillAlpha = 0.16f,
            ActiveFillAlpha = 0.20f,
            BorderAlpha = 0.38f,
        };
        var actionControlHeight = MathF.Max(actionButtonStyle.Height * scale, ImGui.GetFrameHeight());
        var glyphFieldPaddingY = MathF.Max(style.FramePadding.Y, (actionControlHeight - ImGui.GetTextLineHeight()) * 0.5f);

        var currentPresetLabel = _lightfinderIconPresetIndex >= 0
            ? $"{GetLightfinderPresetGlyph(_lightfinderIconPresetIndex)} {LightfinderIconPresets[_lightfinderIconPresetIndex].Label}"
            : "Custom";

        var presetLabelWidth = ImGui.CalcTextSize(presetLabel).X;
        var presetControlWidth = MathF.Max(120f * scale, contentWidth - presetLabelWidth - rowGap);
        ImGui.SetCursorPosX(contentStartX);
        ImGui.SetNextItemWidth(presetControlWidth);
        using (var combo = UiSharedService.BeginCombo("##lightfinder-preset-icon", currentPresetLabel))
        {
            if (combo)
            {
                for (int i = 0; i < LightfinderIconPresets.Length; i++)
                {
                    var optionGlyph = GetLightfinderPresetGlyph(i);
                    var preview = $"{optionGlyph} {LightfinderIconPresets[i].Label}";
                    var selected = i == _lightfinderIconPresetIndex;
                    if (ImGui.Selectable(preview, selected))
                    {
                        _lightfinderIconInput = LightFinderPlateHandler.NormalizeIconGlyph(optionGlyph);
                        _lightfinderIconPresetIndex = i;
                    }

                    if (selected)
                    {
                        ImGui.SetItemDefaultFocus();
                    }
                }

                if (ImGui.Selectable("Custom", _lightfinderIconPresetIndex == -1))
                {
                    _lightfinderIconPresetIndex = -1;
                }
            }
        }
        var presetControlBottom = ImGui.GetItemRectMax().Y;

        ImGui.SameLine(0f, rowGap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(presetLabel);
        var presetLabelBottom = ImGui.GetItemRectMax().Y;

        var presetRowBottom = MathF.Max(presetControlBottom, presetLabelBottom);
        ImGui.SetCursorScreenPos(new Vector2(contentStartScreenX, presetRowBottom + rowSpacing));

        var editorBuffer = _lightfinderIconInput;
        var glyphLabelWidth = ImGui.CalcTextSize(glyphLabel).X;
        var glyphControlWidth = MathF.Max(120f * scale, contentWidth - glyphLabelWidth - rowGap);
        ImGui.SetNextItemWidth(glyphControlWidth);
        using (ImRaii.PushColor(ImGuiCol.FrameBg, new Vector4(0.12f, 0.12f, 0.14f, 0.98f)))
        using (ImRaii.PushColor(ImGuiCol.FrameBgHovered, accent.WithAlpha(0.16f)))
        using (ImRaii.PushColor(ImGuiCol.FrameBgActive, accent.WithAlpha(0.22f)))
        using (ImRaii.PushColor(ImGuiCol.Border, accent.WithAlpha(0.44f)))
        using (ImRaii.PushColor(ImGuiCol.TextSelectedBg, accent.WithAlpha(0.26f)))
        using (ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 1f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, 4f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(style.FramePadding.X, glyphFieldPaddingY)))
        {
            if (ImGui.InputTextWithHint("##lightfinder-icon-glyph", "enter glyph or hex", ref editorBuffer, 16))
            {
                _lightfinderIconInput = editorBuffer;
                _lightfinderIconPresetIndex = -1;
            }
        }
        var glyphControlBottom = ImGui.GetItemRectMax().Y;

        ImGui.SameLine(0f, rowGap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(glyphLabel);
        var glyphLabelBottom = ImGui.GetItemRectMax().Y;

        var glyphRowBottom = MathF.Max(glyphControlBottom, glyphLabelBottom);
        ImGui.SetCursorScreenPos(new Vector2(contentStartScreenX, glyphRowBottom + rowSpacing));

        if (ActionButton.Draw("##lightfinder-apply-icon", FontAwesomeIcon.Check, "Apply", accent, styleOverride: actionButtonStyle))
        {
            var normalized = LightFinderPlateHandler.NormalizeIconGlyph(_lightfinderIconInput);
            ApplyLightfinderIcon(normalized, _lightfinderIconPresetIndex);
        }
        var applyButtonBottom = ImGui.GetItemRectMax().Y;

        ImGui.SameLine();
        if (ActionButton.Draw("##lightfinder-reset-icon", FontAwesomeIcon.Undo, "Reset", accent, styleOverride: actionButtonStyle))
        {
            var defaultGlyph = LightFinderPlateHandler.NormalizeIconGlyph(null);
            var defaultIndex = -1;
            for (int i = 0; i < LightfinderIconPresets.Length; i++)
            {
                if (string.Equals(GetLightfinderPresetGlyph(i), defaultGlyph, StringComparison.Ordinal))
                {
                    defaultIndex = i;
                    break;
                }
            }

            if (defaultIndex < 0)
            {
                defaultIndex = 0;
            }

            ApplyLightfinderIcon(GetLightfinderPresetGlyph(defaultIndex), defaultIndex);
        }
        var resetButtonBottom = ImGui.GetItemRectMax().Y;

        var previewGlyph = LightFinderPlateHandler.NormalizeIconGlyph(_lightfinderIconInput);
        ImGui.SameLine(0f, rowGap);
        var previewStyle = new SubcategoryChipStyle
        {
            PaddingX = 10f,
            PaddingY = 5f,
            Rounding = 4f,
            BorderAlpha = 0.30f,
            FillAlpha = 0.94f,
            TextAlpha = 0.96f,
        };
        SubcategoryChip.Draw($"Preview {previewGlyph}", accent, previewStyle);
        var previewBottom = ImGui.GetItemRectMax().Y;

        var actionRowBottom = MathF.Max(applyButtonBottom, MathF.Max(resetButtonBottom, previewBottom));
        ImGui.SetCursorScreenPos(new Vector2(contentStartScreenX, actionRowBottom));
        DrawSettingsCardInfoCallout(contentStartX, contentWidth, iconHelpText);
    }

    private static string GetLightfinderPresetGlyph(int index)
    {
        return LightFinderPlateHandler.NormalizeIconGlyph(
            SeIconCharExtensions.ToIconString(LightfinderIconPresets[index].Icon));
    }

    private void RefreshLightfinderIconState()
    {
        var normalized = LightFinderPlateHandler.NormalizeIconGlyph(_ctx.ConfigService.Current.LightfinderLabelIconGlyph);
        _lightfinderIconInput = LightFinderPlateHandler.NormalizeIconGlyph(normalized);
        _lightfinderIconInputInitialized = true;

        _lightfinderIconPresetIndex = -1;
        for (int i = 0; i < LightfinderIconPresets.Length; i++)
        {
            if (string.Equals(GetLightfinderPresetGlyph(i), normalized, StringComparison.Ordinal))
            {
                _lightfinderIconPresetIndex = i;
                break;
            }
        }
    }

    private void ApplyLightfinderIcon(string normalizedGlyph, int presetIndex)
    {
        _ctx.ConfigService.Current.LightfinderLabelIconGlyph = normalizedGlyph;
        _ctx.ConfigService.Save();
        _lightfinderIconInput = LightFinderPlateHandler.NormalizeIconGlyph(normalizedGlyph);
        _lightfinderIconPresetIndex = presetIndex;
        _lightfinderIconInputInitialized = true;
    }

    private void DrawPairListSection(string? unifiedSection = null)
    {
        var showNameInsteadOfNotes = _ctx.ConfigService.Current.ShowCharacterNameInsteadOfNotesForVisible;
        var showVisibleSeparate = _ctx.ConfigService.Current.ShowVisibleUsersSeparately;
        var showOfflineSeparate = _ctx.ConfigService.Current.ShowOfflineUsersSeparately;
        var groupUpSyncshells = _ctx.ConfigService.Current.GroupUpSyncshells;
        var groupedSyncshells = _ctx.ConfigService.Current.ShowGroupedSyncshellsInAll;
        var groupInVisible = _ctx.ConfigService.Current.ShowSyncshellUsersInVisible;
        var syncshellOfflineSeparate = _ctx.ConfigService.Current.ShowSyncshellOfflineUsersSeparately;
        var preferNotesInsteadOfName = _ctx.ConfigService.Current.PreferNotesOverNamesForVisible;
        var useFocusTarget = _ctx.ConfigService.Current.UseFocusTarget;
        var greenVisiblePair = _ctx.ConfigService.Current.ShowVisiblePairsGreenEye;
        var showRecentSoundActivity = _ctx.ConfigService.Current.ShowRecentSoundActivityInPairList;

        using var pairListSection = BeginGeneralSection("Pair List", unifiedSection);
        if (pairListSection.Visible)
        {
            DrawVisibleGroupCard(ref showVisibleSeparate, ref groupInVisible);
            DrawOfflineGroupCard(ref showOfflineSeparate, ref syncshellOfflineSeparate);

            if (UiSharedService.ToggleSwitch("Group up all syncshells in one folder", ref groupUpSyncshells))
            {
                _ctx.ConfigService.Current.GroupUpSyncshells = groupUpSyncshells;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new RefreshUiMessage());
            }

            _ctx.UiShared.DrawHelpText(
                "This will group up all Syncshells in a special 'All Syncshells' folder in the main UI.");

            if (UiSharedService.ToggleSwitch("Show grouped syncshells in main screen/all syncshells", ref groupedSyncshells))
            {
                _ctx.ConfigService.Current.ShowGroupedSyncshellsInAll = groupedSyncshells;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new RefreshUiMessage());
            }

            _ctx.UiShared.DrawHelpText("This will show grouped syncshells in main screen or group 'All Syncshells'.");

            DrawVisiblePlayerNamePreferenceCard(ref showNameInsteadOfNotes, ref preferNotesInsteadOfName);

            DrawStandaloneToggleCard(
                "Set visible pairs as focus targets when clicking the eye",
                "##pair-list-focus-target",
                ref useFocusTarget,
                value =>
                {
                    _ctx.ConfigService.Current.UseFocusTarget = value;
                    _ctx.ConfigService.Save();
                });

            DrawStandaloneToggleCard(
                "Set visible pair icon to an green color",
                "##pair-list-green-eye",
                ref greenVisiblePair,
                value =>
                {
                    _ctx.ConfigService.Current.ShowVisiblePairsGreenEye = value;
                    _ctx.ConfigService.Save();
                });

            DrawRecentSoundActivityCard(ref showRecentSoundActivity);

            pairListSection.CloseWithSeparator(UIColors.Get("LightlessPurple"));
        }
    }

    private void DrawVisibleGroupCard(ref bool showVisibleSeparate, ref bool groupInVisible)
    {
        const string title = "Show separate Visible group";
        const string helpText = "This will show all currently visible users in a special 'Visible' group in the main UI.";

        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (UiSharedService.ToggleSwitch("##pair-list-show-visible-separate", ref showVisibleSeparate))
        {
            _ctx.ConfigService.Current.ShowVisibleUsersSeparately = showVisibleSeparate;
            _ctx.ConfigService.Save();
            _ctx.Mediator.Publish(new RefreshUiMessage());
        }

        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, helpText);

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        using (ImRaii.Disabled(!showVisibleSeparate))
        {
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##pair-list-show-syncshells-visible",
                "Show Syncshell Users in Visible Group",
                ref groupInVisible,
                value =>
                {
                    _ctx.ConfigService.Current.ShowSyncshellUsersInVisible = value;
                    _ctx.ConfigService.Save();
                    _ctx.Mediator.Publish(new RefreshUiMessage());
                });
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawOfflineGroupCard(ref bool showOfflineSeparate, ref bool syncshellOfflineSeparate)
    {
        const string title = "Show separate Offline group";
        const string helpText = "This will show all currently offline users in a special 'Offline' group in the main UI.";

        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (UiSharedService.ToggleSwitch("##pair-list-show-offline-separate", ref showOfflineSeparate))
        {
            _ctx.ConfigService.Current.ShowOfflineUsersSeparately = showOfflineSeparate;
            _ctx.ConfigService.Save();
            _ctx.Mediator.Publish(new RefreshUiMessage());
        }

        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, helpText);

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        using (ImRaii.Disabled(!showOfflineSeparate))
        {
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##pair-list-show-syncshells-offline",
                "Show separate Offline group for Syncshell users",
                ref syncshellOfflineSeparate,
                value =>
                {
                    _ctx.ConfigService.Current.ShowSyncshellOfflineUsersSeparately = value;
                    _ctx.ConfigService.Save();
                    _ctx.Mediator.Publish(new RefreshUiMessage());
                });

            var showOfflineInCustomFolders = _ctx.ConfigService.Current.ShowOfflineInCustomFolders;
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##pair-list-show-offline-in-custom-folders",
                "Show offline members inside custom folders",
                ref showOfflineInCustomFolders,
                value =>
                {
                    _ctx.ConfigService.Current.ShowOfflineInCustomFolders = value;
                    _ctx.ConfigService.Save();
                    _ctx.Mediator.Publish(new RefreshUiMessage());
                });
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawVisiblePlayerNamePreferenceCard(ref bool showNameInsteadOfNotes, ref bool preferNotesInsteadOfName)
    {
        const string title = "Show player name for visible players";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (UiSharedService.ToggleSwitch("##pair-list-show-name-visible", ref showNameInsteadOfNotes))
        {
            _ctx.ConfigService.Current.ShowCharacterNameInsteadOfNotesForVisible = showNameInsteadOfNotes;
            _ctx.ConfigService.Save();
            _ctx.Mediator.Publish(new RefreshUiMessage());
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "This will show the character name instead of custom set note when a character is visible");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        using (ImRaii.Disabled(!showNameInsteadOfNotes))
        {
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##pair-list-prefer-notes-visible",
                "Prefer notes over player names for visible players",
                ref preferNotesInsteadOfName,
                value =>
                {
                    _ctx.ConfigService.Current.PreferNotesOverNamesForVisible = value;
                    _ctx.ConfigService.Save();
                    _ctx.Mediator.Publish(new RefreshUiMessage());
                });

            DrawSettingsCardInfoCallout(
                layout.ContentStartX,
                layout.ContentWidth,
                "If you set a note for a player it will be shown instead of the player name");
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawStandaloneToggleCard(string title, string toggleId, ref bool value, Action<bool> onChanged)
    {
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (UiSharedService.ToggleSwitch(toggleId, ref value))
        {
            onChanged(value);
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawRecentSoundActivityCard(ref bool showRecentSoundActivity)
    {
        const string title = "Show recent sound activity in pair list";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (UiSharedService.ToggleSwitch("##pair-list-show-recent-sound", ref showRecentSoundActivity))
        {
            _ctx.ConfigService.Current.ShowRecentSoundActivityInPairList = showRecentSoundActivity;
            if (!showRecentSoundActivity)
            {
                if (_ctx.ConfigService.Current.VisiblePairSortMode == VisiblePairSortMode.RecentSoundActivity)
                {
                    _ctx.ConfigService.Current.VisiblePairSortMode = VisiblePairSortMode.Alphabetical;
                }

                if (_ctx.ConfigService.Current.OnlinePairSortMode == OnlinePairSortMode.RecentSoundActivity)
                {
                    _ctx.ConfigService.Current.OnlinePairSortMode = OnlinePairSortMode.Alphabetical;
                }
            }

            _ctx.ConfigService.Save();
            _ctx.Mediator.Publish(new RefreshUiMessage());
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Shows the recent sound indicator on pair rows and enables recent sound ordering for visible and online pair lists.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawBlacklistSection(string? unifiedSection = null)
    {
        using var blacklistSection = BeginGeneralSection("Blacklist", unifiedSection);
        if (blacklistSection.Visible)
        {
            ImGui.TextUnformatted("Blacklisted UIDs cannot be paired with you and are ignored by pairing requests.");
            _ctx.UiShared.DrawHelpText("Use the pair menu or type UID below to blacklist someone. Use the buttons in list to unblock.");

            ImGui.Separator();

            ImGui.TextUnformatted("Manually blacklist a UID:");
            ImGui.SetNextItemWidth(260f * ImGuiHelpers.GlobalScale);

            var submitViaEnter = ImGui.InputTextWithHint(
                "##blacklist_uid_add",
                "Enter UID...",
                ref _blacklistUidInput,
                64,
                ImGuiInputTextFlags.EnterReturnsTrue);

            ImGui.SameLine();

            var submitViaButton = _ctx.UiShared.IconTextButton(
                FontAwesomeIcon.Ban,
                "Blacklist",
                120f * ImGuiHelpers.GlobalScale,
                true);

            if (submitViaEnter || submitViaButton)
            {
                var uid = (_blacklistUidInput ?? string.Empty).Trim();
                if (uid.Length > 0)
                {
                    _blacklistUidInput = string.Empty;
                    _ = UserBlacklist(uid);
                    _ctx.Mediator.Publish(new RefreshUiMessage());
                }
            }

            ImGui.Spacing();

            var uids = _ctx.BlacklistService.GetAll();
            if (uids.Length == 0)
            {
                ImGui.TextDisabled("No blacklisted UIDs.");
            }
            else if (ImGui.BeginTable("##blacklistTable", 3,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingStretchProp))
            {
                ImGui.TableSetupColumn("UID", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Note", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 120f * ImGuiHelpers.GlobalScale);
                ImGui.TableHeadersRow();

                foreach (var uid in uids)
                {
                    ImGui.TableNextRow();

                    ImGui.TableSetColumnIndex(0);
                    ImGui.TextUnformatted(uid);

                    ImGui.TableSetColumnIndex(1);
                    ImGui.TextUnformatted(_ctx.ServerConfigurationManager.GetNoteForUid(uid));

                    ImGui.TableSetColumnIndex(2);
                    ImGui.PushID(uid);

                    if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Undo, "Unblock"))
                    {
                        _ = _ctx.BlacklistService.UnblockAsync(uid);
                        _ctx.Mediator.Publish(new RefreshUiMessage());
                    }

                    ImGui.PopID();
                }

                ImGui.EndTable();
            }

            blacklistSection.Close();
        }
    }

    private async Task UserBlacklist(string uid)
    {
        if (_blacklistAddInFlight)
            return;

        _blacklistAddInFlight = true;
        try
        {
            await _ctx.ApiController.UserBlacklist(uid).ConfigureAwait(false);
            await _ctx.BlacklistService.RefreshFromServerAsync().ConfigureAwait(false);
            _ctx.Mediator.Publish(new RefreshUiMessage());
            _ctx.Mediator.Publish(new VisibilityChange());
        }
        catch (Exception ex)
        {
            _ctx.Mediator.Publish(new NotificationMessage(
                "Failed to blacklist user",
                ex.Message,
                NotificationType.Error,
                TimeSpan.FromSeconds(5)));
        }
        finally
        {
            _blacklistAddInFlight = false;
        }
    }

    private void DrawProfilesSection(string? unifiedSection = null)
    {
        var showQuickProfilesOnHover = _ctx.ConfigService.Current.ShowQuickProfilesOnHover;
        var showNsfwProfiles = _ctx.ConfigService.Current.ProfilesAllowNsfw;
        var quickProfileHoverDelay = _ctx.ConfigService.Current.QuickProfileHoverDelay;
        var quickProfileOnRight = _ctx.ConfigService.Current.QuickProfileOnRight;

        using var profilesSection = BeginGeneralSection("Profiles", unifiedSection);
        if (profilesSection.Visible)
        {
            DrawQuickProfileHoverCard(ref showQuickProfilesOnHover, ref quickProfileHoverDelay);

            DrawQuickProfilePlacementCard(ref quickProfileOnRight);

            bool singleProfileWindow = _ctx.ConfigService.Current.SingleProfileWindow;
            if (UiSharedService.ToggleSwitch("Keep only one profile open", ref singleProfileWindow))
            {
                _ctx.ConfigService.Current.SingleProfileWindow = singleProfileWindow;
                _ctx.ConfigService.Save();
            }
            _ctx.UiShared.DrawHelpText("Applies to quick and full profiles for pairs, Lightfinder and syncshells. Hovering a pair does not close an open profile.");

            if (UiSharedService.ToggleSwitch("Show profiles marked as NSFW", ref showNsfwProfiles))
            {
                _ctx.Mediator.Publish(new ClearProfileUserDataMessage());
                _ctx.ConfigService.Current.ProfilesAllowNsfw = showNsfwProfiles;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("Will show profiles that have the NSFW tag enabled");

            profilesSection.CloseWithSeparator(UIColors.Get("LightlessPurple"));
        }
    }

    private void DrawQuickProfileHoverCard(ref bool showQuickProfilesOnHover, ref float quickProfileHoverDelay)
    {
        const string title = "Show quick profiles on hover";
        const string hoverHelpText = "Shows the configured quick profile after a set delay";
        const string hoverDelayHelpText = "Delay until the profile should be displayed";

        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (UiSharedService.ToggleSwitch("##profiles-show-on-hover", ref showQuickProfilesOnHover))
        {
            _ctx.Mediator.Publish(new ClearProfileUserDataMessage());
            _ctx.ConfigService.Current.ShowQuickProfilesOnHover = showQuickProfilesOnHover;
            _ctx.ConfigService.Save();
        }

        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, hoverHelpText);

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        using (ImRaii.Disabled(!showQuickProfilesOnHover))
        {
            ImGui.SetCursorPosX(layout.ContentStartX);
            if (UiSharedService.SliderFloat(
                    "Hover Delay",
                    ref quickProfileHoverDelay,
                    QuickProfileHoverSettings.MinimumDelaySeconds,
                    QuickProfileHoverSettings.MaximumDelaySeconds))
            {
                _ctx.ConfigService.Current.QuickProfileHoverDelay = quickProfileHoverDelay;
                _ctx.ConfigService.Save();
            }

            DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, hoverDelayHelpText);
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawQuickProfilePlacementCard(ref bool quickProfileOnRight)
    {
        const string title = "Quick profiles on the right";
        const string placementHelpText = "Shows quick profiles on the right side of the main UI";

        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (UiSharedService.ToggleSwitch("##quick-profiles-right", ref quickProfileOnRight))
        {
            _ctx.ConfigService.Current.QuickProfileOnRight = quickProfileOnRight;
            _ctx.ConfigService.Save();
            _ctx.Mediator.Publish(new QuickProfilePlacementChangedMessage());
        }

        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, placementHelpText);

        EndSettingsCard(title, accent, layout);
    }

    private void DrawColorsSection(string? unifiedSection = null)
    {
        var useLightlessRedesign = _ctx.ConfigService.Current.UseLightlessRedesign;

        using var colorsSection = BeginGeneralSection("Colors", unifiedSection);
        if (colorsSection.Visible)
        {
            SubcategoryChip.Draw("UI Theme Colors", UIColors.Get("LightlessYellow"));

            var colorNames = new[]
            {
                ("LightlessPurple", "Primary Purple", "Section titles and dividers"),
                ("LightlessPurpleActive", "Primary Purple (Active)", "Active tabs and hover highlights"),
                ("LightlessPurpleDefault", "Primary Purple (Inactive)", "Inactive tabs and default dividers"),
                ("LightlessBlue", "Secondary Blue", "Secondary title colors, visable pairs"),
                ("LightlessGreen", "Success Green", "Join buttons and success messages"),
                ("LightlessYellow", "Warning Yellow", "Warning colors"),
                ("LightlessOrange", "Performance Orange", "Performance notifications and warnings"),
                ("PairBlue", "Syncshell Blue", "Syncshell headers, toggle highlights, and moderator actions"),
                ("DimRed", "Error Red", "Error and offline colors"),
                ("HeaderGradientTop", "Header Gradient (Top)", "Top color of the animated header background"),
                ("HeaderGradientBottom", "Header Gradient (Bottom)", "Bottom color of the animated header background"),
                ("HeaderStaticStar", "Header Stars", "Tint color for the static background stars in the header"),
                ("HeaderShootingStar", "Header Shooting Star", "Tint color for the shooting star effect"),
            };

            var tableAccent = UIColors.Get("LightlessYellow");
            var headerHeight = SettingsGridTable.CalcCellHeight(ImGui.GetTextLineHeight(), true, _settingsColorTableStyle);
            var rowHeight = SettingsGridTable.CalcCellHeight(MathF.Max(ImGui.GetFrameHeight(), ImGui.GetTextLineHeight()), false, _settingsColorTableStyle);
            var backdropPadding = SettingsGridTable.GetBackdropPadding(_settingsColorTableStyle);
            var tableMin = ImGui.GetCursorScreenPos() + new Vector2(backdropPadding, backdropPadding);
            var tableWidth = MathF.Max(1f, ImGui.GetContentRegionAvail().X - (backdropPadding * 2f));
            var tableHeight = headerHeight + (rowHeight * colorNames.Length);
            SettingsGridTable.DrawBackdrop(
                tableMin,
                tableWidth,
                tableHeight,
                tableAccent,
                _settingsColorTableStyle);

            ImGui.SetCursorScreenPos(tableMin);
            using var colorTablePadding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, Vector2.Zero);
            if (ImGui.BeginTable("##ColorTable", 3,
                    ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoHostExtendX,
                    new Vector2(tableWidth, tableHeight)))
            {
                ImGui.TableSetupColumn("Color", ImGuiTableColumnFlags.WidthFixed, 304f * ImGuiHelpers.GlobalScale);
                ImGui.TableSetupColumn("Description", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Reset", ImGuiTableColumnFlags.WidthFixed, 56f * ImGuiHelpers.GlobalScale);
                DrawSettingsGridHeaderRow(tableAccent, "Color", "Description", "Reset");

                foreach (var (colorKey, displayName, description) in colorNames)
                {
                    DrawUiThemeColorRow(colorKey, displayName, description, tableAccent);
                }

                ImGui.EndTable();
            }

            ImGui.Dummy(new Vector2(0f, backdropPadding + ImGui.GetStyle().ItemSpacing.Y));
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Undo, "Reset All Theme Colors"))
            {
                UIColors.ResetAll();
            }

            _ctx.UiShared.DrawHelpText("This will reset all theme colors to their default values");

            ImGui.Spacing();

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurpleDefault"), 1.5f);

            SubcategoryChip.Draw("UI Theme", UIColors.Get("LightlessYellow"));

            DrawStandaloneToggleCard(
                "Use the redesign of the UI for Lightless client",
                "##use-lightless-redesign",
                ref useLightlessRedesign,
                value =>
                {
                    _ctx.ConfigService.Current.UseLightlessRedesign = value;
                    _ctx.ConfigService.Save();
                });

            DrawMainWindowHeaderGradientOpacityCard();

            var usePairColoredUIDs = _ctx.ConfigService.Current.useColoredUIDs;

            DrawColoredUidToggleCard(ref usePairColoredUIDs);

            DrawThemeOverridesSection();

            colorsSection.CloseWithSeparator(UIColors.Get("LightlessPurple"));
        }
    }

    private void DrawMainWindowHeaderGradientOpacityCard()
    {
        const string title = "Main window header gradient opacity";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var opacity = Math.Clamp(_ctx.ConfigService.Current.MainWindowHeaderGradientOpacity, 0f, 1f);

        ImGui.SetNextItemWidth(MathF.Min(layout.ContentWidth, 260f * layout.Scale));
        if (UiSharedService.SliderFloat("##main-window-header-gradient-opacity", ref opacity, 0f, 1f, "%.2f"))
        {
            _ctx.ConfigService.Current.MainWindowHeaderGradientOpacity = opacity;
            _ctx.ConfigService.Save();
        }

        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            _ctx.ConfigService.Current.MainWindowHeaderGradientOpacity = _defaultConfig.MainWindowHeaderGradientOpacity;
            _ctx.ConfigService.Save();
        }

        if (ImGui.IsItemHovered())
            UiSharedService.DrawLightlessTooltipText($"Right click to reset to default ({_defaultConfig.MainWindowHeaderGradientOpacity:F2}).");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawColoredUidToggleCard(ref bool usePairColoredUIDs)
    {
        const string title = "Toggle the colored UID's in pair list";
        const string helpText = "This changes the vanity colored UID's in pair list.";

        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (UiSharedService.ToggleSwitch("##toggle-colored-uids", ref usePairColoredUIDs))
        {
            _ctx.ConfigService.Current.useColoredUIDs = usePairColoredUIDs;
            _ctx.ConfigService.Save();
        }

        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, helpText);

        EndSettingsCard(title, accent, layout);
    }

    private void DrawThemeOverridesSection()
    {
        SubcategoryChip.Draw("Lightless Theme Overrides", UIColors.Get("LightlessYellow"));
        _ctx.UiShared.DrawHelpText("Adjust the Lightless redesign theme. Overrides only apply when the redesign is enabled.");

        if (!_ctx.ConfigService.Current.UseLightlessRedesign)
            UiSharedService.ColorTextWrapped("The Lightless redesign is currently disabled. Enable it to see these changes take effect.", UIColors.Get("DimRed"));

        var tableAccent = UIColors.Get("LightlessYellow");
        var headerHeight = SettingsGridTable.CalcCellHeight(ImGui.GetTextLineHeight(), true, _settingsColorTableStyle);
        var rowHeight = SettingsGridTable.CalcCellHeight(ImGui.GetFrameHeight(), false, _settingsColorTableStyle);
        var rowCount = 3 + MainStyle.ColorOptions.Count + MainStyle.Vector2Options.Count + MainStyle.FloatOptions.Count;
        var backdropPadding = SettingsGridTable.GetBackdropPadding(_settingsColorTableStyle);
        var tableMin = ImGui.GetCursorScreenPos() + new Vector2(backdropPadding, backdropPadding);
        var tableWidth = MathF.Max(1f, ImGui.GetContentRegionAvail().X - (backdropPadding * 2f));
        var tableHeight = headerHeight + (rowHeight * rowCount);
        SettingsGridTable.DrawBackdrop(
            tableMin,
            tableWidth,
            tableHeight,
            tableAccent,
            _settingsColorTableStyle);

        ImGui.SetCursorScreenPos(tableMin);
        using var themeTablePadding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, Vector2.Zero);
        const ImGuiTableFlags flags = ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoHostExtendX;
        if (!ImGui.BeginTable("##ThemeOverridesTable", 3, flags, new Vector2(tableWidth, tableHeight)))
            return;

        ImGui.TableSetupColumn("Element", ImGuiTableColumnFlags.WidthFixed, 325f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Reset", ImGuiTableColumnFlags.WidthFixed, 72f * ImGuiHelpers.GlobalScale);
        DrawSettingsGridHeaderRow(tableAccent, "Element", "Value", "Reset");

        DrawThemeCategoryRow("Colors", tableAccent);
        foreach (var option in MainStyle.ColorOptions)
            DrawThemeColorRow(option, tableAccent);

        DrawThemeCategoryRow("Spacing & Padding", tableAccent);
        foreach (var option in MainStyle.Vector2Options)
            DrawThemeVectorRow(option, tableAccent);

        DrawThemeCategoryRow("Rounding & Sizes", tableAccent);
        foreach (var option in MainStyle.FloatOptions)
            DrawThemeFloatRow(option, tableAccent);

        ImGui.EndTable();
        ImGui.Dummy(new Vector2(0f, backdropPadding + ImGui.GetStyle().ItemSpacing.Y));
    }

    private static void DrawThemeCategoryRow(string label, Vector4 accentColor)
    {
        var contentHeight = ImGui.GetTextLineHeight();
        var rowHeight = SettingsGridTable.CalcCellHeight(contentHeight, true, _settingsColorTableStyle);

        ImGui.TableNextRow(0, rowHeight);
        for (var column = 0; column < 3; column++)
        {
            ImGui.TableSetColumnIndex(column);
            var cellMin = ImGui.GetCursorScreenPos();
            var cellWidth = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
            SettingsGridTable.DrawCell(cellMin, cellWidth, rowHeight, accentColor, true, _settingsColorTableStyle);
            if (column != 0)
                continue;

            ImGui.SetCursorScreenPos(SettingsGridTable.GetContentStart(cellMin, cellWidth, rowHeight, contentHeight, _settingsColorTableStyle));
            using (ImRaii.PushColor(ImGuiCol.Text, accentColor))
            {
                ImGui.TextUnformatted(label);
            }
        }
    }

    private void DrawThemeColorRow(MainStyle.StyleColorOption option, Vector4 accentColor)
    {
        var controlHeight = ImGui.GetFrameHeight();
        var rowHeight = SettingsGridTable.CalcCellHeight(controlHeight, false, _settingsColorTableStyle);
        ImGui.TableNextRow(0, rowHeight);

        DrawSettingsCell(0, rowHeight, accentColor, controlHeight);
        ImGui.TextUnformatted(option.Label);
        var showTooltip = ImGui.IsItemHovered();

        var tooltip = string.Empty;
        if (!string.IsNullOrEmpty(option.Description))
            tooltip = option.Description;

        var overrides = _ctx.ThemeConfigService.Current.StyleOverrides;
        overrides.TryGetValue(option.Key, out var existing);

        if (!string.IsNullOrEmpty(option.UiColorKey))
        {
            if (!string.IsNullOrEmpty(tooltip))
                tooltip += "\n";
            tooltip += $"Default uses UIColors[\"{option.UiColorKey}\"]";

            ImGui.SameLine();
            ImGui.TextDisabled($"(UIColors.{option.UiColorKey})");
            if (ImGui.IsItemHovered())
                showTooltip = true;
        }

        var (cellMin, cellWidth) = DrawSettingsCell(2, rowHeight, accentColor);
        if (DrawGridCellResetButton($"reset-cell-theme-override-{option.Key}", cellMin, cellWidth, rowHeight, accentColor, existing?.Color is null))
        {
            UpdateStyleOverride(option.Key, entry =>
            {
                entry.Color = null;
                entry.Float = null;
                entry.Vector2 = null;
            });

            existing = null;
        }

        if (showTooltip && !string.IsNullOrEmpty(tooltip))
            UiSharedService.DrawLightlessTooltipText(tooltip);

        var defaultColor = MainStyle.NormalizeColorVector(option.DefaultValue());
        var current = existing?.Color is { } packed ? SettingsHelper.PackedThemeColorToVector4(packed) : defaultColor;
        var edit = current;

        DrawSettingsCell(1, rowHeight, accentColor, controlHeight);
        if (ImGui.ColorEdit4($"##theme-color-{option.Key}", ref edit, ImGuiColorEditFlags.AlphaPreviewHalf))
        {
            UpdateStyleOverride(option.Key, entry =>
            {
                entry.Color = SettingsHelper.ThemeVector4ToPackedColor(edit);
                entry.Float = null;
                entry.Vector2 = null;
            });
        }
    }

    private void DrawThemeVectorRow(MainStyle.StyleVector2Option option, Vector4 accentColor)
    {
        var controlHeight = ImGui.GetFrameHeight();
        var rowHeight = SettingsGridTable.CalcCellHeight(controlHeight, false, _settingsColorTableStyle);
        ImGui.TableNextRow(0, rowHeight);

        DrawSettingsCell(0, rowHeight, accentColor, controlHeight);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(option.Label);
        if (!string.IsNullOrEmpty(option.Description) && ImGui.IsItemHovered())
            UiSharedService.DrawLightlessTooltipText(option.Description);

        var overrides = _ctx.ThemeConfigService.Current.StyleOverrides;
        overrides.TryGetValue(option.Key, out var existing);

        var (cellMin, cellWidth) = DrawSettingsCell(2, rowHeight, accentColor);
        if (DrawGridCellResetButton($"reset-cell-theme-vector-{option.Key}", cellMin, cellWidth, rowHeight, accentColor, existing?.Vector2 is null))
        {
            UpdateStyleOverride(option.Key, entry =>
            {
                entry.Vector2 = null;
                entry.Color = null;
                entry.Float = null;
            });
            existing = null;
        }

        var defaultValue = option.DefaultValue();
        var current = existing?.Vector2 is { } vectorOverride ? (Vector2)vectorOverride : defaultValue;
        var edit = current;

        var inputCell = DrawSettingsCell(1, rowHeight, accentColor, controlHeight);
        ImGui.SetNextItemWidth(SettingsGridTable.GetInnerWidth(inputCell.Width, _settingsColorTableStyle));
        if (ImGui.DragFloat2($"##theme-vector-{option.Key}", ref edit, option.Speed))
        {
            if (option.Min is { } min)
                edit = Vector2.Max(edit, min);
            if (option.Max is { } max)
                edit = Vector2.Min(edit, max);

            UpdateStyleOverride(option.Key, entry =>
            {
                entry.Vector2 = new Vector2Config(edit.X, edit.Y);
                entry.Color = null;
                entry.Float = null;
            });
        }
    }

    private void DrawThemeFloatRow(MainStyle.StyleFloatOption option, Vector4 accentColor)
    {
        var controlHeight = ImGui.GetFrameHeight();
        var rowHeight = SettingsGridTable.CalcCellHeight(controlHeight, false, _settingsColorTableStyle);
        ImGui.TableNextRow(0, rowHeight);

        DrawSettingsCell(0, rowHeight, accentColor, controlHeight);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(option.Label);
        if (!string.IsNullOrEmpty(option.Description) && ImGui.IsItemHovered())
            UiSharedService.DrawLightlessTooltipText(option.Description);

        var overrides = _ctx.ThemeConfigService.Current.StyleOverrides;
        overrides.TryGetValue(option.Key, out var existing);

        var (cellMin, cellWidth) = DrawSettingsCell(2, rowHeight, accentColor);
        if (DrawGridCellResetButton($"reset-cell-theme-float-{option.Key}", cellMin, cellWidth, rowHeight, accentColor, existing?.Float is null))
        {
            UpdateStyleOverride(option.Key, entry =>
            {
                entry.Float = null;
                entry.Color = null;
                entry.Vector2 = null;
            });
            existing = null;
        }

        var current = existing?.Float ?? option.DefaultValue;
        var edit = current;

        var min = option.Min ?? float.MinValue;
        var max = option.Max ?? float.MaxValue;

        var inputCell = DrawSettingsCell(1, rowHeight, accentColor, controlHeight);
        ImGui.SetNextItemWidth(SettingsGridTable.GetInnerWidth(inputCell.Width, _settingsColorTableStyle));
        if (ImGui.DragFloat($"##theme-float-{option.Key}", ref edit, option.Speed, min, max, "%.2f"))
        {
            if (option.Min.HasValue)
                edit = MathF.Max(option.Min.Value, edit);
            if (option.Max.HasValue)
                edit = MathF.Min(option.Max.Value, edit);

            UpdateStyleOverride(option.Key, entry =>
            {
                entry.Float = edit;
                entry.Color = null;
                entry.Vector2 = null;
            });
        }
    }

    private void UpdateStyleOverride(string key, Action<UiStyleOverride> updater)
    {
        var overrides = _ctx.ThemeConfigService.Current.StyleOverrides;

        overrides.TryGetValue(key, out var current);
        var entry = new UiStyleOverride
        {
            Color = current?.Color,
            Float = current?.Float,
            Vector2 = current?.Vector2,
        };
        updater(entry);

        if (entry.IsEmpty)
            overrides.TryRemove(key, out _);
        else
            overrides[key] = entry;

        _ctx.ThemeConfigService.Save();
    }

    private void DrawServerInfoBarSection(string? unifiedSection = null)
    {
        using var serverInfoSection = BeginGeneralSection("Server Info Bar", unifiedSection);
        if (serverInfoSection.Visible)
        {
            DrawServerInfoBarBehaviorCard();
            var useColorsInDtr = _ctx.ConfigService.Current.UseColorsInDtr;

            if (UiSharedService.ToggleSwitch("Color-code the Server Info Bar entry according to status", ref useColorsInDtr))
            {
                _ctx.ConfigService.Current.UseColorsInDtr = useColorsInDtr;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText(
                "This will color the Server Info Bar entry based on connection status and visible pairs.");

            using (ImRaii.Disabled(!useColorsInDtr))
                DrawDtrColorTable("##ServerInfoBarColorTable", ServerColorSettings);

            serverInfoSection.CloseWithSeparator(UIColors.Get("LightlessPurple"));
        }
    }

    private void DrawNameplateSection(string? unifiedSection = null)
    {
        using var nameplateSection = BeginGeneralSection("Nameplate", unifiedSection);
        if (nameplateSection.Visible)
        {
            SubcategoryChip.Draw("Nameplate Colors", UIColors.Get("LightlessPurple"));

            var nameColorsEnabled = _ctx.ConfigService.Current.IsNameplateColorsEnabled;
            var nameColors = _ctx.ConfigService.Current.NameplateColors;
            var isFriendOverride = _ctx.ConfigService.Current.overrideFriendColor;
            var isPartyOverride = _ctx.ConfigService.Current.overridePartyColor;

            DrawNameplateColorOverrideCard(ref nameColorsEnabled, ref nameColors, ref isFriendOverride, ref isPartyOverride);

            nameplateSection.CloseWithSeparator(UIColors.Get("LightlessPurple"));
        }
    }

    private void DrawNameplateColorOverrideCard(
        ref bool nameColorsEnabled,
        ref DtrColors nameColors,
        ref bool isFriendOverride,
        ref bool isPartyOverride)
    {
        const string title = "Override name color of visible paired players";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (UiSharedService.ToggleSwitch("##nameplate-name-colors-enabled", ref nameColorsEnabled))
        {
            _ctx.ConfigService.Current.IsNameplateColorsEnabled = nameColorsEnabled;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "This will override the nameplate colors for visible paired players in-game.");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        using (ImRaii.Disabled(!nameColorsEnabled))
        {
            ImGui.SetCursorPosX(layout.ContentStartX);
            var textOverride = _ctx.ConfigService.Current.OverrideNameplateTextColor;
            var outlineOverride = _ctx.ConfigService.Current.OverrideNameplateOutlineColor;
            var foreground = nameColors.Foreground;
            var outline = nameColors.Glow;
            var changed = DrawNameplateColorOverride("Custom text color", ref textOverride, ref foreground);
            ImGui.SetCursorPosX(layout.ContentStartX);
            changed |= DrawNameplateColorOverride("Custom outline color", ref outlineOverride, ref outline);
            if (changed)
            {
                nameColors = new(foreground, outline);
                _ctx.ConfigService.Current.OverrideNameplateTextColor = textOverride;
                _ctx.ConfigService.Current.OverrideNameplateOutlineColor = outlineOverride;
                _ctx.ConfigService.Current.NameplateColors = nameColors;
                _ctx.ConfigService.Save();
                _ctx.NameplateService.RequestRedraw();
            }

            ImGui.Dummy(new Vector2(0f, 8f * layout.Scale));
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##nameplate-friend-override",
                "Override friend color",
                ref isFriendOverride,
                value =>
                {
                    _ctx.ConfigService.Current.overrideFriendColor = value;
                    _ctx.ConfigService.Save();
                    _ctx.NameplateService.RequestRedraw();
                });

            ImGui.Dummy(new Vector2(0f, 8f * layout.Scale));
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##nameplate-party-override",
                "Override party color",
                ref isPartyOverride,
                value =>
                {
                    _ctx.ConfigService.Current.overridePartyColor = value;
                    _ctx.ConfigService.Save();
                    _ctx.NameplateService.RequestRedraw();
                });
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawAnimationBonesSection(string? unifiedSection = null)
    {
        using var animationSection = BeginGeneralSection("Animation & Bones", unifiedSection);
        if (animationSection.Visible)
        {
            var cfg = _ctx.ConfigService.Current;

            SubcategoryChip.Draw("Incoming animation handling", UIColors.Get("LightlessBlue"));

            const string title = "Animation validation mode";
            var activeMode = cfg.AnimationValidationModeV2;
            var accent = GetAnimationValidationModeColor(activeMode);
            var layout = BeginSettingsCard(title);

            UiSharedService.TextWrapped("If a pair uses an invalid animation, it can cause crashes. This setting lets you either block or repair invalid animations, so they don't crash you.");

            AddSettingsCardSectionSpacing(layout.ContentStartX);

            var modeIndex = Array.FindIndex(_animationValidationOptions, o => o.Mode == activeMode);
            if (modeIndex < 0) modeIndex = 0;

            var cardOptions = _animationValidationOptions
                .Select(o => new RadioCardOption(o.Label, o.Detail, GetAnimationValidationModeColor(o.Mode)))
                .ToArray();

            var newIndex = RadioCardGroup.Draw("##AnimMode", cardOptions, modeIndex, layout.ContentWidth);
            if (newIndex >= 0)
            {
                cfg.AnimationValidationModeV2 = _animationValidationOptions[newIndex].Mode;
                _ctx.ConfigService.Save();
            }

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            UiSharedService.ColorTextWrapped(
                "Note: These aren't perfect. Some crashes might still slip through.",
                UIColors.Get("LightlessYellow"));

            EndSettingsCard(title, accent, layout);

            animationSection.Close();
        }
    }

    private static Vector4 GetAnimationValidationModeColor(AnimationValidationMode mode)
        => mode switch
        {
            AnimationValidationMode.Off => UIColors.Get("DimRed"),
            AnimationValidationMode.Validate => UIColors.Get("LightlessYellow"),
            AnimationValidationMode.Repair => UIColors.Get("LightlessGreen"),
            _ => UIColors.Get("LightlessPurpleDefault"),
        };

    private void DrawShadersSection(string? unifiedSection = null)
    {
        using var shadersSection = BeginGeneralSection("Shaders", unifiedSection);
        if (shadersSection.Visible)
        {
            SubcategoryChip.Draw("Shader File Options", UIColors.Get("LightlessOrange"));

            bool blockCharacterLegacy = _ctx.ConfigService.Current.BlockCharacterLegacyShpk;
            if (UiSharedService.ToggleSwitch("Block characterlegacy.shpk", ref blockCharacterLegacy))
            {
                _ctx.ConfigService.Current.BlockCharacterLegacyShpk = blockCharacterLegacy;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText(
                "characterlegacy.shpk is a highly experimental shader file used by advanced mod makers. " +
                "If you are getting ReshadeEffectShadderToggler crashes, enable this to block that file from syncing.");

            shadersSection.CloseWithSeparator(UIColors.Get("LightlessPurple"));
        }
    }

    #region DTR Color Helpers

    private static bool DrawNameplateColorOverride(string label, ref bool enabled, ref uint packedColor)
    {
        using var id = ImRaii.PushId(label);
        var changed = ImGui.Checkbox(label, ref enabled);
        UiSharedService.AttachToolTip("Off: keep the game's color. On: use the selected color.");
        ImGui.SameLine();
        using var disabled = ImRaii.Disabled(!enabled);
        var color = SettingsHelper.PackedColorToVector3(packedColor);
        if (ImGui.ColorEdit3("##color", ref color, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel))
        {
            packedColor = SettingsHelper.Vector3ToPackedColor(color);
            changed = true;
        }
        return changed;
    }

    private static (Vector2 Min, float Width) DrawSettingsCell(int column, float rowHeight, Vector4 accent, float? contentHeight = null)
    {
        ImGui.TableSetColumnIndex(column);
        var min = ImGui.GetCursorScreenPos();
        var width = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        SettingsGridTable.DrawCell(min, width, rowHeight, accent, false, _settingsColorTableStyle);
        if (contentHeight.HasValue)
            ImGui.SetCursorScreenPos(SettingsGridTable.GetContentStart(min, width, rowHeight, contentHeight.Value, _settingsColorTableStyle));
        return (min, width);
    }

    private static void DrawSettingsGridHeaderRow(Vector4 accentColor, params ReadOnlySpan<string> headers)
    {
        var contentHeight = ImGui.GetTextLineHeight();
        var rowHeight = SettingsGridTable.CalcCellHeight(contentHeight, true, _settingsColorTableStyle);
        var headerTextColor = Vector4.Lerp(ImGuiColors.DalamudWhite, accentColor, 0.22f);

        ImGui.TableNextRow(0, rowHeight);
        for (var i = 0; i < headers.Length; i++)
        {
            ImGui.TableSetColumnIndex(i);
            var cellMin = ImGui.GetCursorScreenPos();
            var cellWidth = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
            SettingsGridTable.DrawCell(cellMin, cellWidth, rowHeight, accentColor, true, _settingsColorTableStyle);
            ImGui.SetCursorScreenPos(SettingsGridTable.GetContentStart(cellMin, cellWidth, rowHeight, contentHeight, _settingsColorTableStyle));
            using (ImRaii.PushColor(ImGuiCol.Text, headerTextColor))
            {
                ImGui.TextUnformatted(headers[i]);
            }
        }
    }

    private void DrawUiThemeColorRow(string key, string label, string description, Vector4 accentColor)
    {
        var controlHeight = ImGui.GetFrameHeight();
        var rowHeight = SettingsGridTable.CalcCellHeight(controlHeight, false, _settingsColorTableStyle);

        ImGui.TableNextRow(0, rowHeight);

        DrawSettingsCell(0, rowHeight, accentColor, controlHeight);

        var colorValue = UIColors.Get(key);
        if (ImGui.ColorEdit4($"##theme-color-{key}", ref colorValue, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaPreviewHalf))
        {
            UIColors.Set(key, colorValue);
        }
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);

        DrawSettingsCell(1, rowHeight, accentColor, controlHeight);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(description);

        var (cellMin, cellWidth) = DrawSettingsCell(2, rowHeight, accentColor);

        using var resetId = ImRaii.PushId($"theme-reset-{key}");
        var isCustom = UIColors.IsCustom(key);
        if (DrawGridCellResetButton($"reset-cell-theme-{key}", cellMin, cellWidth, rowHeight, accentColor, !isCustom))
            UIColors.Reset(key);

        UiSharedService.AttachToolTip(isCustom
            ? "Reset this color to default"
            : "Color is already at default value");
    }

    private sealed record DtrColorSetting(string Id, string Label, string Description,
        Func<LightlessConfig, DtrColors> Read, Action<LightlessConfig, DtrColors> Write);

    private static readonly DtrColorSetting[] LightfinderColorSettings =
    [
        new("enabled", "Enabled", "Displayed when Lightfinder is active.",
            static config => config.DtrColorsLightfinderEnabled, static (config, value) => config.DtrColorsLightfinderEnabled = value),
        new("disabled", "Disabled", "Shown when Lightfinder is turned off.",
            static config => config.DtrColorsLightfinderDisabled, static (config, value) => config.DtrColorsLightfinderDisabled = value),
        new("cooldown", "Cooldown", "Displayed while Lightfinder is on cooldown.",
            static config => config.DtrColorsLightfinderCooldown, static (config, value) => config.DtrColorsLightfinderCooldown = value),
        new("unavailable", "Unavailable", "Used when Lightfinder is not available on the current server.",
            static config => config.DtrColorsLightfinderUnavailable, static (config, value) => config.DtrColorsLightfinderUnavailable = value),
    ];

    private static readonly DtrColorSetting[] ServerColorSettings =
    [
        new("server-default", "Default", "Displayed when connected without any special status.",
            static config => config.DtrColorsDefault, static (config, value) => config.DtrColorsDefault = value),
        new("server-not-connected", "Not Connected", "Shown while disconnected from the Lightless server.",
            static config => config.DtrColorsNotConnected, static (config, value) => config.DtrColorsNotConnected = value),
        new("server-pairs", "Pairs in Range", "Used when nearby paired players are detected.",
            static config => config.DtrColorsPairsInRange, static (config, value) => config.DtrColorsPairsInRange = value),
    ];

    private void DrawDtrColorTable(string id, ReadOnlySpan<DtrColorSetting> settings, bool swapChannels = false)
    {
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, Vector2.Zero);
        var accent = UIColors.Get("LightlessPurple");
        var headerHeight = SettingsGridTable.CalcCellHeight(ImGui.GetTextLineHeight(), true, _settingsColorTableStyle);
        var rowHeight = SettingsGridTable.CalcCellHeight(MathF.Max(ImGui.GetFrameHeight(), ImGui.GetTextLineHeight()), false, _settingsColorTableStyle);
        var inset = SettingsGridTable.GetBackdropPadding(_settingsColorTableStyle);
        var min = ImGui.GetCursorScreenPos() + new Vector2(inset);
        var size = new Vector2(MathF.Max(1f, ImGui.GetContentRegionAvail().X - 2f * inset), headerHeight + rowHeight * settings.Length);
        SettingsGridTable.DrawBackdrop(min, size.X, size.Y, accent, _settingsColorTableStyle);
        ImGui.SetCursorScreenPos(min);

        using (var table = ImRaii.Table(id, 3, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoHostExtendX, size))
        {
            if (table)
            {
                ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 224f * ImGuiHelpers.GlobalScale);
                ImGui.TableSetupColumn("Description", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Reset", ImGuiTableColumnFlags.WidthFixed, 56f * ImGuiHelpers.GlobalScale);
                DrawSettingsGridHeaderRow(accent, "Status", "Description", "Reset");

                var config = _ctx.ConfigService.Current;
                foreach (var setting in settings)
                {
                    var colors = ConvertChannels(setting.Read(config));
                    var defaults = ConvertChannels(setting.Read(_defaultConfig));
                    if (DrawDtrColorRow(setting, ref colors, defaults, accent))
                    {
                        setting.Write(config, ConvertChannels(colors));
                        _ctx.ConfigService.Save();
                    }
                }
            }
        }
        ImGui.Dummy(new Vector2(0f, inset + ImGui.GetStyle().ItemSpacing.Y));

        DtrColors ConvertChannels(DtrColors value) => swapChannels ? value.SwapChannels() : value;
    }

    private static bool DrawDtrColorRow(DtrColorSetting setting, ref DtrColors colors, DtrColors defaultDisplay, Vector4 accentColor)
    {
        var controlHeight = ImGui.GetFrameHeight();
        var rowHeight = SettingsGridTable.CalcCellHeight(controlHeight, false, _settingsColorTableStyle);

        ImGui.TableNextRow(0, rowHeight);

        DrawSettingsCell(0, rowHeight, accentColor, controlHeight);
        bool edited;
        using (ImRaii.PushId(setting.Id))
        {
            edited = SettingsHelper.DrawDtrColorEditors(ref colors);
            ImGui.SameLine(0.0f, ImGui.GetStyle().ItemInnerSpacing.X);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(setting.Label);
        }

        DrawSettingsCell(1, rowHeight, accentColor, controlHeight);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(setting.Description);

        var (cellMin, cellWidth) = DrawSettingsCell(2, rowHeight, accentColor);
        using var resetId = ImRaii.PushId($"reset-{setting.Id}");
        var isDefault = colors == defaultDisplay;
        if (DrawGridCellResetButton($"reset-cell-{setting.Id}", cellMin, cellWidth, rowHeight, accentColor, isDefault))
        {
            colors = defaultDisplay;
            edited = true;
        }

        UiSharedService.AttachToolTip(isDefault ? "Colors already match the default value." : "Reset these colors to their default values.");
        return edited;
    }

    private static bool DrawGridCellResetButton(string id, Vector2 cellMin, float cellWidth, float cellHeight, Vector4 accentColor, bool disabled)
    {
        var (panelMin, panelMax) = SettingsGridTable.GetCellPanelRect(cellMin, cellWidth, cellHeight, _settingsColorTableStyle);
        var size = panelMax - panelMin;
        var drawList = ImGui.GetWindowDrawList();
        var scale = ImGuiHelpers.GlobalScale;

        ImGui.SetCursorScreenPos(panelMin);

        using var disabledScope = ImRaii.Disabled(disabled);
        var pressed = ImGui.InvisibleButton(id, size);
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();

        var baseFill = Vector4.Lerp(new Vector4(0.10f, 0.10f, 0.12f, 0.98f), accentColor, 0.08f);
        var hoverFill = Vector4.Lerp(baseFill, accentColor, 0.16f);
        var activeFill = Vector4.Lerp(baseFill, accentColor, 0.24f);
        var fill = disabled
            ? new Vector4(baseFill.X, baseFill.Y, baseFill.Z, 0.55f)
            : active
                ? activeFill
                : hovered
                    ? hoverFill
                    : baseFill;
        var border = disabled
            ? accentColor with { W = 0.18f }
            : accentColor with { W = hovered || active ? 0.58f : 0.38f };
        var iconColor = disabled
            ? ImGuiColors.DalamudGrey3
            : hovered || active
                ? ImGuiColors.DalamudWhite
                : Vector4.Lerp(ImGuiColors.DalamudWhite, accentColor, 0.24f);

        drawList.AddRectFilled(panelMin, panelMax, ImGui.GetColorU32(fill), 0f);
        drawList.AddRect(panelMin, panelMax, ImGui.GetColorU32(border), 0f, ImDrawFlags.None, 1f * scale);

        var icon = FontAwesomeIcon.Undo.ToIconString();
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, iconColor))
        {
            var iconSize = ImGui.CalcTextSize(icon);
            var iconPos = new Vector2(
                MathF.Round(panelMin.X + MathF.Max(0f, (size.X - iconSize.X) * 0.5f)),
                MathF.Round(panelMin.Y + MathF.Max(0f, (size.Y - iconSize.Y) * 0.5f)));
            drawList.AddText(UiBuilder.IconFont, UiBuilder.IconFont.FontSize, iconPos, ImGui.GetColorU32(iconColor), icon);
        }

        return pressed && !disabled;
    }

    #endregion

    private struct GeneralSectionScope : IDisposable
    {
        public bool Visible { get; }

        public GeneralSectionScope(bool visible)
        {
            Visible = visible;
        }

        public void Close()
        {
        }

        public void CloseWithSeparator(Vector4 color)
        {
        }

        public void Dispose()
        {
        }
    }
}
