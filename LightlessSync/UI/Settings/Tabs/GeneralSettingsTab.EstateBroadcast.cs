using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.LightFinder;
using LightlessSync.UI.FreyjaUI;
using System.Numerics;

namespace LightlessSync.UI.Settings.Tabs;

public sealed partial class GeneralSettingsTab
{
    private (string ServiceUri, string Uid, EstateAddress Address)? _estateDraftScope;
    private string? _estateDraftGid;
    private bool _estateDraftIncludeYard = true;
    private EstateRegistrationResult? _estateRegistrationFeedback;

    private void DrawEstateBroadcastSettings()
    {
        var snapshot = _ctx.EstateBroadcastCoordinator.GetUiSnapshot();

        SubcategoryChip.Draw("Automatic Estate Broadcasting", UIColors.Get("LightlessPurple"));
        DrawEstateAutomationCard(
            snapshot.Enabled,
            snapshot.NotifyOnStart,
            snapshot.NotifyOnStop,
            snapshot.StatusText);
        DrawRegisterCurrentEstateCard(snapshot.CurrentLocation, snapshot.Registrations);
        DrawRegisteredEstatesCard(snapshot.Registrations);
    }

    private void DrawEstateAutomationCard(
        bool enabled,
        bool notifyOnStart,
        bool notifyOnStop,
        string statusText)
    {
        const string title = "Automatic estate broadcasting";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (SettingsCardScope.DrawHeaderToggle(
                "##automatic-estate-broadcasting",
                ref enabled,
                accent,
                layout.Min,
                layout.Width,
                layout.Style))
        {
            _ctx.EstateBroadcastCoordinator.SetEnabled(enabled);
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Automatically advertises the Syncshell registered to the house, apartment, or yard you enter. Only one Syncshell is broadcast at a time. Can be manually overriden.");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawNestedToggleRow(
            layout.ContentStartX,
            "##automatic-estate-notify-start",
            "Notify when automatic estate broadcasting starts",
            ref notifyOnStart,
            value => _ctx.EstateBroadcastCoordinator.SetNotifyOnStart(value));

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawNestedToggleRow(
            layout.ContentStartX,
            "##automatic-estate-notify-stop",
            "Notify when automatic estate broadcasting stops",
            ref notifyOnStop,
            value => _ctx.EstateBroadcastCoordinator.SetNotifyOnStop(value));

        if (!string.IsNullOrWhiteSpace(statusText))
        {
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawEstateMutedText(layout.ContentStartX, layout.ContentWidth, $"Status: {statusText}");
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawRegisterCurrentEstateCard(
        EstateLocationResolution currentResolution,
        IReadOnlyList<EstateBroadcastRegistration> registrations)
    {
        const string title = "Register current estate";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (currentResolution.Status != EstateLocationResolutionStatus.Resolved
            || currentResolution.Location is not { } currentLocation)
        {
            _estateDraftScope = null;
            _estateDraftGid = null;
            _estateRegistrationFeedback = null;
            DrawEstateMutedText(
                layout.ContentStartX,
                layout.ContentWidth,
                GetEstateRegistrationUnavailableText(currentResolution));
            EndSettingsCard(title, accent, layout);
            return;
        }

        var address = currentLocation.Address;
        var currentServiceUri = _ctx.ServerConfigurationManager.CurrentApiUrl;
        var currentUid = _ctx.ApiController.UID;
        var existing = registrations.FirstOrDefault(registration =>
            registration.IsFor(currentServiceUri, currentUid, address));
        EnsureEstateDraft(currentServiceUri, currentUid, address, existing);

        _ctx.UiShared.WorldData.TryGetValue(address.WorldId, out var worldName);
        var areaLabel = currentLocation.Area == EstateLocationArea.Yard ? "Yard" : "Interior";
        DrawEstateMutedText(
            layout.ContentStartX,
            layout.ContentWidth,
            $"Current location: {address.ToDisplayString(worldName)} ({areaLabel})");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        ImGui.SetCursorPosX(layout.ContentStartX);
        ImGui.TextUnformatted("Syncshell to broadcast");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawCurrentEstateSyncshellSelector(layout.ContentStartX, layout.ContentWidth, existing);

        if (address.Kind == EstateKind.House)
        {
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##automatic-estate-include-yard",
                "Include yard",
                ref _estateDraftIncludeYard,
                value => _estateDraftIncludeYard = value);
        }
        else
        {
            _estateDraftIncludeYard = false;
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawEstateMutedText(layout.ContentStartX, layout.ContentWidth, "Apartment registrations apply only to the selected room.");
        }

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        var canRegister = TryGetAvailableEstateSyncshell(_estateDraftGid, out var selectedSyncshell);
        using (ImRaii.Disabled(!canRegister))
        {
            var buttonLabel = existing is null ? "Register this estate" : "Update registration";
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Save, buttonLabel))
            {
                var result = _ctx.EstateBroadcastCoordinator.RegisterCurrentEstate(
                    selectedSyncshell.Gid!,
                    selectedSyncshell.Label,
                    address.Kind == EstateKind.House && _estateDraftIncludeYard);
                _estateRegistrationFeedback = result;
            }
        }

