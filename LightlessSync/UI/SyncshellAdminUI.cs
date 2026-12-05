using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using ImSharp;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Profiles;
using LightlessSync.UI.Services;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using System.Globalization;
using System.Numerics;
using LightlessSync.UI.Tooltips;

namespace LightlessSync.UI;

public class SyncshellAdminUI : WindowMediatorSubscriberBase
{
    // Fields
    private readonly ApiController _apiController;
    private readonly List<string> _oneTimeInvites = [];
    private readonly LightlessProfileManager _lightlessProfileManager;
    private readonly UiSharedService _uiSharedService;
    private readonly PairUiService _pairUiService;
    private List<BannedGroupUserDto> _bannedUsers = [];
    private LightlessGroupProfileData? _profileData = null;
    private string _userSearchFilter = string.Empty;
    private IDalamudTextureWrap? _pfpTextureWrap;
    private string _profileDescription = string.Empty;
    private int _multiInvites;
    private string _newPassword;
    private string? _passwordChangeError;
    private Task<bool>? _passwordChangeTask;
    private Task<List<string>>? _inviteCreationTask;
    private bool _copyInviteOnCompletion;
    private string? _inviteCreationError;
    private Task<int>? _pruneTestTask;
    private Task<int>? _pruneTask;
    private int _pruneDays = 14;
    private int? _pruneTestDays;

    // Ban management fields
    private Task<List<BannedGroupUserDto>>? _bannedUsersTask;
    private bool _bannedUsersLoaded;
    private string? _bannedUsersLoadError;

    // New ban entry fields
    private string _newBanUid = string.Empty;
    private string _newBanReason = string.Empty;
    private Task<(bool Success, string? Error)>? _newBanTask;
    private string? _newBanError;

    // Ban editing fields
    private string? _editingBanUid;
    private readonly Dictionary<string, string> _banReasonEdits = new(StringComparer.Ordinal);
    private string? _banEditError;
    private Task<(bool Success, string? Error)>? _banReasonSaveTask;
    private Task? _unbanTask;
    private string? _unbanError;

    // Prune settings fields
    private Task<GroupPruneSettingsDto>? _pruneSettingsTask;
    private bool? _pruneSettingsAvailable;
    private bool _autoPruneEnabled;
    private int _autoPruneDays = 14;
    private Task? _pruneSettingsSaveTask;
    private string? _pruneSettingsSaveError;

    // Group user management fields
    private Task<List<GroupUserDto>>? _groupUsersTask;
    private bool _groupUsersLoaded;
    private string? _groupUsersLoadError;
    private List<GroupUserDto> _groupUsers = [];
    private Task? _adminMutationTask;
    private bool _refreshBansAfterAdminMutation;
    private bool _closeAfterAdminMutation;
    private string? _adminMutationError;

    // Cache for admin rows to avoid unnecessary allocations and sorting
    private List<UserRow> _adminRowsCache = [];
    private PairCollectionView? _adminRowsSnapshot;
    private List<GroupUserDto>? _adminRowsUsers;
    private string? _adminRowsFilter;

    /// <summary>
    /// User row data structure for displaying user information in the admin panel.
    /// </summary>
    /// <param name="Member">The group user data.</param>
    /// <param name="Pair">The associated pair data.</param>
    private sealed record UserRow(GroupUserDto Member, Pair? Pair)
    {
        public string Uid => Member.User.UID;
        public UserData User => Pair?.UserData ?? Member.User;
        public GroupPairUserInfo UserInfo => Member.GroupUserInfo;
        public bool IsOnline => Pair?.IsOnline ?? false;
        public string? Note => Pair?.GetNote();
        public string? PlayerName => Pair?.PlayerName;
        public bool FromFinder => Member.FromFinder;
        public DateTime? JoinedOn => Member.JoinedOn;
        public string SortName => Note ?? User.AliasOrUID ?? Uid;

        public string DisplayName
            => string.IsNullOrWhiteSpace(Note)
                ? (User.AliasOrUID ?? Uid)
                : $"{Note} ({User.AliasOrUID ?? Uid})";
    }

    public SyncshellAdminUI(ILogger<SyncshellAdminUI> logger, LightlessMediator mediator, ApiController apiController,
        UiSharedService uiSharedService, PairUiService pairUiService, GroupFullInfoDto groupFullInfo, PerformanceCollectorService performanceCollectorService, LightlessProfileManager lightlessProfileManager)
        : base(logger, mediator, "Syncshell Admin Panel (" + groupFullInfo.GroupAliasOrGID + ")", performanceCollectorService)
    {
        GroupFullInfo = groupFullInfo;
        _apiController = apiController;
        _uiSharedService = uiSharedService;
        _lightlessProfileManager = lightlessProfileManager;
        _pairUiService = pairUiService;
        _newPassword = string.Empty;
        _multiInvites = 30;
        IsOpen = true;
        SubscribeUi<ClearProfileGroupDataMessage>((msg) =>
        {
            if (msg.GroupData == null || string.Equals(msg.GroupData.AliasOrGID, GroupFullInfo.Group.AliasOrGID, StringComparison.Ordinal))
            {
                _pfpTextureWrap?.Dispose();
                _pfpTextureWrap = null;
            }
        });
        SizeConstraints = new WindowSizeConstraints()
        {
            MinimumSize = new(700, 500),
            MaximumSize = new(700, 2000),
        };
    }

    public GroupFullInfoDto GroupFullInfo { get; private set; }
    private bool IsOwner => string.Equals(GroupFullInfo.OwnerUID, _apiController.UID, StringComparison.Ordinal);
    private bool IsModerator => GroupFullInfo.GroupUserInfo.IsModerator();
    private bool IsBanMutationActive => _newBanTask != null || _banReasonSaveTask != null || _unbanTask != null;

    private void RefreshGroupFullInfoFromCache()
    {
        var gid = GroupFullInfo.Group.GID;
        var current = _pairUiService.GetSnapshot().Groups
            .FirstOrDefault(g => string.Equals(g.Group.GID, gid, StringComparison.Ordinal));
        if (current != null && !ReferenceEquals(current, GroupFullInfo))
            GroupFullInfo = current;
    }

    protected override void DrawInternal()
    {
        CompleteAdminMutation();
        CompleteBanReasonSave();
        CompleteUnban();
        if (!IsOpen) return;

        RefreshGroupFullInfoFromCache();
        if (!IsModerator && !IsOwner) return;

        _logger.LogTrace("Drawing Syncshell Admin UI for {group}", GroupFullInfo.GroupAliasOrGID);
        var snapshot = _pairUiService.GetSnapshot();
        if (snapshot.GroupsByGid.TryGetValue(GroupFullInfo.Group.GID, out var updatedInfo))
        {
            GroupFullInfo = updatedInfo;
        }

        _profileData = _lightlessProfileManager.GetLightlessGroupProfile(GroupFullInfo.Group, allowNsfw: true);
        using var id = ImRaii.PushId("syncshell_admin_" + GroupFullInfo.GID);

        DrawAdminHeader();

        ImGui.Separator();
        if (!string.IsNullOrWhiteSpace(_adminMutationError))
        {
            UiSharedService.ColorTextWrapped(_adminMutationError, UIColors.Get("DimRed"));
        }
        var perm = GroupFullInfo.GroupPermissions;

        DrawAdminTopBar(perm);
    }

    private void DrawAdminHeader()
    {
        float scale = ImGuiHelpers.GlobalScale;
        var style = ImGui.GetStyle();

        var cursorLocal = ImGui.GetCursorPos();
        var pMin = ImGui.GetCursorScreenPos();
        float width = ImGui.GetContentRegionAvail().X;
        float height = 64f * scale;

        var pMax = new Vector2(pMin.X + width, pMin.Y + height);
        var drawList = ImGui.GetWindowDrawList();

        var purple = UIColors.Get("LightlessPurple");
        var gradLeft = purple.WithAlpha(0.0f);
        var gradRight = purple.WithAlpha(0.85f);

        uint colTopLeft = ImGui.ColorConvertFloat4ToU32(gradLeft);
        uint colTopRight = ImGui.ColorConvertFloat4ToU32(gradRight);
        uint colBottomRight = ImGui.ColorConvertFloat4ToU32(gradRight);
        uint colBottomLeft = ImGui.ColorConvertFloat4ToU32(gradLeft);

        drawList.AddRectFilledMultiColor(
            pMin,
            pMax,
            colTopLeft,
            colTopRight,
            colBottomRight,
            colBottomLeft);

        float accentHeight = 3f * scale;
        var accentMin = new Vector2(pMin.X, pMax.Y - accentHeight);
        var accentMax = new Vector2(pMax.X, pMax.Y);
        var accentColor = UIColors.Get("LightlessBlue");
        uint accentU32 = ImGui.ColorConvertFloat4ToU32(accentColor);
        drawList.AddRectFilled(accentMin, accentMax, accentU32);

        ImGui.InvisibleButton("##adminHeaderHitbox", new Vector2(width, height));

        if (ImGui.IsItemHovered())
        {
            TooltipRenderer.Draw(new TooltipContent(GroupFullInfo.GroupAliasOrGID)
                .Row("Created", GroupFullInfo.Group.CreatedAt?.ToString("yyyy-MM-dd HH:mm:ss 'UTC'") ?? "Unknown"));
        }

        var titlePos = new Vector2(pMin.X + 12f * scale, pMin.Y + 8f * scale);
        ImGui.SetCursorScreenPos(titlePos);

        float titleHeight;
        using (_uiSharedService.UidFont.Push())
        {
            ImGui.TextColored(UIColors.Get("LightlessBlue"), GroupFullInfo.GroupAliasOrGID);
            titleHeight = ImGui.GetTextLineHeightWithSpacing();
        }

        var subtitlePos = new Vector2(
            pMin.X + 12f * scale,
            titlePos.Y + titleHeight - 2f * scale);

        ImGui.SetCursorScreenPos(subtitlePos);
        ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);
        ImGui.TextUnformatted("Administrative Panel");
        ImGui.PopStyleColor();

