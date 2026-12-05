using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Routing;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.SignalR.Utils;
using System.Numerics;

namespace LightlessSync.UI.Settings;

internal static class RoutingSettingsUi
{
    internal static void DrawGateway(SettingsContext context, ServerStorage server, float width)
    {
        using var id = ImRaii.PushId("service-route");
        using var group = ImRaii.Group();

        GatewayEndpoint[] gateways = context.GatewayRoutes.GetApproved(server);
        GatewayEndpoint? selected = null;
        foreach (GatewayEndpoint gateway in gateways)
            if (string.Equals(gateway.Id, server.PreferredGatewayId, StringComparison.Ordinal))
            {
                selected = gateway;
                break;
            }

        string preview = !server.EnableGateways ? "Direct to main"
            : server.PreferredGatewayId is null ? "Automatic"
            : selected?.Name ?? "Unavailable gateway";
        using (var combo = BeginChoice("Route", preview, width))
        {
            if (combo)
            {
                if (Choice("Direct to main", !server.EnableGateways)) SetRoute(false, server.PreferredGatewayId);
                if (Choice("Automatic", server.EnableGateways && server.PreferredGatewayId is null)) SetRoute(true, null);
                if (gateways.Length > 0) ImGui.Separator();
                foreach (GatewayEndpoint gateway in gateways)
                {
                    using var gatewayId = ImRaii.PushId(gateway.Id);
                    if (Choice(gateway.Name, server.EnableGateways && string.Equals(gateway.Id, server.PreferredGatewayId, StringComparison.Ordinal)))
                        SetRoute(true, gateway.Id);
                }
            }
        }

        var session = context.ApiController.ConnectionSession;
        bool connected = context.ApiController.IsConnected && session is not null && ReferenceEquals(session.Server, server);
        string current = connected
            ? session!.Route.IsDirect ? "Direct to main" : session.Route.Name
            : ReferenceEquals(context.ServerConfigurationManager.CurrentServer, server)
                && context.ApiController.ServerState is ServerState.Connecting or ServerState.Reconnecting
                    ? "Connecting..." : "Not connected to this service";
        ImGui.Spacing();
        DrawStatus("Current", current, connected, width);
        ImGui.Spacing();
        DrawNote(!server.EnableGateways
            ? "Connect straight to the main service."
            : server.PreferredGatewayId is null
                ? "Prefer main. Use a healthy gateway when main is unavailable."
                : "Only this gateway will be used.", width);
        if (server.EnableGateways && server.PreferredGatewayId is not null && selected is null)
            DrawNote("The saved gateway is unavailable. Select Automatic or another gateway to connect.", width, warning: true);
        else if (server.EnableGateways && context.GatewayRoutes.GetStatus(server).Failure is { } failure)
            DrawNote(failure, width, warning: true);
        else if (server.EnableGateways && gateways.Length == 0)
            DrawNote("No gateways are currently listed for this service. Automatic can still connect directly.", width);

        DrawNote(ReferenceEquals(context.ServerConfigurationManager.CurrentServer, server)
            ? $"For {ServiceName(server)}. Route changes reconnect this service."
            : $"For {ServiceName(server)}. Used the next time you connect.", width);

        void SetRoute(bool enabled, string? gatewayId)
        {
            if (server.EnableGateways == enabled && string.Equals(server.PreferredGatewayId, gatewayId, StringComparison.Ordinal)) return;
            server.EnableGateways = enabled;
            server.PreferredGatewayId = gatewayId;
            context.ServerConfigurationManager.Save();
        }
    }