        if (!canRegister)
        {
            UiSharedService.AttachToolTip("Choose an owned or moderated Syncshell before registering this estate.");
        }

        if (_estateRegistrationFeedback is { } feedback)
        {
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            ImGui.SetCursorPosX(layout.ContentStartX);
            ImGui.PushTextWrapPos(layout.ContentStartX + layout.ContentWidth);
            ImGui.TextColored(
                feedback.Success ? UIColors.Get("LightlessGreen") : UIColors.Get("DimRed"),
                feedback.Message);
            ImGui.PopTextWrapPos();
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawCurrentEstateSyncshellSelector(
        float contentStartX,
        float contentWidth,
        EstateBroadcastRegistration? existing)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var refreshWidth = _ctx.UiShared.GetIconButtonSize(FontAwesomeIcon.Sync).X;
        var selectorWidth = MathF.Max(120f * scale, contentWidth - refreshWidth - spacing);
        var fallbackLabel = existing is null
            ? "Choose a Syncshell..."
            : GetRegistrationShellName(existing);

        ImGui.SetCursorPosX(contentStartX);
        DrawEstateSyncshellSelector(
            "##automatic-estate-current-syncshell",
            ref _estateDraftGid,
            fallbackLabel,
            selectorWidth,
            markMissingUnavailable: existing is not null,
            out _);

        ImGui.SameLine(0f, spacing);
        if (_ctx.UiShared.IconButton(FontAwesomeIcon.Sync))
        {
            _ctx.LightFinderSyncshellService.Refresh();
        }
        UiSharedService.AttachToolTip("Refresh owned and moderated Syncshells.");
    }

