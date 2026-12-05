using Dalamud.Game.Gui.Dtr;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Services;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR.Utils;
using System.Text;

namespace LightlessSync.UI.ServerInfoBar;

internal sealed class SyncStatusEntry(ApiController api, PairUiService pairs, LightlessMediator mediator)
    : ServerInfoBarEntry<SyncStatusEntry.State>("Lightless Sync")
{
    internal readonly record struct State(bool Connected, int PairVersion, bool PreferNotes, bool ShowUid,
        DtrColors Colors, DtrColors InRangeColors);

    public override bool IsEnabled(LightlessConfig config) => config.EnableDtrEntry;

    protected override State ReadState(LightlessConfig config)
        => api.IsConnected
            ? new(true, pairs.PairStateVersion, config.PreferNoteInDtrTooltip, config.ShowUidInDtrTooltip,
                config.UseColorsInDtr ? config.DtrColorsDefault : default, config.UseColorsInDtr ? config.DtrColorsPairsInRange : default)
            : new(false, 0, false, false, config.UseColorsInDtr ? config.DtrColorsNotConnected : default, default);

    protected override ServerInfoBarContent Format(State state)
    {
        const string connected = "Lightless Sync: Connected";
        if (!state.Connected)
            return new("\uE044 \uE04C", "Lightless Sync: Not Connected", state.Colors);

        int count = 0;
        StringBuilder? tooltip = null;
        foreach (var pair in pairs.GetSnapshot().PairsByUid.Values)
        {
            if (!pair.IsVisible || pair.IsPaused)
                continue;

            ++count;
            tooltip ??= new StringBuilder(connected).AppendLine().Append("----------");
            tooltip.AppendLine().Append(state.PreferNotes ? pair.GetNote() ?? pair.PlayerName : pair.PlayerName);
            if (state.ShowUid)
                tooltip.Append(" (").Append(pair.UserData.AliasOrUID).Append(')');
        }

        return new($"\uE044 {count}", tooltip?.ToString() ?? connected, count == 0 ? state.Colors : state.InRangeColors);
    }

    protected override void OnClick(DtrInteractionEvent interaction)
    {
        if (interaction.ClickType == MouseClickType.Left)
        {
            if (interaction.ModifierKeys.HasFlag(ClickModifierKeys.Shift))
                mediator.Publish(new OpenSettingsUiMessage());
            else
                mediator.Publish(new OpenMainUiMessage());
        }
        else if (interaction.ClickType == MouseClickType.Right)
        {
            var state = api.ServerState;
            if (state is not (ServerState.Reconnecting or ServerState.Disconnecting))
                _ = api.SetConnectionPausedAsync(state is ServerState.Connected or ServerState.Connecting);
        }
    }
}
