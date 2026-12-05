using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.NativeWrapper;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using LightlessSync.LightlessConfiguration.Configurations;

namespace LightlessSync.UI.ServerInfoBar;

internal readonly record struct ServerInfoBarContent(string Text, string Tooltip, DtrColors Colors);

internal interface IServerInfoBarEntry
{
    string Title { get; }

    bool IsShown { get; }

    bool IsEnabled(LightlessConfig config);

    void Register(IDtrBar bar);

    void Update(LightlessConfig config);

    void RefreshNativeTooltip(AtkUnitBasePtr addon);

    void Hide(AtkUnitBasePtr addon);

    void Remove(AtkUnitBasePtr addon = default);
}

internal abstract class ServerInfoBarEntry<TState>(string title) : IServerInfoBarEntry where TState : struct, IEquatable<TState>
{
    private IDtrBarEntry? _entry;
    private LightlessConfig? _config;
    private TState? _state;
    private ServerInfoBarContent _content;
    private bool _refreshTooltip;

    public string Title => title;
    public bool IsShown => _entry is { Shown: true };
    public abstract bool IsEnabled(LightlessConfig config);
    protected abstract TState ReadState(LightlessConfig config);
    protected abstract ServerInfoBarContent Format(TState state);
    protected abstract void OnClick(DtrInteractionEvent interaction);

    public void Register(IDtrBar bar)
    {
        if (_entry is not null)
            return;

        var entry = bar.Get(title);
        entry.Shown = false;
        entry.OnClick = HandleClick;
        _entry = entry;
    }

    public void Update(LightlessConfig config)
    {
        if (_entry is not { } entry)
            return;
        _config = config;
        if (!entry.UserHidden)
        {
            var state = ReadState(config);
            if (_state is not { } previous || !state.Equals(previous))
            {
                var next = Format(state);
                if (!string.Equals(next.Text, _content.Text, StringComparison.Ordinal) || next.Colors != _content.Colors)
                    entry.Text = next.Colors.Format(next.Text);
                if (!string.Equals(next.Tooltip, _content.Tooltip, StringComparison.Ordinal))
                {
                    entry.Tooltip = (SeString)next.Tooltip;
                    _refreshTooltip = _state.HasValue;
                }
                _content = next;
                _state = state;
            }
        }
        if (!entry.Shown)
            entry.Shown = true;
    }

    public void RefreshNativeTooltip(AtkUnitBasePtr addon)
    {
        if (_refreshTooltip && _entry is { } entry)
        {
            _refreshTooltip = false;
            _refreshTooltip = !ServerInfoBarTooltip.TryUpdate(addon, entry, entry.Tooltip);
        }
    }

    private void HandleClick(DtrInteractionEvent interaction)
    {
        if (_entry is { Shown: true, UserHidden: false } && _config is { } config && IsEnabled(config))
            OnClick(interaction);
    }

    public void Hide(AtkUnitBasePtr addon)
    {
        if (_entry is not { } entry)
            return;

        bool wasShown = entry.Shown;
        if (wasShown)
            entry.Shown = false;
        _config = null;
        _state = null;
        _content = default;
        _refreshTooltip = false;
        if (wasShown && addon.Address != 0)
            ServerInfoBarTooltip.TryUpdate(addon, entry, null);
    }

    public void Remove(AtkUnitBasePtr addon = default)
    {
        if (_entry is not { } entry)
            return;

        try
        {
            Hide(addon);
        }
        finally
        {
            _entry = null;
            entry.OnClick = null;
            entry.Remove();
        }
    }
}