    internal static void DrawRegion(SettingsContext context, float width)
    {
        using var id = ImRaii.PushId("download-region");
        using var group = ImRaii.Group();
        FileTransferCatalogSnapshot catalog = context.FileTransferOrchestrator.DownloadCatalog;
        ServerStorage server = catalog.Connection?.Session.Server ?? context.ServerConfigurationManager.CurrentServer;

        string? selectedId = server.PreferredDownloadRegionId;
        IReadOnlyList<FileTransferRegion> regions = catalog.Servers?.Regions ?? [];
        FileTransferRegion? selected = null;
        foreach (FileTransferRegion region in regions)
            if (string.Equals(region.Id, selectedId, StringComparison.Ordinal))
            {
                selected = region;
                break;
            }

        string preview = selectedId is null ? "Automatic" : selected?.Name
            ?? (catalog.Servers is null ? "Saved region" : "Unavailable region");
        using (ImRaii.Disabled(regions.Count == 0 && selectedId is null))
        using (var combo = BeginChoice("Prefer", preview, width))
        {
            if (combo)
            {
                if (Choice("Automatic", selectedId is null)) SetRegion(null);
                foreach (FileTransferRegion region in regions)
                {
                    using var regionId = ImRaii.PushId(region.Id);
                    if (Choice(region.Name, string.Equals(region.Id, selectedId, StringComparison.Ordinal)))
                        SetRegion(region.Id);
                }
            }
        }

        ImGui.Spacing();
        SettingsHelper.DrawDownloadServerCatalog(context, width);
        ImGui.Spacing();
        DrawNote(selectedId is null
            ? "Automatically selects best download sources."
            : "Other regions remain available as fallback when needed.", width);

        if (catalog.Servers is { SupportsRegionSelection: true } && selectedId is not null && selected is null)
            DrawNote("Your saved region is unavailable. Other regions will be used until it returns, or you can choose a different preference.", width, warning: true);
        else if (catalog.Servers is { SupportsRegionSelection: true, Regions.Count: 0 })
            DrawNote("No download regions are currently available. Downloads can still use other available sources.", width);

        DrawNote($"For {ServiceName(server)}. Applies to new downloads; no reconnect needed.", width);

        void SetRegion(string? regionId)
        {
            if (string.Equals(server.PreferredDownloadRegionId, regionId, StringComparison.Ordinal)) return;
            server.PreferredDownloadRegionId = regionId;
            context.ServerConfigurationManager.Save();
        }
    }

    private static string ServiceName(ServerStorage server)
        => string.IsNullOrWhiteSpace(server.ServerName) ? server.ServerUri : server.ServerName;

    private static UiSharedService.ComboScope BeginChoice(string label, string preview, float width)
    {
        float labelWidth = 80f * ImGuiHelpers.GlobalScale;
        bool inline = width >= 300f * ImGuiHelpers.GlobalScale;
        if (inline) ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        if (inline) ImGui.SameLine(0f, MathF.Max(0f, labelWidth - ImGui.CalcTextSize(label).X));
        ImGui.SetNextItemWidth(Math.Min(inline ? width - labelWidth : width, 420f * ImGuiHelpers.GlobalScale));
        return UiSharedService.BeginCombo("##choice", preview);
    }

    private static bool Choice(string label, bool selected)
    {
        bool changed = ImGui.Selectable(label, selected) && !selected;
        if (selected) ImGui.SetItemDefaultFocus();
        return changed;
    }

    private static void DrawStatus(string label, string value, bool connected, float width)
    {
        float labelWidth = 80f * ImGuiHelpers.GlobalScale;
        float pillWidth = StatusPill.CalcSize(value).X;
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(label);
        if (labelWidth + pillWidth <= width) ImGui.SameLine(0f, MathF.Max(0f, labelWidth - ImGui.CalcTextSize(label).X));
        if (pillWidth <= width)
            StatusPill.Draw("##current-route", value, UIColors.Get(connected ? "LightlessGreen" : "LightlessPurple"));
        else
            DrawNote(value, width);
    }

    private static void DrawNote(string text, float width, bool warning = false)
    {
        using var color = ImRaii.PushColor(ImGuiCol.Text, warning
            ? UIColors.Get("LightlessYellow") : Vector4.Lerp(ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled],
                ImGui.GetStyle().Colors[(int)ImGuiCol.Text], 0.2f));
        using var wrap = ImRaiiScope.TextWrapPos(ImGui.GetCursorPosX() + width);
        ImGui.TextUnformatted(text);
    }
}