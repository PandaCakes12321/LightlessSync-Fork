using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Routes;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.Components;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Routing;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.Logging;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace LightlessSync.UI.Settings.Tabs;

public sealed partial class ServiceSettingsTab
{
    private readonly SettingsContext _ctx;
    private readonly ILogger _logger;
    private readonly OAuth2StatusPanel _oauthPanel;
    private static readonly string[] SectionOrder =
    [
        "Census",
        "Character Management",
        "Service Configuration",
        "Secret Key Management",
        "Permission Settings",
        "Deletion",
    ];

    private static readonly SettingsCardStyle DeletionSettingsCardStyle = new()
    {
        BackgroundColor = new Vector4(0.13f, 0.07f, 0.08f, 0.97f),
        BorderColor = new Vector4(0.92f, 0.31f, 0.34f, 1.0f),
        BodyThemeBlend = 0f,
        BorderAlpha = 0.52f,
    };

    private bool _deleteAccountPopupModalShown = false;
    private bool _deleteFilesPopupModalShown = false;
    private int _selectedServerIndex = -1;
    private string _customServiceUri = string.Empty;
    private string _customServiceName = string.Empty;
    private ServerStorage? _serviceIdentityDraftServer = null;
    private string _serviceIdentityDraftUri = string.Empty;
    private string _serviceIdentityDraftName = string.Empty;
    private CancellationTokenSource? _secretKeysConversionCts;
    private Task<(bool Success, bool PartialSuccess, string Result)>? _secretKeysConversionTask = null;
    private string? _scrollTarget = null;

    private readonly record struct SelectedServiceState(ServerStorage SelectedServer, int SelectedIndex, bool UseOauth);

    private readonly record struct SettingsCardLayout(
        SettingsCardStyle Style,
        Vector2 Min,
        float Width,
        float Scale,
        float ContentStartX,
        float ContentWidth);

    public ServiceSettingsTab(SettingsContext ctx, OAuth2StatusPanel oauthPanel)
    {
        _ctx = ctx;
        _logger = ctx.Logger;
        _oauthPanel = oauthPanel;
    }

    internal static string GetSearchSectionKeywords(string sectionKey)
        => sectionKey switch
        {
            "Deletion" => "delete account data service removal",
            "Census" => "census statistics upload service data",
            "Character Management" => "character management world name home server cid",
            "Secret Key Management" => "secret key authentication oauth auth login",
            "Service Configuration" => "service server uri url endpoint connection gateway",
            "Permission Settings" => "permissions permission default sync",
            _ => string.Empty,
        };

    internal static SettingsSearchTarget[] GetSearchTargets(string sectionKey)
        => sectionKey switch
        {
            "Deletion" =>
            [
                SettingsSearchTarget.Create("Delete uploaded files", "delete all uploaded files service data"),
                SettingsSearchTarget.Create("Delete account", "delete account uid service removal uploaded files"),
            ],
            "Census" =>
            [
                SettingsSearchTarget.Create("Statistical census", "census statistics world gender race clan service upload"),
                SettingsSearchTarget.ForCard("Statistical census", "Send statistical census data", "send census data statistics service upload"),
            ],
            "Character Management" =>
            [
                SettingsSearchTarget.Create("Configured service", "select configured service connect reconnect"),
                SettingsSearchTarget.Create("Character management", "character management authentication login uid world"),
                SettingsSearchTarget.Create("Current character status", "current character status configured world name"),
                SettingsSearchTarget.ForCard("Character management", "Update OAuth UIDs", "update oauth uid refresh character uid"),
                SettingsSearchTarget.ForSection("Character Management", "Character Name", "character name authentication login"),
                SettingsSearchTarget.ForSection("Character Management", "World", "home world character server"),
                SettingsSearchTarget.ForSection("Character Management", "UID", "uid oauth character authentication"),
                SettingsSearchTarget.ForSection("Character Management", "Automatically login to Lightless", "auto login connect character"),
            ],
            "Secret Key Management" =>
            [
                SettingsSearchTarget.Create("Configured service", "select configured service secret keys"),
                SettingsSearchTarget.Create("Add secret key", "add new secret key legacy authentication"),
                SettingsSearchTarget.ForCard("Add secret key", "Add new Secret Key", "add new secret key authentication"),
                SettingsSearchTarget.ForSection("Secret Key Management", "Secret Key Display Name", "secret key name friendly display"),
                SettingsSearchTarget.ForSection("Secret Key Management", "Secret Key", "authentication key credential"),
            ],
            "Service Configuration" =>
            [
                SettingsSearchTarget.Create("Configured service", "select configured service connect reconnect"),
                SettingsSearchTarget.Create("Add custom service", "add custom service uri name self hosted server"),
                SettingsSearchTarget.Create("Service identity", "service uri name endpoint url label"),
                SettingsSearchTarget.Create("Transport", "transport websocket server sent events long polling connection"),
                SettingsSearchTarget.Create("Gateways", "gateway regional automatic direct proxy connection"),
                SettingsSearchTarget.Create("Authentication", "auth provider secret key discord oauth xivauth"),
                SettingsSearchTarget.Create("Delete service", "remove delete service server ctrl"),
                SettingsSearchTarget.ForCard("Add custom service", "Custom Service URI", "custom service uri endpoint url"),
                SettingsSearchTarget.ForCard("Add custom service", "Custom Service Name", "custom service name"),
                SettingsSearchTarget.ForCard("Service identity", "Service URI", "server uri endpoint url service"),
                SettingsSearchTarget.ForCard("Service identity", "Service Name", "server name service"),
                SettingsSearchTarget.ForCard("Transport", "Server Transport Type", "transport websocket server sent events long polling connection"),
                SettingsSearchTarget.ForCard("Authentication", "Authentication Method", "auth provider secret key discord oauth xivauth"),
                SettingsSearchTarget.ForCard("Authentication", "Discord OAuth2", "discord oauth login authentication link"),
                SettingsSearchTarget.ForCard("Authentication", "XIVAuth", "xivauth oauth login authentication link"),
                SettingsSearchTarget.ForCard("Authentication", "Reset OAuth Session for this server", "reset oauth session sign out recovery stuck nuclear escape"),
            ],
            "Permission Settings" =>
            [
                SettingsSearchTarget.Create("Configured service", "select configured service permissions"),
                SettingsSearchTarget.Create("Permission defaults", "default permissions pair syncshell"),
                SettingsSearchTarget.Create("Preferred permissions", "preferred permissions individual sticky"),
                SettingsSearchTarget.Create("Individual pair defaults", "individual pair default permissions sound animation vfx"),
                SettingsSearchTarget.Create("Syncshell pair defaults", "syncshell group pair default permissions sound animation vfx"),
                SettingsSearchTarget.ForCard("Preferred permissions", "Individually set permissions become preferred permissions", "preferred permissions individual sticky"),
                SettingsSearchTarget.ForCard("Individual pair defaults", "Disable individual pair sounds", "disable sound sync individual pair permissions"),
                SettingsSearchTarget.ForCard("Individual pair defaults", "Disable individual pair animations", "disable animation sync individual pair permissions"),
                SettingsSearchTarget.ForCard("Individual pair defaults", "Disable individual pair VFX", "disable vfx sync individual pair permissions"),
                SettingsSearchTarget.ForCard("Syncshell pair defaults", "Disable Syncshell pair sounds", "disable sound syncshell group pair permissions"),
                SettingsSearchTarget.ForCard("Syncshell pair defaults", "Disable Syncshell pair animations", "disable animation syncshell group pair permissions"),
                SettingsSearchTarget.ForCard("Syncshell pair defaults", "Disable Syncshell pair VFX", "disable vfx syncshell group pair permissions"),
            ],
            _ => [],
        };

