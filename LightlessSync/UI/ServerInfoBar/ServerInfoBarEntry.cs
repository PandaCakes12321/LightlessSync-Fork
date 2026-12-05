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

    void Update(AtkUnitBasePtr addon, LightlessConfig config);

    void Hide(AtkUnitBasePtr addon);

    void Remove();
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

    public void Update(AtkUnitBasePtr addon, LightlessConfig config)
    {
        if (_entry is null)
            return;
        _config = config;
        if (!_entry.Shown)
            _entry.Shown = true;
        if (_entry.UserHidden)
            return;

        var state = ReadState(config);
        if (_state is not { } previous || !state.Equals(previous))
        {
            var next = Format(state);
            if (_state is null || !string.Equals(next.Text, _content.Text, StringComparison.Ordinal) || next.Colors != _content.Colors)
                _entry.Text = next.Colors.Format(next.Text);
            if (_state is null || !string.Equals(next.Tooltip, _content.Tooltip, StringComparison.Ordinal))
            {
                _entry.Tooltip = (SeString)next.Tooltip;
                _refreshTooltip = _state.HasValue;
            }
            _content = next;
            _state = state;
        }
        if (_refreshTooltip)
            _refreshTooltip = !ServerInfoBarTooltip.TryUpdate(addon, _entry, _entry.Tooltip);
    }

    private void HandleClick(DtrInteractionEvent interaction)
    {
        if (_entry is { Shown: true, UserHidden: false } && _config is { } config && IsEnabled(config))
            OnClick(interaction);
    }

    public void Hide(AtkUnitBasePtr addon)
    {
        if (_entry is not { Shown: true })
            return;

        ServerInfoBarTooltip.TryUpdate(addon, _entry, null);
        _entry.Shown = false;
        ClearContent();
    }

    public void Remove()
    {
        if (_entry is null)
            return;

        _entry.OnClick = null;
        _entry.Remove();
        _entry = null;
        ClearContent();
    }

    private void ClearContent()
    {
        _config = null;
        _state = null;
        _content = default;
        _refreshTooltip = false;
    }
}
