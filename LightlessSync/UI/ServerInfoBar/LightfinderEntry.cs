using Dalamud.Game.Gui.Dtr;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services;
using LightlessSync.Services.LightFinder;
using System.Text;

namespace LightlessSync.UI.ServerInfoBar;

internal sealed class LightfinderEntry(LightFinderService broadcast, LightFinderPlayerService players, PairRequestService requests)
    : ServerInfoBarEntry<LightfinderEntry.State>("Lightfinder")
{
    internal enum Display { Unavailable, Off, Nearby, Requests }
    internal readonly record struct State(Display Mode, DtrColors Colors, int PlayersVersion = 0, int RequestsVersion = 0, int Seconds = 0);
    private bool _hasUnnamedRequests;

    public override bool IsEnabled(LightlessConfig config) => config.ShowLightfinderInDtr;

    protected override State ReadState(LightlessConfig config)
    {
        DtrColors Colors(DtrColors colors) => config.UseLightfinderColorsInDtr ? colors.SwapChannels() : default;
        var current = broadcast.State.Current;
        if (!current.Known)
            return new(Display.Unavailable, Colors(config.DtrColorsLightfinderUnavailable));
        if (!current.Enabled)
        {
            var seconds = (int)Math.Ceiling(broadcast.RemainingCooldown.GetValueOrDefault().TotalSeconds);
            return new(Display.Off, Colors(seconds > 0 ? config.DtrColorsLightfinderCooldown : config.DtrColorsLightfinderDisabled), Seconds: seconds);
        }
        var enabled = Colors(config.DtrColorsLightfinderEnabled);
        return config.LightfinderDtrDisplayMode == LightfinderDtrDisplayMode.PendingPairRequests
            ? new(Display.Requests, enabled, _hasUnnamedRequests ? players.SnapshotVersion : 0, requests.DisplayVersion)
            : new(Display.Nearby, enabled, players.SnapshotVersion);
    }

    protected override ServerInfoBarContent Format(State state)
    {
        const string icon = "\uE048";
        if (state.Mode == Display.Unavailable)
            return new(icon + " --", "Lightfinder - Unavailable on this server.", state.Colors);
        if (state.Mode == Display.Off)
        {
            const string disabled = "Lightfinder - Disabled";
            return new(icon + " OFF", state.Seconds > 0 ? $"{disabled}{Environment.NewLine}Cooldown: {state.Seconds}s" : disabled, state.Colors);
        }

        var pending = state.Mode == Display.Requests;
        var title = pending ? "Pending pair requests" : "Nearby Lightfinder users";
        var tooltip = new StringBuilder("Lightfinder - Enabled").AppendLine().Append(title).Append(": ");
        int count;
        _hasUnnamedRequests = false;
        if (pending)
        {
            var incoming = requests.GetActiveRequests();
            count = incoming.Count;
            tooltip.Append(count);
            foreach (var request in incoming)
            {
                _hasUnnamedRequests |= string.IsNullOrEmpty(request.DisplayName);
                tooltip.AppendLine().Append(request.SenderName);
            }
        }
        else
        {
            var nearby = players.GetNearbyPlayers();
            count = nearby.Count;
            tooltip.Append(count);
            foreach (var player in nearby)
                tooltip.AppendLine().Append(player.Name);
        }
        return new($"{icon} {count}", tooltip.ToString(), state.Colors);
    }

    protected override void OnClick(DtrInteractionEvent interaction)
    {
        if (interaction.ClickType == MouseClickType.Left)
            broadcast.ToggleBroadcast();
    }
}