    public void FocusSection(string label)
    {
        _scrollTarget = label;
    }

    public void OnClose()
    {
        _secretKeysConversionCts = _secretKeysConversionCts.CancelRecreate();
        _secretKeysConversionTask = null;
    }

    public void Draw(ref string lastTab, string? unifiedSection = null)
    {
        lastTab = "Service";

        var section = ResolveSection(unifiedSection);
        var accent = GetSectionAccent(section);
        _ctx.DrawSearchHighlightHeader(section, section, accent);
        MarkAnchor(section);
        ImGui.Dummy(new Vector2(0f, 8f * ImGuiHelpers.GlobalScale));

        switch (section)
        {
            case "Deletion":
                DrawDeletionPage();
                break;
            case "Census":
                DrawCensusPage();
                break;
            case "Character Management":
                DrawCharacterManagementPage();
                break;
            case "Secret Key Management":
                DrawSecretKeyManagementPage();
                break;
            case "Service Configuration":
                DrawServiceConfigurationPage();
                break;
            case "Permission Settings":
                DrawPermissionSettingsPage();
                break;
        }

        DrawDeleteFilesModal();
        DrawDeleteAccountModal();
    }

    private void MarkAnchor(string label)
    {
        if (string.Equals(_scrollTarget, label, StringComparison.Ordinal))
        {
            ImGui.SetScrollHereY(0f);
            _scrollTarget = null;
        }
    }

    private static string ResolveSection(string? unifiedSection)
    {
        return SectionOrder.Contains(unifiedSection ?? string.Empty, StringComparer.Ordinal)
            ? unifiedSection!
            : "Character Management";
    }

    private static Vector4 GetSectionAccent(string section)
    {
        return section switch
        {
            "Deletion" => UIColors.Get("DimRed"),
            "Census" => UIColors.Get("LightlessBlue"),
            _ => UIColors.Get("LightlessPurple"),
        };
    }

    private void DrawDeletionPage()
    {
        if (!_ctx.ApiController.ServerAlive)
        {
            DrawMessageCard(
                "Deletion unavailable",
                UIColors.Get("DimRed"),
                UIColors.Get("LightlessYellow"),
                "Connect to a Lightless service to delete uploaded files or remove your account.");
            return;
        }

        DrawDeleteFilesCard();
        DrawDeleteAccountCard();
    }