        string roleLabel = IsOwner ? "Owner" : (IsModerator ? "Moderator" : string.Empty);
        if (!string.IsNullOrEmpty(roleLabel))
        {
            float roleTextW = ImGui.CalcTextSize(roleLabel).X;
            float pillPaddingX = 8f * scale;
            float pillPaddingY = -1f * scale;

            float pillWidth = roleTextW + pillPaddingX * 2f;
            float pillHeight = ImGui.GetTextLineHeight() + pillPaddingY * 2f;

            var pillMin = new Vector2(
                pMax.X - pillWidth - style.WindowPadding.X,
                subtitlePos.Y - pillPaddingY);
            var pillMax = new Vector2(pillMin.X + pillWidth, pillMin.Y + pillHeight);

            var pillBg = IsOwner ? UIColors.Get("LightlessYellow") : UIColors.Get("LightlessOrange");
            uint pillBgU = ImGui.ColorConvertFloat4ToU32(pillBg.WithAlpha(0.9f));

            drawList.AddRectFilled(pillMin, pillMax, pillBgU, 8f * scale);

            ImGui.SetCursorScreenPos(new Vector2(pillMin.X + pillPaddingX, pillMin.Y + pillPaddingY));
            ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("FullBlack"));
            ImGui.TextUnformatted(roleLabel);
            ImGui.PopStyleColor();
        }

        ImGui.SetCursorPos(new Vector2(cursorLocal.X, cursorLocal.Y + height + 6f * scale));
    }

    private void DrawAdminTopBar(GroupPermissions perm)
    {
        var style = ImGui.GetStyle();

        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(12f, 6f) * ImGuiHelpers.GlobalScale);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(10f, style.ItemSpacing.Y));
        ImGui.PushStyleVar(ImGuiStyleVar.TabRounding, 6f * ImGuiHelpers.GlobalScale);

        var baseTab = UIColors.Get("FullBlack").WithAlpha(0.0f);
        var baseTabDim = UIColors.Get("FullBlack").WithAlpha(0.1f);
        var accent = UIColors.Get("LightlessPurple");
        var accentHover = accent.WithAlpha(0.90f);
        var accentActive = accent;

        using (ImRaii.PushColor(ImGuiCol.Tab, baseTab))
        using (ImRaii.PushColor(ImGuiCol.TabHovered, accentHover))
        using (ImRaii.PushColor(ImGuiCol.TabActive, accentActive))
        using (ImRaii.PushColor(ImGuiCol.TabUnfocused, baseTabDim))
        using (ImRaii.PushColor(ImGuiCol.TabUnfocusedActive, accentActive.WithAlpha(0.80f)))
        {
            using var tabbar = ImRaii.TabBar("syncshell_tab_" + GroupFullInfo.GID);

            if (tabbar)
            {
                DrawInvites(perm);
                DrawManagement();
                DrawPermission(perm);
                DrawProfile();
            }
        }

        ImGui.PopStyleVar(3);

        ImGuiHelpers.ScaledDummy(2f);
        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
        ImGuiHelpers.ScaledDummy(2f);
    }

    private void DrawPermission(GroupPermissions perm)
    {
        var permissionTab = ImRaii.TabItem("Permissions");
        if (permissionTab)
        {
            bool isDisableAnimations = perm.IsPreferDisableAnimations();
            bool isDisableSounds = perm.IsPreferDisableSounds();
            bool isDisableVfx = perm.IsPreferDisableVFX();

            ImGui.AlignTextToFramePadding();
            ImGui.Text("Suggest Sound Sync");
            _uiSharedService.BooleanToColoredIcon(!isDisableSounds);
            ImGui.SameLine(230);
            using (ImRaii.PushColor(ImGuiCol.Text, isDisableSounds ? UIColors.Get("PairBlue") : UIColors.Get("DimRed")))
            {
                if (_uiSharedService.IconTextButton(isDisableSounds ? FontAwesomeIcon.VolumeUp : FontAwesomeIcon.VolumeMute,
                isDisableSounds ? "Suggest to enable sound sync" : "Suggest to disable sound sync"))
                {
                    perm.SetPreferDisableSounds(!perm.IsPreferDisableSounds());
                    _ = _apiController.GroupChangeGroupPermissionState(new(GroupFullInfo.Group, perm));
                }
            }

            ImGui.AlignTextToFramePadding();
            ImGui.Text("Suggest Animation Sync");
            _uiSharedService.BooleanToColoredIcon(!isDisableAnimations);
            ImGui.SameLine(230);
            using (ImRaii.PushColor(ImGuiCol.Text, isDisableAnimations ? UIColors.Get("PairBlue") : UIColors.Get("DimRed")))
            {
                if (_uiSharedService.IconTextButton(isDisableAnimations ? FontAwesomeIcon.Running : FontAwesomeIcon.Stop,
                isDisableAnimations ? "Suggest to enable animation sync" : "Suggest to disable animation sync"))
                {
                    perm.SetPreferDisableAnimations(!perm.IsPreferDisableAnimations());
                    _ = _apiController.GroupChangeGroupPermissionState(new(GroupFullInfo.Group, perm));
                }
            }

            ImGui.AlignTextToFramePadding();
            ImGui.Text("Suggest VFX Sync");
            _uiSharedService.BooleanToColoredIcon(!isDisableVfx);
            ImGui.SameLine(230);
            using (ImRaii.PushColor(ImGuiCol.Text, isDisableVfx ? UIColors.Get("PairBlue") : UIColors.Get("DimRed")))
            {
                if (_uiSharedService.IconTextButton(isDisableVfx ? FontAwesomeIcon.Sun : FontAwesomeIcon.Circle,
                isDisableVfx ? "Suggest to enable vfx sync" : "Suggest to disable vfx sync"))
                {
                    perm.SetPreferDisableVFX(!perm.IsPreferDisableVFX());
                    _ = _apiController.GroupChangeGroupPermissionState(new(GroupFullInfo.Group, perm));
                }
            }

            UiSharedService.TextWrapped("Note: those suggested permissions will be shown to users on joining the Syncshell.");
        }
        permissionTab.Dispose();

        if (IsOwner)
        {
            var ownerTab = ImRaii.TabItem("Owner Settings");
            if (ownerTab)
            {
                CompletePasswordChange();
                bool isChatDisabled = perm.IsDisableChat();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("Syncshell Chat");
                _uiSharedService.BooleanToColoredIcon(!isChatDisabled);
                ImGui.SameLine(230);
                using (ImRaii.PushColor(ImGuiCol.Text, isChatDisabled ? UIColors.Get("PairBlue") : UIColors.Get("DimRed")))
                {
                    if (_uiSharedService.IconTextButton(
                        isChatDisabled ? FontAwesomeIcon.Comment : FontAwesomeIcon.Ban,
                        isChatDisabled ? "Enable syncshell chat" : "Disable syncshell chat"))
                    {
                        perm.SetDisableChat(!isChatDisabled);
                        _ = _apiController.GroupChangeGroupPermissionState(new(GroupFullInfo.Group, perm));
                    }
                }
                UiSharedService.AttachToolTip("Disables syncshell chat for all members.");

                ImGuiHelpers.ScaledDummy(6f);

                var hasPassword = GroupFullInfo.Group.HasPassword;
                if (hasPassword)
                {
                    using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessGreen")))
                        ImGui.TextUnformatted("This syncshell has a password.");
                }
                else
                {
                    using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
                        ImGui.TextUnformatted("This syncshell has NO password... anyone with the ID can join.");
                }

                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("Password");
                var availableWidth = ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X;
                var newPwEmpty = string.IsNullOrEmpty(_newPassword);
                string applyLabel;
                bool canApply;
                if (newPwEmpty)
                {
                    applyLabel = "Remove Password";
                    canApply = hasPassword;
                }
                else
                {
                    applyLabel = hasPassword ? "Change Password" : "Set Password";
                    canApply = _newPassword.Length >= 10;
                }
                var buttonSize = _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.Passport, applyLabel);
                var textSize = ImGui.CalcTextSize("Password").X;
                var spacing = ImGui.GetStyle().ItemSpacing.X;
                var passwordChangePending = _passwordChangeTask is not null;

                ImGui.SameLine();
                ImGui.SetNextItemWidth(availableWidth - buttonSize - textSize - spacing * 2);
                using (ImRaii.Disabled(passwordChangePending))
                {
                    ImGui.InputTextWithHint("##changepw", "Type new password (min 10 chars), or leave blank to remove", ref _newPassword, 50);
                }
                ImGui.SameLine();
                using (ImRaii.Disabled(!canApply || passwordChangePending))
                {
                    if (_uiSharedService.IconTextButton(FontAwesomeIcon.Passport, applyLabel))
                    {
                        _passwordChangeError = null;
                        _passwordChangeTask = _apiController.GroupChangePassword(
                            new GroupPasswordDto(GroupFullInfo.Group, _newPassword));
                    }
                }
                UiSharedService.AttachToolTip(
                    "• Type a password (10+ characters) and click to set or change it.\n" +
                    "• Leave the field blank and click to remove the password entirely.\n" +
                    "This action is irreversible.");

                if (!string.IsNullOrWhiteSpace(_passwordChangeError))
                {
                    UiSharedService.ColorTextWrapped(_passwordChangeError, UIColors.Get("DimRed"));
                }

                using (ImRaii.Disabled(_adminMutationTask is { IsCompleted: false }
                    || !UiSharedService.CtrlPressed()
                    || !UiSharedService.ShiftPressed()))
                {
                    if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Delete Syncshell"))
                    {
                        StartAdminMutation(
                            () => _apiController.GroupDelete(new(GroupFullInfo.Group)),
                            closeAfterCompletion: true);
                    }
                }
                UiSharedService.AttachToolTip("Hold CTRL and Shift and click to delete this Syncshell." + Environment.NewLine + "WARNING: this action is irreversible.");
            }
            ownerTab.Dispose();
        }
    }

    private void DrawAutoPruneSettings()
    {
        ImGuiHelpers.ScaledDummy(2f);
        UiSharedService.TextWrapped("Automatic prune (server-side scheduled cleanup of inactive users).");
        CompletePruneSettingsSave();

        switch (PollAutoPruneSettings())
        {
            case null:
                UiSharedService.ColorTextWrapped("Loading prune settings from server...", ImGuiColors.DalamudGrey);
                return;
            case false:
                UiSharedService.ColorTextWrapped("Failed to load auto-prune settings.", UIColors.Get("DimRed"));
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Retweet, "Retry Auto-Prune Settings"))
                    _pruneSettingsAvailable = null;
                return;
        }

        using (ImRaii.Disabled(_pruneSettingsSaveTask is not null))
        {
            bool enabled = _autoPruneEnabled;
            if (ImGui.Checkbox("Enable automatic pruning", ref enabled))
            {
                _autoPruneEnabled = enabled;
                SavePruneSettings();
            }
            UiSharedService.AttachToolTip("When enabled, inactive non-pinned, non-moderator users will be pruned automatically on the server.");

            using (ImRaii.Disabled(!_autoPruneEnabled))
            {
                ImGui.SameLine();
                ImGui.SetNextItemWidth(150);
                _uiSharedService.DrawCombo(
                    "Day(s) of inactivity (gets checked hourly)",
                    [0, 1, 3, 7, 14, 30, 90],
                    (count) => count == 0 ? "2 hours(s)" : count + " day(s)",
                    selected =>
                    {
                        _autoPruneDays = selected;
                        SavePruneSettings();
                    },
                    _autoPruneDays);
            }
        }

        if (!_autoPruneEnabled)
        {
            UiSharedService.ColorTextWrapped(
                "Automatic prune is currently disabled. Enable it and choose an inactivity threshold to let the server clean up inactive users automatically.",
                ImGuiColors.DalamudGrey);
        }

        if (!string.IsNullOrWhiteSpace(_pruneSettingsSaveError))
        {
            UiSharedService.ColorTextWrapped(_pruneSettingsSaveError, UIColors.Get("DimRed"));
        }
    }

    private bool? PollAutoPruneSettings()
    {
        if (_pruneSettingsAvailable.HasValue)
            return _pruneSettingsAvailable;

        var task = _pruneSettingsTask ??= _apiController.GroupGetPruneSettings(new GroupDto(GroupFullInfo.Group));
        if (!task.IsCompleted)
            return null;

        _pruneSettingsTask = null;
        _ = task.Exception;
        if (!task.IsCompletedSuccessfully || task.Result is not { } settings)
            return _pruneSettingsAvailable = false;

        _autoPruneEnabled = settings.AutoPruneEnabled && settings.AutoPruneDays > 0;
        _autoPruneDays = settings.AutoPruneDays > 0 ? settings.AutoPruneDays : 14;
        return _pruneSettingsAvailable = true;
    }

    private void DrawProfile()
    {
        var profileTab = ImRaii.TabItem("Profile");
        if (!profileTab)
            return;

        if (_profileData != null)
        {
            if (!string.Equals(_profileDescription, _profileData.Description, StringComparison.Ordinal))
            {
                _profileDescription = _profileData.Description;
            }

            UiSharedService.TextWrapped("Preview the Syncshell profile in a standalone window.");

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.AddressCard, "Open Syncshell Profile"))
            {
                Mediator.Publish(new GroupProfileOpenStandaloneMessage(GroupFullInfo.Group));
            }
            UiSharedService.AttachToolTip("Opens the standalone Syncshell profile window for this group.");

            ImGuiHelpers.ScaledDummy(2f);
            ImGui.TextDisabled("Profile Flags");
            ImGui.BulletText(_profileData.IsNSFW ? "Marked as NSFW" : "Marked as SFW");
            ImGui.BulletText(_profileData.IsModerationDisabled
                ? "Profile disabled by moderation"
                : _profileData.IsHidden
                    ? "Profile hidden from viewers"
                    : "Profile active");

            ImGuiHelpers.ScaledDummy(2f);
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGuiHelpers.ScaledDummy(2f);

            UiSharedService.TextWrapped("Open the syncshell profile editor to update images, description, tags, and visibility settings.");
            ImGuiHelpers.ScaledDummy(2f);

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.UserEdit, "Open Syncshell Profile Editor"))
            {
                Mediator.Publish(new OpenGroupProfileEditorMessage(GroupFullInfo));
            }
            UiSharedService.AttachToolTip("Launches the editor window and associated live preview for this syncshell.");
        }
        else
        {
            UiSharedService.TextWrapped("Profile information is loading...");
        }

        profileTab.Dispose();
    }

    private void DrawManagement()
    {
        var mgmtTab = ImRaii.TabItem("User Management");
        if (!mgmtTab)
            return;

        ImGuiHelpers.ScaledDummy(3f);

        var style = ImGui.GetStyle();

        var baseTab = UIColors.Get("FullBlack").WithAlpha(0.0f);
        var baseTabDim = UIColors.Get("FullBlack").WithAlpha(0.1f);
        var accent = UIColors.Get("LightlessPurple");
        var accentHover = accent.WithAlpha(0.90f);
        var accentActive = accent;

        //Pushing style vars for inner tab bar
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(10f, 5f) * ImGuiHelpers.GlobalScale);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(8f, style.ItemSpacing.Y));
        ImGui.PushStyleVar(ImGuiStyleVar.TabRounding, 5f * ImGuiHelpers.GlobalScale);

        try
        {
            //Pushing color stack for inner tab bar
            using (ImRaii.PushColor(ImGuiCol.Tab, baseTab))
            using (ImRaii.PushColor(ImGuiCol.TabHovered, accentHover))
            using (ImRaii.PushColor(ImGuiCol.TabActive, accentActive))
            using (ImRaii.PushColor(ImGuiCol.TabUnfocused, baseTabDim))
            using (ImRaii.PushColor(ImGuiCol.TabUnfocusedActive, accentActive.WithAlpha(0.80f)))
            {
                using (var innerTabBar = ImRaii.TabBar("syncshell_tab_" + GroupFullInfo.GID))
                {
                    if (innerTabBar)
                    {
                        // Users tab
                        var usersTab = ImRaii.TabItem("Users");
                        if (usersTab)
                        {
                            DrawUserListSection();
                        }
                        usersTab.Dispose();

                        // Cleanup tab
                        var cleanupTab = ImRaii.TabItem("Cleanup");
                        if (cleanupTab)
                        {
                            DrawMassCleanupSection();
                        }
                        cleanupTab.Dispose();

                        // Bans tab
                        var bansTab = ImRaii.TabItem("Bans");
                        if (bansTab)
                        {
                            DrawUserBansSection();
                        }
                        bansTab.Dispose();
                    }
                }
            }
            mgmtTab.Dispose();
        }
        finally
        {
            // Popping style vars (3) for inner tab bar
            ImGui.PopStyleVar(3);
        }
    }

    private void DrawUserListSection()
    {
        EnsureGroupUsersLoaded();

        _uiSharedService.MediumText("User List & Administration", UIColors.Get("LightlessPurple"));
        ImGuiHelpers.ScaledDummy(2f);

        if (!_groupUsersLoaded)
        {
            UiSharedService.ColorTextWrapped("Loading user list from server...", ImGuiColors.DalamudGrey);
            return;
        }

        if (!string.IsNullOrWhiteSpace(_groupUsersLoadError))
        {
            UiSharedService.ColorTextWrapped(_groupUsersLoadError!, UIColors.Get("DimRed"));

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Retweet, "Retry User List"))
                QueueGroupUsersRefresh();

            return;
        }

        if (_groupUsers.Count == 0)
        {
            UiSharedService.ColorTextWrapped("No users found in this Syncshell", ImGuiColors.DalamudYellow);
            return;
        }

        DrawUserListCustom(GetAdminRows());
    }

    private void DrawMassCleanupSection()
    {
        _uiSharedService.MediumText("Mass Cleanup", UIColors.Get("DimRed"));
        UiSharedService.TextWrapped("Tools to bulk-clean inactive or unwanted users from this Syncshell.");
        ImGuiHelpers.ScaledDummy(3f);

        using (ImRaii.Disabled(!UiSharedService.CtrlPressed()
            || _adminMutationTask is { IsCompleted: false }))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Broom, "Clear Syncshell"))
            {
                StartAdminMutation(() => _apiController.GroupClear(new(GroupFullInfo.Group)));
            }
        }
        UiSharedService.AttachToolTip("This will remove all non-pinned, non-moderator users from the Syncshell."
            + UiSharedService.TooltipSeparator + "Hold CTRL to enable this button");

        ImGui.SameLine();

        using (ImRaii.Disabled(!UiSharedService.CtrlPressed()
            || _adminMutationTask is { IsCompleted: false }))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Brush, "Clear Lightfinder Users"))
            {
                StartAdminMutation(() => _apiController.GroupClearFinder(new(GroupFullInfo.Group)));
            }
        }
        UiSharedService.AttachToolTip("This will remove all users that joined through Lightfinder from the Syncshell."
            + UiSharedService.TooltipSeparator + "Hold CTRL to enable this button");

        ImGuiHelpers.ScaledDummy(2f);
        UiSharedService.ColoredSeparator(UIColors.Get("DimRed"), 1.0f);
        ImGuiHelpers.ScaledDummy(2f);

        var pruneOperationRunning = _pruneTestTask is { IsCompleted: false }
            || _pruneTask is { IsCompleted: false };
        using (ImRaii.Disabled(pruneOperationRunning))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Unlink, "Check for Inactive Users"))
            {
                _pruneTestDays = _pruneDays;
                _pruneTestTask = _apiController.GroupPrune(
                    new(GroupFullInfo.Group), _pruneTestDays.Value, execute: false);
                _pruneTask = null;
            }
            UiSharedService.AttachToolTip($"This will start the prune process for this Syncshell of inactive Lightless users that have not logged in in the past {_pruneDays} day(s)."
                + Environment.NewLine + "You will be able to review the amount of inactive users before executing the prune."
                + UiSharedService.TooltipSeparator + "Note: this check excludes pinned users and moderators of this Syncshell.");

            ImGui.SameLine();
            ImGui.SetNextItemWidth(150);
            _uiSharedService.DrawCombo(
                "Day(s) of inactivity",
                [0, 1, 3, 7, 14, 30, 90],
                (count) => count == 0 ? "2 hours(s)" : count + " day(s)",
                (selected) =>
                {
                    _pruneDays = selected;
                    _pruneTestTask = null;
                    _pruneTask = null;
                    _pruneTestDays = null;
                },
                _pruneDays);
        }

        if (_pruneTestTask != null)
        {
            if (!_pruneTestTask.IsCompleted)
            {
                UiSharedService.ColorTextWrapped("Calculating inactive users...", ImGuiColors.DalamudYellow);
            }
            else if (!_pruneTestTask.IsCompletedSuccessfully)
            {
                _ = _pruneTestTask.Exception;
                UiSharedService.ColorTextWrapped("Failed to calculate inactive users.", UIColors.Get("DimRed"));
            }
            else
            {
                var pruneCount = _pruneTestTask.Result;
                var pruneTestDays = _pruneTestDays ?? _pruneDays;
                ImGui.AlignTextToFramePadding();
                UiSharedService.TextWrapped($"Found {pruneCount} user(s) that have not logged into Lightless in the past {pruneTestDays} day(s).");
                if (pruneCount > 0)
                {
                    using (ImRaii.Disabled(!UiSharedService.CtrlPressed()))
                    {
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Broom, "Prune Inactive Users"))
                        {
                            _pruneTask = _apiController.GroupPrune(
                                new(GroupFullInfo.Group), pruneTestDays, execute: true);
                            _pruneTestTask = null;
                            _pruneTestDays = null;
                        }
                    }
                    UiSharedService.AttachToolTip($"Pruning will remove {pruneCount} inactive user(s)."
                        + UiSharedService.TooltipSeparator + "Hold CTRL to enable this button");
                }
            }
        }

        if (_pruneTask != null)
        {
            if (!_pruneTask.IsCompleted)
            {
                UiSharedService.ColorTextWrapped("Pruning Syncshell...", ImGuiColors.DalamudYellow);
            }
            else if (!_pruneTask.IsCompletedSuccessfully)
            {
                _ = _pruneTask.Exception;
                UiSharedService.ColorTextWrapped("Failed to prune inactive users.", UIColors.Get("DimRed"));
            }
            else
            {
                UiSharedService.TextWrapped($"Syncshell was pruned and {_pruneTask.Result} inactive user(s) have been removed.");
            }
        }

        ImGuiHelpers.ScaledDummy(4f);
        UiSharedService.ColoredSeparator(UIColors.Get("DimRed"), 1.0f);
        ImGuiHelpers.ScaledDummy(2f);

        DrawAutoPruneSettings();
    }

    private void DrawUserBansSection()
    {
        _uiSharedService.MediumText("User Bans", UIColors.Get("LightlessYellow"));
        ImGuiHelpers.ScaledDummy(3f);

        if (!string.IsNullOrWhiteSpace(_unbanError))
        {
            UiSharedService.ColorTextWrapped(_unbanError, UIColors.Get("DimRed"));
        }

        EnsureBanListLoaded();

        DrawNewBanEntryRow();

        ImGuiHelpers.ScaledDummy(4f);

        using (ImRaii.Disabled(IsBanMutationActive))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Retweet, "Refresh Banlist"))
            {
                QueueBanListRefresh();
            }
        }

        ImGuiHelpers.ScaledDummy(2f);

        if (!_bannedUsersLoaded)
        {
            UiSharedService.ColorTextWrapped("Loading banlist from server...", ImGuiColors.DalamudGrey);
            return;
        }

        if (!string.IsNullOrWhiteSpace(_bannedUsersLoadError))
        {
            UiSharedService.ColorTextWrapped(_bannedUsersLoadError!, UIColors.Get("DimRed"));
            return;
        }

        float listHeight = MathF.Max(1f, ImGui.GetContentRegionAvail().Y - GetTabFooterReserve());
        using var list = ImRaii.Child("bannedListScroll#" + GroupFullInfo.GID, new Vector2(0, listHeight), true);
        if (list)
        {
            var style = ImGui.GetStyle();
            float fullW = ImGui.GetContentRegionAvail().X;
            float scale = ImGuiHelpers.GlobalScale;

            float frame = ImGui.GetFrameHeight();
            float actionIcons = 3;
            float colActions = actionIcons * frame + (actionIcons - 1) * style.ItemSpacing.X + 10f * scale;

            float colMeta = fullW * 0.35f;

            float colIdentity = fullW - colMeta - colActions - style.ItemSpacing.X * 2.0f;

            float minIdentity = fullW * 0.40f;
            if (colIdentity < minIdentity)
            {
                colIdentity = minIdentity;
                colMeta = fullW - colIdentity - colActions - style.ItemSpacing.X * 2.0f;
                if (colMeta < 80f * scale) colMeta = 80f * scale;
            }

            DrawBannedListHeader(colIdentity, colMeta);

            int rowIndex = 0;
            foreach (var bannedUser in _bannedUsers.ToList())
            {
                DrawBannedRow(bannedUser, rowIndex++, colIdentity, colMeta, colActions);
            }
        }
    }

    private void DrawNewBanEntryRow()
    {
        ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("LightlessYellow"));
        ImGui.TextUnformatted("Add new ban");
        ImGui.PopStyleColor();

        UiSharedService.TextWrapped("Enter a UID (Not Alias!) and optional reason. (Hold CTRL to enable the ban button.)");

        var style = ImGui.GetStyle();
        float fullW = ImGui.GetContentRegionAvail().X;

        float uidW = fullW * 0.35f;
        float reasonW = fullW * 0.50f;
        float btnW = fullW - uidW - reasonW - style.ItemSpacing.X * 2f;
        bool busy = IsBanMutationActive;

        using (ImRaii.Disabled(busy))
        {
            ImGui.SetNextItemWidth(uidW);
            ImGui.InputTextWithHint("##newBanUid", "UID...", ref _newBanUid, 128);

            ImGui.SameLine(0f, style.ItemSpacing.X);
            ImGui.SetNextItemWidth(reasonW);
            ImGui.InputTextWithHint("##newBanReason", "Reason (optional)...", ref _newBanReason, 256);
        }

        ImGui.SameLine(0f, style.ItemSpacing.X);

        var trimmedUid = (_newBanUid ?? string.Empty).Trim();
        bool canBan = UiSharedService.CtrlPressed()
                      && !string.IsNullOrWhiteSpace(_newBanUid)
                      && !busy;

        using (ImRaii.Disabled(!canBan))
        using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("DimRed")))
        {
            ImGui.SetNextItemWidth(btnW);
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.UserSlash, "Ban"))
            {
                _newBanError = null;
                _newBanTask = SubmitNewBanByUidAsync(trimmedUid, _newBanReason);
            }
        }
        UiSharedService.AttachToolTip("Hold CTRL to enable banning by UID.");

        if (_newBanTask != null)
        {
            UiSharedService.ColorTextWrapped("Banning user...", ImGuiColors.DalamudGrey);
        }

        if (_newBanTask is { IsCompleted: true })
        {
            if (_newBanTask.IsCompletedSuccessfully)
            {
                var result = _newBanTask.Result;
                _newBanError = result.Error;
                if (result.Success)
                {
                    _newBanUid = string.Empty;
                    _newBanReason = string.Empty;
                    QueueBanListRefresh();
                    QueueGroupUsersRefresh();
                }
            }
            else
            {
                _ = _newBanTask.Exception;
                _newBanError = "Ban failed (see log).";
            }

            _newBanTask = null;
        }

        if (!string.IsNullOrWhiteSpace(_newBanError))
        {
            UiSharedService.ColorTextWrapped(_newBanError, UIColors.Get("DimRed"));
        }
    }

    private async Task<(bool Success, string? Error)> SubmitNewBanByUidAsync(string uidOrAlias, string reason)
    {
        try
        {
            uidOrAlias = (uidOrAlias ?? string.Empty).Trim();
            reason = (reason ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(uidOrAlias))
            {
                return (false, "UID is empty.");
            }

            string targetUid = uidOrAlias;
            string? typedAlias = null;

            var members = await GetGroupUsersForLookupAsync().ConfigureAwait(false);
            var match = members.FirstOrDefault(m =>
                string.Equals(m.User.UID, uidOrAlias, StringComparison.Ordinal) ||
                string.Equals(m.User.AliasOrUID, uidOrAlias, StringComparison.OrdinalIgnoreCase));

            if (match != null)
            {
                targetUid = match.User.UID;
                typedAlias = match.User.Alias;
            }

            var userData = new UserData(UID: targetUid, Alias: typedAlias);

            await _apiController
                .GroupBanUser(new GroupPairDto(GroupFullInfo.Group, userData), reason)
                .ConfigureAwait(false);

            return (true, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to ban '{uidOrAlias}' in group {gid}", uidOrAlias, GroupFullInfo.Group.GID);
            return (false, "Failed to ban user (see log).");
        }
    }

    private async Task<(bool Success, string? Error)> SaveBanReasonAsync(string uid)
    {
        try
        {
            if (!_banReasonEdits.TryGetValue(uid, out var newReason))
                newReason = string.Empty;

            newReason = (newReason ?? string.Empty).Trim();

            var userData = new UserData(uid.Trim());

            await _apiController
                .GroupBanUser(new GroupPairDto(GroupFullInfo.Group, userData), newReason)
                .ConfigureAwait(false);

            return (true, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to edit ban reason for {uid} in group {gid}", uid, GroupFullInfo.Group.GID);
            return (false, "Failed to update reason (see log).");
        }
    }

    private void CompleteBanReasonSave()
    {
        if (_banReasonSaveTask is not { IsCompleted: true } task)
        {
            return;
        }

        _banReasonSaveTask = null;
        var result = task.Result;
        _banEditError = result.Error;
        if (!result.Success) return;

        _editingBanUid = null;
        QueueBanListRefresh();
    }

    private void CompleteUnban()
    {
        if (_unbanTask is not { IsCompleted: true } task)
        {
            return;
        }

        _unbanTask = null;
        if (!task.IsCompletedSuccessfully)
        {
            _unbanError = "Failed to unban the user. Please try again.";
            _logger.LogWarning(task.Exception?.GetBaseException(),
                "Failed to unban a user in {gid}", GroupFullInfo.Group.GID);
        }

        QueueBanListRefresh();
    }

    private void DrawBannedRow(BannedGroupUserDto bannedUser, int rowIndex, float colIdentity, float colMeta, float colActions)
    {
        using var id = ImRaii.PushId("banRow_" + bannedUser.UID);

        var style = ImGui.GetStyle();
        float x0 = ImGui.GetCursorPosX();

        if (rowIndex % 2 == 0)
        {
            var drawList = ImGui.GetWindowDrawList();
            var pMin = ImGui.GetCursorScreenPos();
            var rowHeight = ImGui.GetTextLineHeightWithSpacing() * 2.6f;
            var pMax = new Vector2(
                pMin.X + colIdentity + colMeta + colActions + style.ItemSpacing.X * 2.0f,
                pMin.Y + rowHeight);

            var bgColor = UIColors.Get("FullBlack").WithAlpha(0.10f);
            drawList.AddRectFilled(pMin, pMax, ImGui.ColorConvertFloat4ToU32(bgColor));
        }

        ImGui.SetCursorPosX(x0);
        ImGui.AlignTextToFramePadding();

        string alias = bannedUser.UserAlias ?? string.Empty;
        string line1 = string.IsNullOrEmpty(alias)
            ? bannedUser.UID
            : $"{alias} ({bannedUser.UID})";

        ImGui.TextUnformatted(line1);

        var fullReason = bannedUser.Reason ?? string.Empty;

        if (string.Equals(_editingBanUid, bannedUser.UID, StringComparison.Ordinal))
        {
            _banReasonEdits.TryGetValue(bannedUser.UID, out var editReason);
            editReason ??= StripAliasSuffix(fullReason);

            ImGui.SetCursorPosX(x0);
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            using (ImRaii.Disabled(IsBanMutationActive))
            {
                ImGui.SetNextItemWidth(colIdentity);
                ImGui.InputTextWithHint("##banReasonEdit", "Reason...", ref editReason, 255);
            }

            _banReasonEdits[bannedUser.UID] = editReason;

            if (!string.IsNullOrWhiteSpace(_banEditError))
                UiSharedService.ColorTextWrapped(_banEditError!, UIColors.Get("DimRed"));
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(fullReason))
            {
                ImGui.SetCursorPosX(x0);
                ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);

                ImGui.PushTextWrapPos(x0 + colIdentity);
                UiSharedService.TextWrapped(fullReason);
                ImGui.PopTextWrapPos();

                ImGui.PopStyleColor();
            }
        }

        ImGui.SameLine();
        ImGui.SetCursorPosX(x0 + colIdentity + style.ItemSpacing.X);

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted($"By: {bannedUser.BannedBy}");

        var dateText = bannedUser.BannedOn.ToLocalTime().ToString(CultureInfo.CurrentCulture);
        ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);
        ImGui.TextUnformatted(dateText);
        ImGui.PopStyleColor();
        ImGui.SameLine();

        float frame = ImGui.GetFrameHeight();
        float actionsX0 = x0 + colIdentity + colMeta + style.ItemSpacing.X * 2.0f;

        ImGui.SameLine();
        ImGui.SetCursorPosX(actionsX0);

        bool isEditing = string.Equals(_editingBanUid, bannedUser.UID, StringComparison.Ordinal);
        int actionCount = 1 + (isEditing ? 2 : 1);

        float totalW = actionCount * frame + (actionCount - 1) * style.ItemSpacing.X;
        float startX = actionsX0 + MathF.Max(0, colActions - totalW) - 36f;
        ImGui.SetCursorPosX(startX);

        using (ImRaii.Disabled(IsBanMutationActive))
        {
            if (_uiSharedService.IconButton(FontAwesomeIcon.Check))
            {
                _unbanError = null;
                _unbanTask = _apiController.GroupUnbanUser(bannedUser);
                _bannedUsers.RemoveAll(b => string.Equals(b.UID, bannedUser.UID, StringComparison.Ordinal));
            }
        }
        UiSharedService.AttachToolTip("Unban");

        ImGui.SameLine(0f, style.ItemSpacing.X);

        if (!isEditing)
        {
            using (ImRaii.Disabled(IsBanMutationActive))
            {
                if (_uiSharedService.IconButton(FontAwesomeIcon.Edit))
                {
                    _banEditError = null;
                    _editingBanUid = bannedUser.UID;
                    _banReasonEdits[bannedUser.UID] = StripAliasSuffix(bannedUser.Reason ?? string.Empty);
                }
            }
            UiSharedService.AttachToolTip("Edit reason");
        }
        else
        {
            using var disabled = ImRaii.Disabled(IsBanMutationActive);
            if (_uiSharedService.IconButton(FontAwesomeIcon.Save))
            {
                _banEditError = null;
                _banReasonSaveTask = SaveBanReasonAsync(bannedUser.UID);
            }
            UiSharedService.AttachToolTip("Save");

            ImGui.SameLine(0f, style.ItemSpacing.X);

            if (_uiSharedService.IconButton(FontAwesomeIcon.Times))
            {
                _banEditError = null;
                _editingBanUid = null;
            }
            UiSharedService.AttachToolTip("Cancel");
        }
    }

    private void DrawInvites(GroupPermissions perm)
    {
        var inviteTab = ImRaii.TabItem("Invites");
        if (inviteTab)
        {
            CompleteInviteCreation();
            bool isInvitesDisabled = perm.IsDisableInvites();

            if (_uiSharedService.IconTextButton(isInvitesDisabled ? FontAwesomeIcon.Unlock : FontAwesomeIcon.Lock,
                isInvitesDisabled ? "Unlock Syncshell" : "Lock Syncshell"))
            {
                perm.SetDisableInvites(!isInvitesDisabled);
                _ = _apiController.GroupChangeGroupPermissionState(new(GroupFullInfo.Group, perm));
            }

            ImGuiHelpers.ScaledDummy(2f);

            UiSharedService.TextWrapped("One-time invites work as single-use passwords. Use those if you do not want to distribute your Syncshell password.");
            using (ImRaii.Disabled(_inviteCreationTask is not null))
            {
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Envelope, "Single one-time invite"))
                {
                    StartInviteCreation(1, copyToClipboard: true);
                }
            }
            UiSharedService.AttachToolTip("Creates a single-use password for joining the syncshell which is valid for 24h and copies it to the clipboard.");
            ImGui.InputInt("##amountofinvites", ref _multiInvites);
            ImGui.SameLine();
            using (ImRaii.Disabled(_multiInvites <= 1 || _multiInvites > 100 || _inviteCreationTask is not null))
            {
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Envelope, "Generate " + _multiInvites + " one-time invites"))
                {
                    StartInviteCreation(_multiInvites, copyToClipboard: false);
                }
            }

            if (!string.IsNullOrWhiteSpace(_inviteCreationError))
            {
                UiSharedService.ColorTextWrapped(_inviteCreationError, UIColors.Get("DimRed"));
            }

            if (_oneTimeInvites.Any())
            {
                var invites = string.Join(Environment.NewLine, _oneTimeInvites);
                ImGui.InputTextMultiline("Generated Multi Invites", ref invites, 5000, new(0, 0), ImGuiInputTextFlags.ReadOnly);
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Copy, "Copy Invites to clipboard"))
                {
                    ImGui.SetClipboardText(invites);
                }
            }
        }
        inviteTab.Dispose();
    }

    private static float GetTabFooterReserve()
    {
        var style = ImGui.GetStyle();
        return (2f + 1.5f + 2f) * ImGuiHelpers.GlobalScale + style.ItemSpacing.Y * 3f;
    }

    private void DrawUserListCustom(IReadOnlyList<UserRow> rows)
    {
        using (ImRaii.ItemWidth(0))
        {
            _uiSharedService.IconText(FontAwesomeIcon.Search, UIColors.Get("LightlessPurple"));
            ImGui.SameLine();

            ImGui.InputTextWithHint(
                "##UserSearchFilter",
                "Search UID/alias or note...",
                ref _userSearchFilter,
                64);
        }
        ImGui.Dummy(new Vector2(0, 4 * ImGuiHelpers.GlobalScale));

        DrawUserListHeader();

        float listHeight = MathF.Max(1f, ImGui.GetContentRegionAvail().Y - GetTabFooterReserve());
        using var list = ImRaii.Child("userListScroll#" + GroupFullInfo.Group.AliasOrGID, new Vector2(0, listHeight), true);
        if (!list)
            return;

        if (rows.Count == 0)
        {
            UiSharedService.ColorTextWrapped("No users match your search.", ImGuiColors.DalamudGrey);
            return;
        }

        float rowHeight = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.Y;
        Im.ListClipper.Draw(rows, DrawUserRowCustom, rowHeight);
    }

    private static void DrawUserListHeader()
    {
        float x0 = ImGui.GetCursorPosX();
        float fullW = ImGui.GetContentRegionAvail().X;

        ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("LightlessPurple"));

        ImGui.SetCursorPosX(x0);
        ImGui.TextUnformatted("User");

        const string actionsLabel = "Actions";
        float labelWidth = ImGui.CalcTextSize(actionsLabel).X;

        ImGui.SameLine();
        ImGui.SetCursorPosX(x0 + fullW - labelWidth);
        ImGui.TextUnformatted(actionsLabel);

        ImGui.PopStyleColor();

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.0f);
    }

    private void DrawUserRowCustom(UserRow row, int rowIndex)
    {
        using var id = ImRaii.PushId("userRow_" + row.Uid);

        var style = ImGui.GetStyle();
        Vector2 rowStart = ImGui.GetCursorPos();
        Vector2 rowStartScr = ImGui.GetCursorScreenPos();
        float fullW = ImGui.GetContentRegionAvail().X;

        float frameH = ImGui.GetFrameHeight();
        float textH = ImGui.GetTextLineHeight();
        float rowHeight = frameH;

        if (rowIndex % 2 == 0)
        {
            var drawList = ImGui.GetWindowDrawList();
            var pMin = rowStartScr;
            var pMax = new Vector2(pMin.X + fullW, pMin.Y + rowHeight);

            var bgColor = UIColors.Get("FullBlack").WithAlpha(0.05f);
            drawList.AddRectFilled(pMin, pMax, ImGui.ColorConvertFloat4ToU32(bgColor));
        }

        bool isUserOwner = string.Equals(row.Uid, GroupFullInfo.OwnerUID, StringComparison.Ordinal);
        var userInfo = row.UserInfo;

        float baselineY = rowStart.Y + (rowHeight - textH) / 2f;

        ImGui.SetCursorPos(new Vector2(rowStart.X, baselineY));

        bool hasFlag = false;
        if (userInfo.IsModerator())
        {
            _uiSharedService.IconText(FontAwesomeIcon.UserShield, UIColors.Get("LightlessPurple"));
            UiSharedService.AttachToolTip("Moderator");
            hasFlag = true;
        }

        if (userInfo.IsPinned() && !isUserOwner)
        {
            if (hasFlag) ImGui.SameLine(0f, style.ItemSpacing.X);
            _uiSharedService.IconText(FontAwesomeIcon.Thumbtack);
            UiSharedService.AttachToolTip("Pinned");
            hasFlag = true;
        }

        if (isUserOwner)
        {
            if (hasFlag) ImGui.SameLine(0f, style.ItemSpacing.X);
            _uiSharedService.IconText(FontAwesomeIcon.Crown, UIColors.Get("LightlessYellow"));
            UiSharedService.AttachToolTip("Owner");
            hasFlag = true;
        }

        if (row.FromFinder)
        {
            if (hasFlag) ImGui.SameLine(0f, style.ItemSpacing.X);
            _uiSharedService.IconText(FontAwesomeIcon.Compass, UIColors.Get("LightlessBlue"));
            UiSharedService.AttachToolTip("Joined through Lightfinder");
            hasFlag = true;
        }

        if (hasFlag)
            ImGui.SameLine(0f, style.ItemSpacing.X);

        ImGui.SetCursorPosY(baselineY);

        var boolColor = UiSharedService.GetBoolColor(row.IsOnline);
        UiSharedService.ColorText(row.DisplayName, boolColor);

        if (ImGui.IsItemClicked())
            ImGui.SetClipboardText(row.User.AliasOrUID ?? row.Uid);

        if (!string.IsNullOrEmpty(row.PlayerName))
        {
            UiSharedService.AttachToolTip(row.PlayerName + $"{Environment.NewLine}Click to copy UID or Alias");
        }
        else
        {
            UiSharedService.AttachToolTip(
                $"UID: {row.Uid}{Environment.NewLine}" +
                $"Joined: {row.JoinedOn:G}{Environment.NewLine}" +
                "Click to copy UID or Alias");
        }

        using (ImRaii.Disabled(_adminMutationTask is { IsCompleted: false }))
        {
            DrawUserActions(row.User, row.User.AliasOrUID ?? row.Uid, userInfo, isUserOwner, baselineY);
        }

        ImGui.SetCursorPos(new Vector2(rowStart.X, rowStart.Y + rowHeight + style.ItemSpacing.Y));
    }

    private void DrawUserActions(
        UserData targetUser,
        string displayName,
        GroupPairUserInfo userInfo,
        bool isUserOwner,
        float baselineY)
    {
        var style = ImGui.GetStyle();
        float frameH = ImGui.GetFrameHeight();

        int buttonCount = 0;
        if (IsOwner)
            buttonCount += 2; // Crown + Mod

        if (userInfo == GroupPairUserInfo.None || (!userInfo.IsModerator() && !isUserOwner))
            buttonCount += 3; // Pin + Trash + Ban

        if (buttonCount == 0)
            return;

        float totalWidth = IsOwner
            ? buttonCount * frameH + buttonCount * style.ItemSpacing.X + 20f
            : buttonCount * frameH + buttonCount * style.ItemSpacing.X;

        float curX = ImGui.GetCursorPosX();
        float avail = ImGui.GetContentRegionAvail().X;
        float startX = curX + MathF.Max(0, avail - (totalWidth + 30f));

        ImGui.SetCursorPos(new Vector2(startX, baselineY));

        bool first = true;

        if (!isUserOwner)
        {
            if (IsOwner)
            {
                using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
                using (ImRaii.Disabled(!UiSharedService.ShiftPressed()))
                {
                    if (_uiSharedService.IconButton(FontAwesomeIcon.Crown))
                    {
                        StartAdminMutation(
                            () => _apiController.GroupChangeOwnership(
                                new GroupPairDto(GroupFullInfo.Group, targetUser)),
                            closeAfterCompletion: true);
                    }
                }

                UiSharedService.AttachToolTip("Hold SHIFT and click to transfer ownership of this Syncshell to "
                    + displayName + Environment.NewLine
                    + "WARNING: This action is irreversible and will close screen.");

                first = false;

                using (ImRaii.PushColor(ImGuiCol.Text,
                           userInfo.IsModerator() ? UIColors.Get("DimRed") : UIColors.Get("PairBlue")))
                {
                    if (!first) ImGui.SameLine(0f, style.ItemSpacing.X);

                    if (_uiSharedService.IconButton(FontAwesomeIcon.UserShield))
                    {
                        userInfo.SetModerator(!userInfo.IsModerator());
                        StartAdminMutation(() => _apiController.GroupSetUserInfo(
                            new GroupPairUserInfoDto(GroupFullInfo.Group, targetUser, userInfo)));
                    }
                }

                UiSharedService.AttachToolTip(
                    userInfo.IsModerator() ? $"Demod {displayName}" : $"Mod {displayName}");

                first = false;
            }

            if (userInfo == GroupPairUserInfo.None || (!userInfo.IsModerator() && !isUserOwner))
            {
                using (ImRaii.PushColor(ImGuiCol.Text,
                           userInfo.IsPinned() ? UIColors.Get("DimRed") : UIColors.Get("PairBlue")))
                {
                    if (!first) ImGui.SameLine(0f, style.ItemSpacing.X);

                    if (_uiSharedService.IconButton(FontAwesomeIcon.Thumbtack))
                    {
                        userInfo.SetPinned(!userInfo.IsPinned());
                        StartAdminMutation(() => _apiController.GroupSetUserInfo(
                            new GroupPairUserInfoDto(GroupFullInfo.Group, targetUser, userInfo)));
                    }
                }

                UiSharedService.AttachToolTip(
                    userInfo.IsPinned() ? $"Unpin {displayName}" : $"Pin {displayName}");

                first = false;

                using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("DimRed")))
                using (ImRaii.Disabled(!UiSharedService.CtrlPressed()))
                {
                    if (!first) ImGui.SameLine(0f, style.ItemSpacing.X);

                    if (_uiSharedService.IconButton(FontAwesomeIcon.Trash))
                    {
                        StartAdminMutation(
                            () => _apiController.GroupRemoveUser(
                                new GroupPairDto(GroupFullInfo.Group, targetUser)),
                            refreshBansAfterCompletion: true);
                    }
                }

                UiSharedService.AttachToolTip($"Remove {displayName} from Syncshell"
                    + UiSharedService.TooltipSeparator + "Hold CTRL to enable this button");

                first = false;

                using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("DimRed")))
                using (ImRaii.Disabled(!UiSharedService.CtrlPressed()))
                {
                    if (!first) ImGui.SameLine(0f, style.ItemSpacing.X);

                    if (_uiSharedService.IconButton(FontAwesomeIcon.Ban))
                    {
                        Mediator.Publish(new OpenBanGroupUserPopupMessage(targetUser, GroupFullInfo));
                    }
                }

                UiSharedService.AttachToolTip($"Ban {displayName} from Syncshell"
                    + UiSharedService.TooltipSeparator + "Hold CTRL to enable this button");
            }
        }
    }

    private static void DrawBannedListHeader(float colIdentity, float colMeta)
    {
        var style = ImGui.GetStyle();
        float x0 = ImGui.GetCursorPosX();

        ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("LightlessYellow"));

        // User and reason
        ImGui.SetCursorPosX(x0);
        ImGui.TextUnformatted("User / Reason");

        // Moderator and Date
        ImGui.SameLine();
        ImGui.SetCursorPosX(x0 + colIdentity + style.ItemSpacing.X);
        ImGui.TextUnformatted("Moderator / Date");

        // Actions
        ImGui.SameLine();
        ImGui.SetCursorPosX(x0 + colIdentity + colMeta + style.ItemSpacing.X * 2.0f);
        ImGui.TextUnformatted("Actions");

        ImGui.PopStyleColor();

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessYellow"), 1.0f);
    }
    private void QueueGroupUsersRefresh()
    {
        if (_groupUsersTask is { IsCompleted: false })
            return;

        _groupUsersLoaded = false;
        _groupUsersLoadError = null;
        _groupUsersTask = _apiController.GroupGetUsers(new GroupDto(GroupFullInfo.Group));
    }

    private void EnsureGroupUsersLoaded()
    {
        _groupUsersTask ??= _apiController.GroupGetUsers(new GroupDto(GroupFullInfo.Group));

        if (_groupUsersLoaded || _groupUsersTask == null)
            return;

        if (!_groupUsersTask.IsCompleted)
            return;

        if (_groupUsersTask.IsFaulted || _groupUsersTask.IsCanceled)
        {
            _ = _groupUsersTask.Exception;
            _groupUsers = [];
            _groupUsersLoadError = "Failed to load user list from server.";
            _groupUsersLoaded = true;
            return;
        }

        _groupUsers = _groupUsersTask.GetAwaiter().GetResult() ?? [];
        _groupUsersLoadError = null;
        _groupUsersLoaded = true;
    }

    private Dictionary<string, Pair> BuildPairMapForCurrentGroup(PairCollectionView snapshot)
    {
        IReadOnlyList<Pair>? pairs = null;

        if (!snapshot.GroupPairs.TryGetValue(GroupFullInfo, out pairs))
        {
            foreach (var kvp in snapshot.GroupPairs)
            {
                if (string.Equals(kvp.Key.Group.GID, GroupFullInfo.Group.GID, StringComparison.Ordinal))
                {
                    pairs = kvp.Value;
                    break;
                }
            }
        }

        if (pairs == null || pairs.Count == 0)
            return new Dictionary<string, Pair>(StringComparer.Ordinal);

        var result = new Dictionary<string, Pair>(pairs.Count, StringComparer.Ordinal);
        foreach (var pair in pairs)
        {
            if (!string.IsNullOrWhiteSpace(pair.UserData.UID))
                result[pair.UserData.UID] = pair;
        }

        return result;
    }

    private IReadOnlyList<UserRow> GetAdminRows()
    {
        var snapshot = _pairUiService.GetSnapshot();
        var filter = _userSearchFilter?.Trim() ?? string.Empty;

        if (!ReferenceEquals(snapshot, _adminRowsSnapshot)
            || !ReferenceEquals(_groupUsers, _adminRowsUsers)
            || !string.Equals(filter, _adminRowsFilter, StringComparison.Ordinal))
        {
            _adminRowsCache = BuildAdminRows(snapshot, filter);
            _adminRowsSnapshot = snapshot;
            _adminRowsUsers = _groupUsers;
            _adminRowsFilter = filter;
        }

        return _adminRowsCache;
    }

    private List<UserRow> BuildAdminRows(PairCollectionView snapshot, string filter)
    {
        var pairMap = BuildPairMapForCurrentGroup(snapshot);

        bool hasFilter = !string.IsNullOrWhiteSpace(filter);

        return _groupUsers
            .Select(member =>
            {
                pairMap.TryGetValue(member.User.UID, out var pair);
                return new UserRow(member, pair);
            })
            .Where(row => !hasFilter || MatchesUserFilter(row, filter))
            .OrderBy(row =>
            {
                if (string.Equals(row.Uid, GroupFullInfo.OwnerUID, StringComparison.Ordinal)) return 0;
                if (row.UserInfo.IsModerator()) return 1;
                if (row.UserInfo.IsPinned()) return 2;
                return 10;
            })
            .ThenBy(row => row.SortName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<List<GroupUserDto>> GetGroupUsersForLookupAsync()
    {
        if (_groupUsersLoaded)
            return _groupUsers;

        try
        {
            return await _apiController
                .GroupGetUsers(new GroupDto(GroupFullInfo.Group))
                .ConfigureAwait(false) ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch authoritative group users for lookup in {gid}", GroupFullInfo.Group.GID);
            return [];
        }
    }

    private void StartAdminMutation(
        Func<Task> operationFactory,
        bool refreshBansAfterCompletion = false,
        bool closeAfterCompletion = false)
    {
        if (_adminMutationTask is { IsCompleted: false })
        {
            return;
        }

        _adminMutationError = null;
        _refreshBansAfterAdminMutation = refreshBansAfterCompletion;
        _closeAfterAdminMutation = closeAfterCompletion;
        _adminMutationTask = operationFactory();
    }

    private void CompleteAdminMutation()
    {
        if (_adminMutationTask is not { IsCompleted: true } task)
        {
            return;
        }

        _adminMutationTask = null;
        if (!task.IsCompletedSuccessfully)
        {
            _adminMutationError = "Failed to update the Syncshell. Please try again.";
            _logger.LogWarning(task.Exception?.GetBaseException(),
                "Failed to update group {gid}", GroupFullInfo.Group.GID);
            _refreshBansAfterAdminMutation = false;
            _closeAfterAdminMutation = false;
            return;
        }

        if (_closeAfterAdminMutation)
        {
            IsOpen = false;
        }
        else
        {
            QueueGroupUsersRefresh();
            if (_refreshBansAfterAdminMutation)
            {
                QueueBanListRefresh();
            }
        }

        _refreshBansAfterAdminMutation = false;
        _closeAfterAdminMutation = false;
    }

    private void QueueBanListRefresh()
    {
        if (_bannedUsersTask is { IsCompleted: false })
            return;

        _bannedUsersLoaded = false;
        _bannedUsersLoadError = null;

        _bannedUsersTask = _apiController.GroupGetBannedUsers(new GroupDto(GroupFullInfo.Group));
    }

    private void EnsureBanListLoaded()
    {
        _bannedUsersTask ??= _apiController.GroupGetBannedUsers(new GroupDto(GroupFullInfo.Group));

        if (_bannedUsersLoaded || _bannedUsersTask == null)
            return;

        if (!_bannedUsersTask.IsCompleted)
            return;

        if (_bannedUsersTask.IsFaulted || _bannedUsersTask.IsCanceled)
        {
            _ = _bannedUsersTask.Exception;
            _bannedUsersLoadError = "Failed to load banlist from server.";
            _bannedUsers = [];
            _bannedUsersLoaded = true;
            return;
        }

        _bannedUsers = _bannedUsersTask.GetAwaiter().GetResult() ?? [];
        _bannedUsersLoaded = true;
    }

    private void SavePruneSettings()
    {
        if (_autoPruneDays <= 0)
        {
            _autoPruneEnabled = false;
        }

        var dto = new GroupPruneSettingsDto(Group: GroupFullInfo.Group, AutoPruneEnabled: _autoPruneEnabled, AutoPruneDays: _autoPruneDays);
        _pruneSettingsSaveError = null;
        _pruneSettingsSaveTask = _apiController.GroupSetPruneSettings(dto);
    }

    private void CompletePasswordChange()
    {
        if (_passwordChangeTask is not { IsCompleted: true } task)
        {
            return;
        }

        _passwordChangeTask = null;
        if (!task.IsCompletedSuccessfully)
        {
            _passwordChangeError = "Failed to update the password. Please try again.";
            _logger.LogError(task.Exception?.GetBaseException(),
                "Failed to update password for group {GID}", GroupFullInfo.Group.GID);
            return;
        }

        if (!task.Result)
        {
            _passwordChangeError =
                "Failed to update the password. A new password must be at least 10 characters long, or blank to remove it.";
            return;
        }

        _passwordChangeError = null;
        _newPassword = string.Empty;
    }

    private void StartInviteCreation(int amount, bool copyToClipboard)
    {
        _inviteCreationError = null;
        _copyInviteOnCompletion = copyToClipboard;
        _inviteCreationTask = _apiController.GroupCreateTempInvite(new(GroupFullInfo.Group), amount);
    }

    private void CompleteInviteCreation()
    {
        if (_inviteCreationTask is not { IsCompleted: true } task)
        {
            return;
        }

        _inviteCreationTask = null;
        if (!task.IsCompletedSuccessfully)
        {
            _inviteCreationError = "Failed to create one-time invites.";
            _logger.LogError(task.Exception?.GetBaseException(),
                "Failed to create one-time invites for group {GID}", GroupFullInfo.Group.GID);
            return;
        }

        var invites = task.Result ?? [];
        if (_copyInviteOnCompletion)
        {
            ImGui.SetClipboardText(invites.FirstOrDefault() ?? string.Empty);
            return;
        }

        _oneTimeInvites.AddRange(invites);
    }

    private void CompletePruneSettingsSave()
    {
        if (_pruneSettingsSaveTask is not { IsCompleted: true } task)
        {
            return;
        }

        _pruneSettingsSaveTask = null;
        if (task.IsCompletedSuccessfully)
        {
            _pruneSettingsSaveError = null;
            return;
        }

        _pruneSettingsSaveError = "Failed to save auto-prune settings.";
        _logger.LogError(task.Exception?.GetBaseException(),
            "Failed to save auto prune settings for group {GID}", GroupFullInfo.Group.GID);
    }

    private static string StripAliasSuffix(string reason)
    {
        const string marker = " (Alias at time of ban:";
        var idx = reason.IndexOf(marker, StringComparison.Ordinal);
        return idx >= 0 ? reason[..idx] : reason;
    }

    private static bool MatchesUserFilter(UserRow row, string filter)
    {
        var note = row.Note ?? string.Empty;
        var uid = row.Uid ?? string.Empty;
        var alias = row.User.AliasOrUID ?? string.Empty;
        var playerName = row.PlayerName ?? string.Empty;

        return note.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || uid.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || alias.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || playerName.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    public override void OnOpen()
    {
        base.OnOpen();
        QueueBanListRefresh();
        QueueGroupUsersRefresh();
    }

    public override void OnClose()
    {
        ObservePendingTask(_passwordChangeTask, "password change");
        ObservePendingTask(_inviteCreationTask, "invite creation");
        ObservePendingTask(_pruneTestTask, "prune preview");
        ObservePendingTask(_pruneTask, "prune execution");
        ObservePendingTask(_bannedUsersTask, "ban list refresh");
        ObservePendingTask(_newBanTask, "user ban");
        ObservePendingTask(_banReasonSaveTask, "ban reason update");
        ObservePendingTask(_unbanTask, "user unban");
        ObservePendingTask(_pruneSettingsTask, "prune settings refresh");
        ObservePendingTask(_pruneSettingsSaveTask, "prune settings update");
        ObservePendingTask(_groupUsersTask, "group user refresh");
        ObservePendingTask(_adminMutationTask, "Syncshell update");
        Mediator.Publish(new RemoveWindowMessage(this));
        _pfpTextureWrap?.Dispose();
    }

    private void ObservePendingTask(Task? task, string operation)
    {
        if (task == null) return;
        _ = ObservePendingTaskAsync(task, operation);
    }

    private async Task ObservePendingTaskAsync(Task task, string operation)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Syncshell admin {operation} failed after the window closed", operation);
        }
    }
}