    private void DrawRegisteredEstatesCard(IReadOnlyList<EstateBroadcastRegistration> registrations)
    {
        const string title = "Registered estates";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (registrations.Count == 0)
        {
            DrawEstateMutedText(layout.ContentStartX, layout.ContentWidth, "No estates are registered.");
            EndSettingsCard(title, accent, layout);
            return;
        }

        ImGui.SetCursorPosX(layout.ContentStartX);
        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg
                                      | ImGuiTableFlags.BordersInnerH
                                      | ImGuiTableFlags.BordersInnerV
                                      | ImGuiTableFlags.SizingStretchProp;
        if (ImGui.BeginTable("##automatic-estate-registrations", 4, flags, new Vector2(layout.ContentWidth, 0f)))
        {
            ImGui.TableSetupColumn("Estate", ImGuiTableColumnFlags.WidthStretch, 1.45f);
            ImGui.TableSetupColumn("Syncshell", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("Yard", ImGuiTableColumnFlags.WidthFixed, 58f * layout.Scale);
            ImGui.TableSetupColumn("##Actions", ImGuiTableColumnFlags.WidthFixed, 34f * layout.Scale);
            ImGui.TableHeadersRow();

            for (var index = 0; index < registrations.Count; index++)
            {
                DrawRegisteredEstateRow(registrations[index], index);
            }

            ImGui.EndTable();
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawRegisteredEstateRow(EstateBroadcastRegistration registration, int index)
    {
        var currentServiceUri = _ctx.ServerConfigurationManager.CurrentApiUrl;
        var isCurrentService = EstateBroadcastRegistration.ServiceUrisEqual(registration.ServiceUri, currentServiceUri);
        var includeYard = registration.Estate.Kind == EstateKind.House && registration.IncludeYard;

        ImGui.TableNextRow();
        using var rowId = ImRaii.PushId(index);

        ImGui.TableSetColumnIndex(0);
        _ctx.UiShared.WorldData.TryGetValue(registration.Estate.WorldId, out var worldName);
        ImGui.TextUnformatted(registration.Estate.ToDisplayString(worldName));
        ImGui.TextDisabled(GetEstateServiceLabel(registration.ServiceUri, isCurrentService));

        ImGui.TableSetColumnIndex(1);
        var selectedGid = registration.SyncshellGid;
        using (ImRaii.Disabled(!isCurrentService))
        {
            if (DrawEstateSyncshellSelector(
                "##syncshell",
                ref selectedGid,
                GetRegistrationShellName(registration),
                -1f,
                markMissingUnavailable: isCurrentService,
                out var selectedSyncshell))
            {
                UpdateEstateRegistration(registration, selectedSyncshell.Gid!, selectedSyncshell.Label, includeYard);
            }
        }

        if (!isCurrentService)
        {
            UiSharedService.AttachToolTip("Switch to this Lightless service to change its Syncshell.");
        }

        ImGui.TableSetColumnIndex(2);
        if (registration.Estate.Kind == EstateKind.House)
        {
            if (ImGui.Checkbox("##include-yard", ref includeYard))
            {
                UpdateEstateRegistration(
                    registration, registration.SyncshellGid, registration.LastKnownSyncshellName, includeYard);
            }
            UiSharedService.AttachToolTip("Broadcast while inside this plot's yard as well as its house.");
        }
        else
        {
            ImGui.TextDisabled("-");
        }

        ImGui.TableSetColumnIndex(3);
        if (_ctx.UiShared.IconButton(FontAwesomeIcon.Trash))
        {
            _ctx.EstateBroadcastCoordinator.RemoveRegistration(
                registration.ServiceUri, registration.UserUid, registration.Estate);
            if (IsEstateDraftFor(registration))
            {
                _estateDraftGid = null;
                _estateDraftIncludeYard = registration.Estate.Kind == EstateKind.House;
                _estateRegistrationFeedback = null;
            }
        }
        UiSharedService.AttachToolTip("Remove this automatic estate broadcast registration.");
    }

    private bool DrawEstateSyncshellSelector(
        string id,
        ref string? selectedGid,
        string fallbackLabel,
        float width,
        bool markMissingUnavailable,
        out LightFinderSyncshellOption selectedOption)
    {
        selectedOption = default;
        var options = _ctx.LightFinderSyncshellService.Options;
        var selectedGidValue = selectedGid;
        var hasAvailable = options.Any(static option => option.Gid is not null && option.Available);
        var currentOption = options.FirstOrDefault(option =>
            option.Gid is not null
            && string.Equals(option.Gid, selectedGidValue, StringComparison.Ordinal));
        var hasCurrentOption = currentOption.Gid is not null;
        var preview = hasCurrentOption
            ? currentOption.Label
            : string.IsNullOrWhiteSpace(fallbackLabel) ? "Choose a Syncshell..." : fallbackLabel;

        if (!hasAvailable)
        {
            preview = "No Syncshells available";
        }
        else if (markMissingUnavailable && !string.IsNullOrWhiteSpace(selectedGid) && !hasCurrentOption)
        {
            preview = $"[Unavailable] {preview}";
        }

        var changed = false;
        using var disabled = ImRaii.Disabled(!hasAvailable);
        ImGui.SetNextItemWidth(width);
        using var combo = ImRaii.Combo(id, preview);
        if (combo)
        {
            foreach (var option in options)
            {
                if (option.Gid is null || !option.Available)
                {
                    continue;
                }

                var selected = string.Equals(option.Gid, selectedGid, StringComparison.Ordinal);
                if (ImGui.Selectable(option.Label, selected))
                {
                    selectedGid = option.Gid;
                    selectedOption = option;
                    changed = true;
                }

                if (selected)
                {
                    ImGui.SetItemDefaultFocus();
                }
            }
        }

        if (!hasAvailable)
        {
            UiSharedService.AttachToolTip("No owned or moderated Syncshells are available on the current service.");
        }

        return changed;
    }

    private void EnsureEstateDraft(
        string serviceUri,
        string userUid,
        EstateAddress address,
        EstateBroadcastRegistration? existing)
    {
        if (_estateDraftScope is { } current
            && current.Address == address
            && string.Equals(current.Uid, userUid, StringComparison.Ordinal)
            && EstateBroadcastRegistration.ServiceUrisEqual(current.ServiceUri, serviceUri))
        {
            return;
        }

        _estateDraftScope = (serviceUri, userUid, address);
        _estateDraftGid = existing?.SyncshellGid;
        _estateDraftIncludeYard = address.Kind == EstateKind.House && (existing?.IncludeYard ?? true);
        if (string.IsNullOrWhiteSpace(_estateDraftGid)
            && TryGetAvailableEstateSyncshell(_ctx.ConfigService.Current.SelectedFinderSyncshell, out var selectedSyncshell))
        {
            _estateDraftGid = selectedSyncshell.Gid;
        }

        _estateRegistrationFeedback = null;
    }

    private void UpdateEstateRegistration(
        EstateBroadcastRegistration registration,
        string gid,
        string shellName,
        bool includeYard)
    {
        _ctx.EstateBroadcastCoordinator.UpdateRegistration(
            registration.ServiceUri,
            registration.UserUid,
            registration.Estate,
            gid,
            shellName,
            includeYard);

        if (IsEstateDraftFor(registration))
        {
            _estateDraftGid = gid;
            _estateDraftIncludeYard = registration.Estate.Kind == EstateKind.House && includeYard;
            _estateRegistrationFeedback = null;
        }
    }

    private bool IsEstateDraftFor(EstateBroadcastRegistration registration)
        => _estateDraftScope is { } draft
            && draft.Address == registration.Estate
            && EstateBroadcastRegistration.ServiceUrisEqual(draft.ServiceUri, registration.ServiceUri);

    private bool TryGetAvailableEstateSyncshell(string? gid, out LightFinderSyncshellOption option)
    {
        option = _ctx.LightFinderSyncshellService.Options.FirstOrDefault(candidate =>
            candidate.Gid is not null
            && candidate.Available
            && string.Equals(candidate.Gid, gid, StringComparison.Ordinal));
        return option.Gid is not null;
    }

    private string GetEstateServiceLabel(string serviceUri, bool isCurrentService)
    {
        if (!isCurrentService)
        {
            return serviceUri;
        }

        var serverName = _ctx.ServerConfigurationManager.CurrentServer.ServerName;
        var label = string.IsNullOrWhiteSpace(serverName) ? serviceUri : serverName;
        return $"{label} (current service)";
    }

    private static string GetRegistrationShellName(EstateBroadcastRegistration registration)
        => string.IsNullOrWhiteSpace(registration.LastKnownSyncshellName)
            ? registration.SyncshellGid
            : registration.LastKnownSyncshellName;

    private static string GetEstateRegistrationUnavailableText(EstateLocationResolution resolution)
        => resolution.Reason switch
        {
            EstateLocationResolutionReason.NotOnPlot => "Stand inside a house's yard or enter a supported estate to register it.",
            EstateLocationResolutionReason.UnsupportedHousing => "Free Company chambers and workshops are not supported. Houses and apartment rooms are supported.",
            EstateLocationResolutionReason.NotInHousing => "Enter a house, apartment room, or house yard to register it.",
            _ when resolution.Status == EstateLocationResolutionStatus.Unknown => "Housing location data is still loading.",
            _ => "Enter a house, apartment room, or house yard to register it.",
        };

    private static void DrawEstateMutedText(float contentStartX, float contentWidth, string text)
    {
        ImGui.SetCursorPosX(contentStartX);
        ImGui.PushTextWrapPos(contentStartX + contentWidth);
        ImGui.TextDisabled(text);
        ImGui.PopTextWrapPos();
    }

}