    private void DrawDeleteFilesCard()
    {
        const string title = "Delete uploaded files";
        var accent = UIColors.Get("DimRed");
        var layout = BeginSettingsCard(title, DeletionSettingsCardStyle);

        SetCardContentStart(layout.ContentStartX);
        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Trash, "Delete all my files"))
        {
            _deleteFilesPopupModalShown = true;
            ImGui.OpenPopup("Delete all your files?");
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            UIColors.Get("LightlessYellow"),
            "Completely deletes all files you uploaded to the currently connected service.",
            "This operation cannot be undone.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawDeleteAccountCard()
    {
        const string title = "Delete account";
        var accent = UIColors.Get("DimRed");
        var layout = BeginSettingsCard(title, DeletionSettingsCardStyle);

        SetCardContentStart(layout.ContentStartX);
        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.UserSlash, "Delete account"))
        {
            _deleteAccountPopupModalShown = true;
            ImGui.OpenPopup("Delete your account?");
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            UIColors.Get("LightlessYellow"),
            "Deletes your account and all uploaded files from the connected service.",
            "Your UID will also be removed from all pairing lists.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawCensusPage()
    {
        const string title = "Statistical census";
        var accent = UIColors.Get("LightlessBlue");
        var layout = BeginSettingsCard(title);

        DrawCensusOption(layout);

        EndSettingsCard(title, accent, layout);
    }

    private void DrawCharacterManagementPage()
    {
        var state = DrawSelectedServiceCard();
        if (!CanManageCharacters(state.SelectedServer, state.UseOauth))
        {
            DrawMessageCard(
                "Character management unavailable",
                UIColors.Get("LightlessPurple"),
                UIColors.Get("LightlessYellow"),
                "Add a secret key first or switch this service to OAuth authentication before adding characters.");
            return;
        }

        DrawCharacterOverviewCard(state.SelectedServer, state.SelectedIndex);
        if (NeedsCurrentCharacterAttention(state.SelectedServer))
        {
            DrawCurrentCharacterStatusCard(state.SelectedServer);
        }

        var worlds = _ctx.UiShared.WorldData.OrderBy(world => world.Value, StringComparer.Ordinal).ToArray();
        var index = 0;
        foreach (var item in state.SelectedServer.Authentications.Snapshot)
        {
            DrawCharacterEntryCard(state.SelectedServer, state.SelectedIndex, state.UseOauth, index, item, worlds);
            index++;
        }
    }

    private void DrawSecretKeyManagementPage()
    {
        var state = DrawSelectedServiceCard();
        if (state.UseOauth)
        {
            DrawMessageCard(
                "Secret keys unavailable",
                UIColors.Get("LightlessPurple"),
                UIColors.Get("LightlessYellow"),
                "This service uses OAuth authentication. Secret keys are only used for legacy secret key authentication.");
            return;
        }

        if (state.SelectedServer.SecretKeys.Count == 0)
        {
            DrawMessageCard(
                "No secret keys configured",
                UIColors.Get("LightlessPurple"),
                UIColors.Get("LightlessYellow"),
                "Add a secret key below to start configuring characters for this service.");
        }

        foreach (var item in state.SelectedServer.SecretKeys.ToArray())
        {
            DrawSecretKeyEntryCard(state.SelectedServer, item);
        }

        DrawAddSecretKeyCard(state.SelectedServer);
    }

    private void DrawServiceConfigurationPage()
    {
        var state = DrawSelectedServiceCard();
        DrawAddCustomServiceCard();
        DrawServiceIdentityCard(state.SelectedServer);
        DrawServiceTransportCard(state.SelectedServer);
        DrawServiceRouteCard(state.SelectedServer);
        DrawServiceAuthenticationCard(state.SelectedServer);
        DrawDeleteServiceCard(state.SelectedServer);
    }

    private void DrawPermissionSettingsPage()
    {
        var state = DrawSelectedServiceCard();
        if (state.SelectedServer != _ctx.ServerConfigurationManager.CurrentServer || !_ctx.ApiController.IsConnected)
        {
            DrawMessageCard(
                "Permission settings unavailable",
                UIColors.Get("LightlessPurple"),
                UIColors.Get("LightlessYellow"),
                "Connect to the selected service before editing default permission settings.",
                "Default permission settings are stored on the service, not locally.");
            return;
        }

        DrawPermissionOverviewCard();
        DrawPreferredPermissionCard();
        DrawIndividualPermissionDefaultsCard();
        DrawSyncshellPermissionDefaultsCard();
    }

    private SelectedServiceState DrawSelectedServiceCard()
    {
        const string title = "Configured service";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var selectedIndex = ResolveSelectedServerIndex();
        var displayEntries = BuildServiceDisplayEntries();
        var scale = ImGuiHelpers.GlobalScale;
        var connectLabel = selectedIndex == _ctx.ServerConfigurationManager.CurrentServerIndex
            ? "Reconnect"
            : "Connect";
        var buttonWidth = ActionButton.CalcWidth(FontAwesomeIcon.Link, connectLabel);
        var comboWidth = MathF.Max(120f * scale, layout.ContentWidth - buttonWidth - ImGui.GetStyle().ItemSpacing.X);

        SetCardContentStart(layout.ContentStartX);
        ImGui.SetNextItemWidth(comboWidth);
        using (var combo = UiSharedService.BeginCombo("##service-configured-service", displayEntries[selectedIndex]))
        {
            if (combo)
            {
                for (var i = 0; i < displayEntries.Length; i++)
                {
                    var isSelected = selectedIndex == i;
                    if (ImGui.Selectable(displayEntries[i], isSelected))
                    {
                        SetSelectedServerIndex(i);
                        selectedIndex = i;
                    }

                    if (isSelected)
                    {
                        ImGui.SetItemDefaultFocus();
                    }
                }
            }
        }

        ImGui.SameLine(0f, ImGui.GetStyle().ItemSpacing.X);
        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Link, connectLabel, buttonWidth))
        {
            _ctx.ServerConfigurationManager.SelectServer(selectedIndex);
            _ = _ctx.ApiController.CreateConnectionsAsync();
        }

        var selectedServer = _ctx.ServerConfigurationManager.GetServerByIndex(selectedIndex);
        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Choose which configured service entry to edit or reconnect to.");

        if (selectedServer == _ctx.ServerConfigurationManager.CurrentServer)
        {
            DrawSettingsCardInfoCallout(
                layout.ContentStartX,
                layout.ContentWidth,
                UIColors.Get("LightlessYellow"),
                "Changes to connection settings reconnect the active service automatically.");
        }

        EndSettingsCard(title, accent, layout);
        return new SelectedServiceState(selectedServer, selectedIndex, selectedServer.UseOAuth2);
    }

    private void DrawAddCustomServiceCard()
    {
        const string title = "Add custom service";
        var accent = UIColors.Get("LightlessBlue");
        var layout = BeginSettingsCard(title);
        var canAddService = _ctx.ServerConfigurationManager.TryPrepareCustomServer(
            _customServiceUri,
            _customServiceName,
            out _,
            out var customServiceMessage);

        DrawTextInputRow(
            layout.ContentStartX,
            layout.ContentWidth,
            "##service-custom-uri",
            "Custom Service URI",
            ref _customServiceUri,
            255);

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawTextInputRow(
            layout.ContentStartX,
            layout.ContentWidth,
            "##service-custom-name",
            "Custom Service Name",
            ref _customServiceName,
            255);

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        SetCardContentStart(layout.ContentStartX);
        using (ImRaii.Disabled(!canAddService))
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Plus, "Add Custom Service"))
            {
                if (_ctx.ServerConfigurationManager.TryAddCustomServer(_customServiceUri, _customServiceName, out var serverIndex, out _))
                {
                    _customServiceUri = string.Empty;
                    _customServiceName = string.Empty;
                    _ctx.ConfigService.Save();
                    SetSelectedServerIndex(serverIndex);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(_customServiceUri) && !string.IsNullOrEmpty(customServiceMessage))
        {
            DrawSettingsCardInfoCallout(
                layout.ContentStartX,
                layout.ContentWidth,
                canAddService ? UIColors.Get("LightlessYellow") : ImGuiColors.DalamudRed,
                customServiceMessage);
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Add another service entry when you connect to multiple Lightless servers or self-hosted instances.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawCharacterOverviewCard(ServerStorage selectedServer, int idx)
    {
        const string title = "Character management";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        SetCardContentStart(layout.ContentStartX);
        UiSharedService.ColorTextWrapped(
            "Characters listed here will automatically connect to the selected Lightless service with the settings provided below.",
            UIColors.Get("LightlessYellow"));
        SetCardContentStart(layout.ContentStartX);
        UiSharedService.TextWrapped(
            "Make sure names and worlds are correct. Use the buttons below to add your current character or create a manual entry.");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawAddCharacterButtons(selectedServer, idx, layout.ContentStartX);

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        SetCardContentStart(layout.ContentStartX);
        _ctx.UiShared.DrawUpdateOAuthUIDsButton(selectedServer, layout.ContentStartX);

        DrawSecretKeyConversionSection(selectedServer);
        EndSettingsCard(title, accent, layout);
    }

    private bool CanManageCharacters(ServerStorage selectedServer, bool useOauth)
        => selectedServer.SecretKeys.Any() || useOauth;

    private bool NeedsCurrentCharacterAttention(ServerStorage selectedServer)
    {
        var youName = _ctx.DalamudUtilService.GetPlayerName();
        var youWorld = _ctx.DalamudUtilService.GetHomeWorldId();
        return !selectedServer.Authentications.Snapshot.Exists(a =>
            string.Equals(a.CharacterName, youName, StringComparison.Ordinal) && a.WorldId == youWorld);
    }

    private void DrawCurrentCharacterStatusCard(ServerStorage selectedServer)
    {
        const string title = "Current character status";
        var accent = UIColors.Get("LightlessYellow");
        var layout = BeginSettingsCard(title);
        DrawYourCharacterSection(selectedServer, layout.ContentStartX);
        EndSettingsCard(title, accent, layout);
    }

    private void DrawSecretKeyEntryCard(ServerStorage selectedServer, KeyValuePair<int, SecretKey> item)
    {
        var title = string.IsNullOrWhiteSpace(item.Value.FriendlyName)
            ? $"Secret Key {item.Key}"
            : item.Value.FriendlyName;
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        using var id = ImRaii.PushId("key" + item.Key);
        var friendlyName = item.Value.FriendlyName;
        if (DrawTextInputRow(
                layout.ContentStartX,
                layout.ContentWidth,
                "##secret-key-display-name",
                "Secret Key Display Name",
                ref friendlyName,
                255))
        {
            item.Value.FriendlyName = friendlyName;
            _ctx.ServerConfigurationManager.Save();
        }

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        var key = item.Value.Key;
        if (DrawTextInputRow(
                layout.ContentStartX,
                layout.ContentWidth,
                "##secret-key",
                "Secret Key",
                ref key,
                64))
        {
            item.Value.Key = key;
            _ctx.ServerConfigurationManager.Save();
        }

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        if (!selectedServer.Authentications.Snapshot.Exists(p => p.SecretKeyIdx == item.Key))
        {
            SetCardContentStart(layout.ContentStartX);
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Trash, "Delete Secret Key") && UiSharedService.CtrlPressed())
            {
                selectedServer.SecretKeys.TryRemove(item.Key, out _);
                _ctx.ServerConfigurationManager.Save();
            }

            UiSharedService.AttachToolTip("Hold CTRL to delete this secret key entry");
        }
        else
        {
            DrawSettingsCardInfoCallout(
                layout.ContentStartX,
                layout.ContentWidth,
                UIColors.Get("LightlessYellow"),
                "This key is assigned to one or more configured characters and cannot be deleted yet.");
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawAddSecretKeyCard(ServerStorage selectedServer)
    {
        const string title = "Add secret key";
        var accent = UIColors.Get("LightlessBlue");
        var layout = BeginSettingsCard(title);

        SetCardContentStart(layout.ContentStartX);
        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Plus, "Add new Secret Key"))
        {
            selectedServer.AddSecretKey(new SecretKey { FriendlyName = "New Secret Key" });
            _ctx.ServerConfigurationManager.Save();
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Secret keys are only used on services that still rely on legacy secret key authentication.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawServiceIdentityCard(ServerStorage selectedServer)
    {
        const string title = "Service identity";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        SyncServiceIdentityDraft(selectedServer);
        var serverName = _serviceIdentityDraftName;
        var serverUri = _serviceIdentityDraftUri;
        var isMain = ServerConfigurationMaintenance.IsCanonicalMainService(selectedServer);
        var flags = isMain ? ImGuiInputTextFlags.ReadOnly : ImGuiInputTextFlags.None;

        var uriEdited = DrawTextInputRow(
            layout.ContentStartX,
            layout.ContentWidth,
            "##service-uri",
            "Service URI",
            ref serverUri,
            255,
            flags);
        if (uriEdited)
        {
            _serviceIdentityDraftUri = serverUri;
        }

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        var nameEdited = DrawTextInputRow(
            layout.ContentStartX,
            layout.ContentWidth,
            "##service-name",
            "Service Name",
            ref serverName,
            255,
            flags);
        if (nameEdited)
        {
            _serviceIdentityDraftName = serverName;
        }

        var normalizedServiceUri = string.Empty;
        var identityMessage = string.Empty;
        var identityReady = !isMain
            && _ctx.ServerConfigurationManager.TryPrepareServiceIdentity(selectedServer, serverUri, serverName, out normalizedServiceUri, out identityMessage);
        if (identityReady)
        {
            var changed = false;
            if (uriEdited && !string.Equals(selectedServer.ServerUri, normalizedServiceUri, StringComparison.OrdinalIgnoreCase))
            {
                _oauthPanel.Unlink(selectedServer);
                selectedServer.ServerUri = normalizedServiceUri;
                _serviceIdentityDraftUri = normalizedServiceUri;
                _ctx.UiShared.ResetOAuthTasksState();
                changed = true;
            }

            var normalizedName = serverName.Trim();
            if (nameEdited && !string.Equals(selectedServer.ServerName, normalizedName, StringComparison.Ordinal))
            {
                selectedServer.ServerName = normalizedName;
                _serviceIdentityDraftName = selectedServer.ServerName;
                changed = true;
            }

            if (changed)
            {
                _ctx.ServerConfigurationManager.Save();
            }
        }

        if (isMain)
        {
            DrawSettingsCardInfoCallout(
                layout.ContentStartX,
                layout.ContentWidth,
                UIColors.Get("LightlessYellow"),
                "The main service entry cannot have its URI or name edited.");
        }
        else if (!identityReady)
        {
            if (!ServerConfigurationMaintenance.TryNormalizeServiceUri(serverUri, out _))
            {
                DrawSettingsCardInfoCallout(
                    layout.ContentStartX,
                    layout.ContentWidth,
                    ImGuiColors.DalamudRed,
                    identityMessage,
                    "OAuth setup and connection checks are disabled until the URI is fixed.");
            }
            else
            {
                DrawSettingsCardInfoCallout(
                    layout.ContentStartX,
                    layout.ContentWidth,
                    ImGuiColors.DalamudRed,
                    identityMessage);
            }
        }

        EndSettingsCard(title, accent, layout);
    }

    private void SyncServiceIdentityDraft(ServerStorage selectedServer)
    {
        if (ReferenceEquals(_serviceIdentityDraftServer, selectedServer))
            return;

        _serviceIdentityDraftServer = selectedServer;
        _serviceIdentityDraftUri = selectedServer.ServerUri;
        _serviceIdentityDraftName = selectedServer.ServerName;
    }

    private void DrawServiceTransportCard(ServerStorage selectedServer)
    {
        const string title = "Transport";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var serverTransport = selectedServer.HttpTransportType;

        SetCardContentStart(layout.ContentStartX);
        ImGui.SetNextItemWidth(MathF.Min(layout.ContentWidth, 260f * ImGuiHelpers.GlobalScale));
        _ctx.UiShared.DrawCombo(
            "Server Transport Type",
            Enum.GetValues<HttpTransportType>().Where(t => t != HttpTransportType.None),
            value => value.ToString(),
            onSelected: transport =>
            {
                if (selectedServer.HttpTransportType == transport)
                    return;

                selectedServer.HttpTransportType = transport;
                _ctx.ServerConfigurationManager.Save();
            },
            serverTransport);

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Keep this on WebSockets unless you are diagnosing connection issues.",
            "If needed, try ServerSentEvents before LongPolling.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawServiceRouteCard(ServerStorage selectedServer)
    {
        const string title = "Gateways";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        SetCardContentStart(layout.ContentStartX);
        RoutingSettingsUi.DrawGateway(_ctx, selectedServer, layout.ContentWidth);
        EndSettingsCard(title, accent, layout);
    }

    private void DrawServiceAuthenticationCard(ServerStorage selectedServer)
    {
        const string title = "Authentication";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var authProvider = GetEffectiveAuthProvider(selectedServer);

        SetCardContentStart(layout.ContentStartX);
        ImGui.SetNextItemWidth(MathF.Min(layout.ContentWidth, 260f * ImGuiHelpers.GlobalScale));
        _ctx.UiShared.DrawCombo(
            "Authentication Method",
            Enum.GetValues<AuthProvider>(),
            value => value switch
            {
                AuthProvider.SecretKey => "Secret Key",
                AuthProvider.Discord => "Discord OAuth2",
                AuthProvider.XIVAuth => "XIVAuth",
                _ => value.ToString()
            },
            provider =>
            {
                var useOAuth = provider != AuthProvider.SecretKey;
                if (selectedServer.AuthProvider == provider && selectedServer.UseOAuth2 == useOAuth)
                    return;

                _oauthPanel.Unlink(selectedServer);
                selectedServer.AuthProvider = provider;
                selectedServer.UseOAuth2 = useOAuth;
                _ctx.UiShared.ResetOAuthTasksState();

                _ctx.ServerConfigurationManager.Save();
            },
            authProvider);

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Choose how this service authenticates.",
            "XIVAuth is the recommended OAuth option. Secret Key is only for legacy services.");

        if (selectedServer.UseOAuth2)
        {
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            SetCardContentStart(layout.ContentStartX);
            _oauthPanel.Draw(selectedServer, verbose: false);

            DrawResetOAuthSessionAction(selectedServer, layout.ContentStartX);
        }

        EndSettingsCard(title, accent, layout);
    }

    // Escape hatch button for OAuth resets, in case we have a bug and need to direct users to use it.
    private void DrawResetOAuthSessionAction(ServerStorage selectedServer, float contentStartX)
    {
        if (string.IsNullOrEmpty(selectedServer.OAuthToken))
            return;

        ImGuiHelpers.ScaledDummy(6);
        SetCardContentStart(contentStartX);
        using (ImRaii.Disabled(!UiSharedService.CtrlPressed()))
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.PowerOff, "Reset OAuth Session for this server"))
            {
                _oauthPanel.Unlink(selectedServer);
            }
        }
        UiSharedService.AttachToolTip(
            "Clears the stored OAuth login token for this server. Use if you're stuck in an "
            + "unexpected state and want to start fresh." + UiSharedService.TooltipSeparator
            + "Hold CTRL and click to confirm.");
    }

    private static AuthProvider GetEffectiveAuthProvider(ServerStorage selectedServer)
    {
        if (selectedServer.UseOAuth2 && selectedServer.AuthProvider == AuthProvider.SecretKey)
            return AuthProvider.Discord;

        return selectedServer.UseOAuth2 ? selectedServer.AuthProvider : AuthProvider.SecretKey;
    }

    private void DrawDeleteServiceCard(ServerStorage selectedServer)
    {
        var isMain = ServerConfigurationMaintenance.IsCanonicalMainService(selectedServer);
        if (isMain || selectedServer == _ctx.ServerConfigurationManager.CurrentServer)
        {
            return;
        }

        const string title = "Delete service";
        var accent = UIColors.Get("DimRed");
        var layout = BeginSettingsCard(title, DeletionSettingsCardStyle);

        SetCardContentStart(layout.ContentStartX);
        if (ActionButton.Draw("##service-delete-service", FontAwesomeIcon.Trash, "Delete Service", accent) &&
            UiSharedService.CtrlPressed())
        {
            _oauthPanel.Unlink(selectedServer);
            _ctx.ServerConfigurationManager.DeleteServer(selectedServer);
            SetSelectedServerIndex(Math.Clamp(_selectedServerIndex, 0, Math.Max(0, _ctx.ServerConfigurationManager.GetServerNames().Length - 1)));
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            UIColors.Get("LightlessYellow"),
            "Hold CTRL while clicking to delete this configured service entry.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawPermissionOverviewCard()
    {
        DrawMessageCard(
            "Permission defaults",
            UIColors.Get("LightlessPurple"),
            UIColors.Get("LightlessBlue"),
            "These defaults apply to new individual pairs and newly joined syncshell pairs.",
            "They do not retroactively change existing pair permissions.");
    }

    private void DrawPreferredPermissionCard()
    {
        const string title = "Preferred permissions";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var perms = _ctx.ApiController.DefaultPermissions!;
        var individualIsSticky = perms.IndividualIsSticky;

        DrawNestedToggleRow(
            layout.ContentStartX,
            "##service-individual-sticky",
            "Individually set permissions become preferred permissions",
            ref individualIsSticky,
            value =>
            {
                perms.IndividualIsSticky = value;
                _ = _ctx.ApiController.UserUpdateDefaultPermissions(perms);
            });

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Makes individually set permissions stay preferred instead of being overwritten by syncshell permission changes.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawIndividualPermissionDefaultsCard()
    {
        const string title = "Individual pair defaults";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var perms = _ctx.ApiController.DefaultPermissions!;
        var disableIndividualSounds = perms.DisableIndividualSounds;
        var disableIndividualAnimations = perms.DisableIndividualAnimations;
        var disableIndividualVfx = perms.DisableIndividualVFX;

        DrawNestedToggleRow(
            layout.ContentStartX,
            "##service-disable-individual-sounds",
            "Disable individual pair sounds",
            ref disableIndividualSounds,
            value =>
            {
                perms.DisableIndividualSounds = value;
                _ = _ctx.ApiController.UserUpdateDefaultPermissions(perms);
            });

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawNestedToggleRow(
            layout.ContentStartX,
            "##service-disable-individual-animations",
            "Disable individual pair animations",
            ref disableIndividualAnimations,
            value =>
            {
                perms.DisableIndividualAnimations = value;
                _ = _ctx.ApiController.UserUpdateDefaultPermissions(perms);
            });

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawNestedToggleRow(
            layout.ContentStartX,
            "##service-disable-individual-vfx",
            "Disable individual pair VFX",
            ref disableIndividualVfx,
            value =>
            {
                perms.DisableIndividualVFX = value;
                _ = _ctx.ApiController.UserUpdateDefaultPermissions(perms);
            });

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "These defaults apply to new one to one pairs you create after changing the setting.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawSyncshellPermissionDefaultsCard()
    {
        const string title = "Syncshell pair defaults";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var perms = _ctx.ApiController.DefaultPermissions!;
        var disableGroupSounds = perms.DisableGroupSounds;
        var disableGroupAnimations = perms.DisableGroupAnimations;
        var disableGroupVfx = perms.DisableGroupVFX;

        DrawNestedToggleRow(
            layout.ContentStartX,
            "##service-disable-group-sounds",
            "Disable Syncshell pair sounds",
            ref disableGroupSounds,
            value =>
            {
                perms.DisableGroupSounds = value;
                _ = _ctx.ApiController.UserUpdateDefaultPermissions(perms);
            });

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawNestedToggleRow(
            layout.ContentStartX,
            "##service-disable-group-animations",
            "Disable Syncshell pair animations",
            ref disableGroupAnimations,
            value =>
            {
                perms.DisableGroupAnimations = value;
                _ = _ctx.ApiController.UserUpdateDefaultPermissions(perms);
            });

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawNestedToggleRow(
            layout.ContentStartX,
            "##service-disable-group-vfx",
            "Disable Syncshell pair VFX",
            ref disableGroupVfx,
            value =>
            {
                perms.DisableGroupVFX = value;
                _ = _ctx.ApiController.UserUpdateDefaultPermissions(perms);
            });

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "These defaults apply to newly joined syncshell pairs that are not marked as preferred.");

        EndSettingsCard(title, accent, layout);
    }

    private int ResolveSelectedServerIndex()
    {
        var serverNames = _ctx.ServerConfigurationManager.GetServerNames();
        if (_selectedServerIndex >= 0 && _selectedServerIndex < serverNames.Length)
        {
            return _selectedServerIndex;
        }

        var currentServerNames = _ctx.ServerConfigurationManager.GetServerApiUrls();
        _selectedServerIndex = Array.IndexOf(currentServerNames, _ctx.ServerConfigurationManager.CurrentApiUrl);
        if (_selectedServerIndex < 0 || _selectedServerIndex >= serverNames.Length)
        {
            _selectedServerIndex = 0;
        }

        return _selectedServerIndex;
    }

    private string[] BuildServiceDisplayEntries()
        => _ctx.ServerConfigurationManager.GetServerDisplayEntries();

    private void SetSelectedServerIndex(int index)
    {
        if (_selectedServerIndex == index)
        {
            return;
        }

        _selectedServerIndex = index;
        _editingCharacter = null;
        _ctx.UiShared.ResetOAuthTasksState();
        _secretKeysConversionCts = _secretKeysConversionCts.CancelRecreate();
        _secretKeysConversionTask = null;
    }

    private static void DrawNestedToggleRow(float contentStartX, string id, string label, ref bool value, Action<bool> onChanged)
        => SettingsToggleRow.Draw(contentStartX, id, label, ref value, onChanged);

    private static bool DrawTextInputRow(
        float contentStartX,
        float contentWidth,
        string id,
        string label,
        ref string value,
        int maxLength,
        ImGuiInputTextFlags flags = ImGuiInputTextFlags.None)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var gap = 10f * scale;
        var labelWidth = ImGui.CalcTextSize(label).X + (4f * scale);
        var inputWidth = MathF.Max(140f * scale, contentWidth - labelWidth - gap);

        SetCardContentStart(contentStartX);
        ImGui.SetNextItemWidth(inputWidth);
        bool changed;
        using (SettingsInput.PushStyle())
        {
            changed = ImGui.InputText(id, ref value, maxLength, flags);
        }

        ImGui.SameLine(0f, gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        return changed;
    }

    private static PopupModalScope BeginPopupModal(string label, ref bool open)
        => new(ImGui.BeginPopupModal(label, ref open, UiSharedService.PopupWindowFlags));

    private readonly struct PopupModalScope(bool success) : IDisposable
    {
        public bool Success { get; } = success;

        public void Dispose()
        {
            if (Success)
            {
                ImGui.EndPopup();
            }
        }
    }

    private static SettingsCardLayout BeginSettingsCard(string title, SettingsCardStyle? styleOverride = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var style = styleOverride ?? new SettingsCardStyle();
        ImGui.SetCursorPosX(ImGui.GetCursorStartPos().X);
        var min = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var contentInsetX = style.ContentInsetX * scale;
        var contentWidth = MathF.Max(1f, width - (contentInsetX * 2f));
        var contentStartX = ImGui.GetCursorPosX() + contentInsetX;

        ImGui.Dummy(new Vector2(0f, SettingsCard.CalcHeaderReserve(title, style)));
        SetCardContentStart(contentStartX);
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
        SetCardContentStart(contentStartX);
    }

    private static void SetCardContentStart(float contentStartX)
    {
        ImGui.SetCursorPosX(contentStartX);
    }

    private static void DrawSettingsCardInfoCallout(float contentStartX, float contentWidth, params string[] sections)
        => DrawSettingsCardInfoCallout(contentStartX, contentWidth, UIColors.Get("LightlessPurpleActive"), sections);

    private static void DrawSettingsCardInfoCallout(float contentStartX, float contentWidth, Vector4 accent, params string[] sections)
    {
        AddSettingsCardSectionSpacing(contentStartX);
        InfoCallout.Draw(sections, accent, contentWidth, InfoCalloutStyle.InsideCard);
    }

    private void DrawMessageCard(string title, Vector4 accent, Vector4 messageAccent, params string[] sections)
    {
        var layout = BeginSettingsCard(title);
        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, messageAccent, sections);
        EndSettingsCard(title, accent, layout);
    }

    private void DrawDeleteFilesModal()
    {
        using var popup = BeginPopupModal("Delete all your files?", ref _deleteFilesPopupModalShown);
        if (!popup.Success)
        {
            return;
        }

        UiSharedService.TextWrapped(
            "All your own uploaded files on the service will be deleted.\nThis operation cannot be undone.");
        ImGui.TextUnformatted("Are you sure you want to continue?");
        ImGui.Separator();
        ImGui.Spacing();

        var buttonSize = (ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X -
                          ImGui.GetStyle().ItemSpacing.X) / 2;

        if (ImGui.Button("Delete everything", new Vector2(buttonSize, 0)))
        {
            _ = _ctx.FileTransferManager.DeleteAllFiles();
            _deleteFilesPopupModalShown = false;
        }

        ImGui.SameLine();

        if (ImGui.Button("Cancel##cancelDelete", new Vector2(buttonSize, 0)))
        {
            _deleteFilesPopupModalShown = false;
        }

        UiSharedService.SetScaledWindowSize(325);
    }

    private void DrawDeleteAccountModal()
    {
        using var popup = BeginPopupModal("Delete your account?", ref _deleteAccountPopupModalShown);
        if (!popup.Success)
        {
            return;
        }

        UiSharedService.TextWrapped(
            "Your account and all associated files and data on the service will be deleted.");
        UiSharedService.TextWrapped("Your UID will be removed from all pairing lists.");
        ImGui.TextUnformatted("Are you sure you want to continue?");
        ImGui.Separator();
        ImGui.Spacing();

        var buttonSize = (ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X -
                          ImGui.GetStyle().ItemSpacing.X) / 2;

        if (ImGui.Button("Delete account", new Vector2(buttonSize, 0)))
        {
            _ = _ctx.ApiController.UserDelete();
            _deleteAccountPopupModalShown = false;
            _ctx.Mediator.Publish(new SwitchToIntroUiMessage());
        }

        ImGui.SameLine();

        if (ImGui.Button("Cancel##cancelDelete", new Vector2(buttonSize, 0)))
        {
            _deleteAccountPopupModalShown = false;
        }

        UiSharedService.SetScaledWindowSize(325);
    }

    private void DrawCensusOption(in SettingsCardLayout layout)
    {
        var sendCensus = _ctx.ServerConfigurationManager.SendCensusData;

        DrawNestedToggleRow(
            layout.ContentStartX,
            "##service-send-census-data",
            "Send statistical census data",
            ref sendCensus,
            value => _ctx.ServerConfigurationManager.SendCensusData = value);

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Allows sending temporary census data to the currently connected service.",
            "Census includes your current world, gender, race, and clan.",
            "The data is removed on disconnect. Disable this and reconnect if you do not want to participate.");
    }

    private void DrawSecretKeyConversionSection(ServerStorage selectedServer)
    {
        if (selectedServer.UseOAuth2 && !string.IsNullOrEmpty(selectedServer.OAuthToken))
        {
            bool hasSetSecretKeysButNoUid =
                selectedServer.Authentications.Snapshot.Exists(u =>
                    u.SecretKeyIdx != -1 && string.IsNullOrEmpty(u.UID));
            if (hasSetSecretKeysButNoUid)
            {
                ImGui.Dummy(new(5f, 5f));
                UiSharedService.TextWrapped(
                    "Some entries have been detected that have previously been assigned secret keys but not UIDs. " +
                    "Press this button below to attempt to convert those entries.");
                using (ImRaii.Disabled(_secretKeysConversionTask != null &&
                                       !_secretKeysConversionTask.IsCompleted))
                {
                    _secretKeysConversionCts ??= new();
                    if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.ArrowsLeftRight,
                            "Try to Convert Secret Keys to UIDs"))
                    {
                        _secretKeysConversionTask =
                            ConvertSecretKeysToUIDs(selectedServer, _secretKeysConversionCts.Token);
                    }
                }

                if (_secretKeysConversionTask != null && !_secretKeysConversionTask.IsCompleted)
                {
                    UiSharedService.ColorTextWrapped("Converting Secret Keys to UIDs",
                        UIColors.Get("LightlessYellow"));
                }

                if (_secretKeysConversionTask != null && _secretKeysConversionTask.IsCompletedSuccessfully)
                {
                    Vector4? textColor = null;
                    if (_secretKeysConversionTask.Result.PartialSuccess)
                    {
                        textColor = UIColors.Get("LightlessYellow");
                    }

                    if (!_secretKeysConversionTask.Result.Success)
                    {
                        textColor = ImGuiColors.DalamudRed;
                    }

                    string text = $"Conversion has completed: {_secretKeysConversionTask.Result.Result}";
                    if (textColor == null)
                    {
                        UiSharedService.TextWrapped(text);
                    }
                    else
                    {
                        UiSharedService.ColorTextWrapped(text, textColor!.Value);
                    }

                    if (!_secretKeysConversionTask.Result.Success ||
                        _secretKeysConversionTask.Result.PartialSuccess)
                    {
                        UiSharedService.TextWrapped(
                            "In case of conversion failures, please set the UIDs for the failed conversions manually.");
                    }
                }
            }
        }
    }

    private void DrawYourCharacterSection(ServerStorage selectedServer, float contentStartX)
    {
        string youName = _ctx.DalamudUtilService.GetPlayerName();
        uint youWorld = _ctx.DalamudUtilService.GetHomeWorldId();
        ulong youCid = _ctx.DalamudUtilService.GetCID();
        if (!selectedServer.Authentications.Snapshot.Exists(a =>
                string.Equals(a.CharacterName, youName, StringComparison.Ordinal) && a.WorldId == youWorld))
        {
            SetCardContentStart(contentStartX);
            _ctx.UiShared.BigText("Your Character is not Configured", ImGuiColors.DalamudRed);
            SetCardContentStart(contentStartX);
            UiSharedService.ColorTextWrapped(
                "You have currently no character configured that corresponds to your current name and world.",
                ImGuiColors.DalamudRed);
            var authWithCid = youCid != 0
                ? selectedServer.Authentications.Snapshot.Find(f => f.LastSeenCID != 0 && f.LastSeenCID == youCid)
                : null;
            if (authWithCid != null)
            {
                ImGuiHelpers.ScaledDummy(5);
                SetCardContentStart(contentStartX);
                UiSharedService.ColorTextWrapped(
                    "A potential rename/world change from this character was detected:",
                    UIColors.Get("LightlessYellow"));
                SetCardContentStart(contentStartX);
                using (ImRaii.PushIndent(10f))
                    UiSharedService.ColorText(
                        "Entry: " + authWithCid.CharacterName + " - " +
                        (_ctx.DalamudUtilService.WorldData.Value.TryGetValue((ushort)authWithCid.WorldId, out var oldWorld) ? oldWorld : "Unknown"),
                        UIColors.Get("LightlessBlue"));
                SetCardContentStart(contentStartX);
                UiSharedService.ColorText(
                    "Press the button below to adjust that entry to your current character:",
                    UIColors.Get("LightlessYellow"));
                SetCardContentStart(contentStartX);
                using (ImRaii.PushIndent(10f))
                    UiSharedService.ColorText(
                        "Current: " + youName + " - " +
                        (_ctx.DalamudUtilService.WorldData.Value.TryGetValue((ushort)youWorld, out var curWorld) ? curWorld : "Unknown"),
                        UIColors.Get("LightlessBlue"));
                ImGuiHelpers.ScaledDummy(5);
                SetCardContentStart(contentStartX);
                if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.ArrowRight,
                        "Update Entry to Current Character"))
                {
                    authWithCid.CharacterName = youName;
                    authWithCid.WorldId = youWorld;
                    _ctx.ServerConfigurationManager.Save();
                }
            }
        }
    }

    private void DrawAddCharacterButtons(ServerStorage selectedServer, int idx, float contentStartX)
    {
        if (DrawAddCurrentCharacterButton(selectedServer, idx, contentStartX))
        {
            ImGui.SameLine();
        }
        else
        {
            SetCardContentStart(contentStartX);
        }

        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Plus, "Add new character"))
        {
            _ctx.ServerConfigurationManager.AddEmptyCharacterToServer(idx);
            _editingCharacter = selectedServer.Authentications.LastOrDefault();
        }
    }

    private bool DrawAddCurrentCharacterButton(ServerStorage selectedServer, int idx, float contentStartX)
    {
        string youName = _ctx.DalamudUtilService.GetPlayerName();
        uint youWorld = _ctx.DalamudUtilService.GetHomeWorldId();
        if (selectedServer.Authentications.Snapshot.Exists(c =>
                string.Equals(c.CharacterName, youName, StringComparison.Ordinal)
                && c.WorldId == youWorld))
        {
            return false;
        }

        SetCardContentStart(contentStartX);
        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.User, "Add current character"))
        {
            _ctx.ServerConfigurationManager.AddCurrentCharacterToServer(idx);
            _editingCharacter = selectedServer.Authentications.LastOrDefault();
        }

        return true;
    }


    private async Task<(bool Success, bool partialSuccess, string Result)> ConvertSecretKeysToUIDs(
        ServerStorage serverStorage, CancellationToken token)
    {
        string serviceUri = serverStorage.ServerUri;
        string? oauthToken = serverStorage.OAuthToken;
        List<Authentication> failedConversions = [.. serverStorage.Authentications.Where(u => u.SecretKeyIdx == -1 && string.IsNullOrEmpty(u.UID))];
        List<Authentication> conversionsToAttempt = [.. serverStorage.Authentications.Where(u => u.SecretKeyIdx != -1 && string.IsNullOrEmpty(u.UID))];
        List<Authentication> successfulConversions = [];
        Dictionary<string, List<Authentication>> secretKeyMapping = new(StringComparer.Ordinal);
        foreach (var authEntry in conversionsToAttempt)
        {
            if (!serverStorage.SecretKeys.TryGetValue(authEntry.SecretKeyIdx, out var secretKey))
            {
                failedConversions.Add(authEntry);
                continue;
            }

            if (!secretKeyMapping.TryGetValue(secretKey.Key, out List<Authentication>? authList))
            {
                secretKeyMapping[secretKey.Key] = authList = [];
            }

            authList.Add(authEntry);
        }

        if (secretKeyMapping.Count == 0)
        {
            return (false, false,
                $"Failed to convert {failedConversions.Count} entries: " +
                string.Join(", ", failedConversions.Select(k => k.CharacterName)));
        }

        if (!ServerConfigurationMaintenance.TryGetHttpBaseUri(serverStorage.ServerUri, out _))
        {
            return (false, false, "The service URI is invalid. Failed to convert all entries.");
        }

        ServiceRoute route = await _ctx.GatewayRoutes.SelectAsync(serverStorage, token).ConfigureAwait(false);
        var oauthCheckUri = LightlessAuth.GetUIDsBasedOnSecretKeyFullPath(route.BaseUri);
        using HttpRequestMessage requestMessage = new(HttpMethod.Post, oauthCheckUri);
        requestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", oauthToken);
        requestMessage.Content = JsonContent.Create(secretKeyMapping.Keys);

        using var response = await _ctx.HttpClient.SendAsync(requestMessage, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return (false, false, $"The service returned {response.StatusCode}. Failed to convert all entries.");
        }

        Dictionary<string, string>? secretKeyUidMapping = await JsonSerializer
            .DeserializeAsync<Dictionary<string, string>>
                (await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), cancellationToken: token)
            .ConfigureAwait(false);
        if (secretKeyUidMapping == null)
        {
            return (false, false, $"Failed to parse the server response. Failed to convert all entries.");
        }

        return await _ctx.DalamudUtilService.RunOnFrameworkThread(() =>
        {
            if (!string.Equals(serverStorage.ServerUri, serviceUri, StringComparison.Ordinal)
                || !ReferenceEquals(serverStorage.OAuthToken, oauthToken))
            {
                return (false, false, "The service or login changed. Please try the conversion again.");
            }

            foreach (var entry in secretKeyMapping)
            {
                foreach (var auth in entry.Value)
                {
                    if (!serverStorage.Authentications.Any(current => ReferenceEquals(current, auth))
                        || !string.IsNullOrEmpty(auth.UID)
                        || !serverStorage.SecretKeys.TryGetValue(auth.SecretKeyIdx, out var key)
                        || !string.Equals(key.Key, entry.Key, StringComparison.Ordinal))
                        continue;

                    if (!secretKeyUidMapping.TryGetValue(entry.Key, out var assignedUid) || string.IsNullOrEmpty(assignedUid))
                    {
                        failedConversions.Add(auth);
                        continue;
                    }
                    auth.UID = assignedUid;
                    successfulConversions.Add(auth);
                }
            }

            if (successfulConversions.Count > 0)
                _ctx.ServerConfigurationManager.Save();

            StringBuilder sb = new();
            sb.Append("Conversion complete." + Environment.NewLine);
            sb.Append($"Successfully converted {successfulConversions.Count} entries." + Environment.NewLine);
            if (failedConversions.Count > 0)
            {
                sb.Append($"Failed to convert {failedConversions.Count} entries, assign those manually: ");
                sb.Append(string.Join(", ", failedConversions.Select(k => k.CharacterName)));
            }
            return (true, failedConversions.Count != 0, sb.ToString());
        }, token).ConfigureAwait(false);
    }

}