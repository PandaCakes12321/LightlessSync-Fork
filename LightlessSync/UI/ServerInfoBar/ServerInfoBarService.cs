using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.NativeWrapper;
using Dalamud.Plugin.Services;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.UI.ServerInfoBar;

internal sealed class ServerInfoBarService(IAddonLifecycle lifecycle, IFramework framework, IGameGui gameGui,
    IDtrBar bar, LightlessConfigService config, IEnumerable<IServerInfoBarEntry> entries, ILogger<ServerInfoBarService> logger)
    : IHostedService, IDisposable
{
    private const string AddonName = "_DTR";
    private readonly (IServerInfoBarEntry Entry, long RetryAfter)[] _entries = entries.Select(static entry => (entry, 0L)).ToArray();
    private readonly Lock _lock = new();
    private bool _running;
    private Task? _stop;

    public Task StartAsync(CancellationToken cancellationToken)
        => FrameworkThreadUtility.RunAsync(framework, Start, cancellationToken);

    private void Start()
    {
        using (_lock.EnterScope())
        {
            if (_running || _stop is not null || framework.IsFrameworkUnloading)
                return;

            lifecycle.RegisterListener(AddonEvent.PostDraw, AddonName, OnDraw);
            framework.Update += OnFrameworkUpdate;
            _running = true;
        }
        OnFrameworkUpdate(framework);
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        using var scope = _lock.EnterScope();
        if (!_running || FrameworkUnloadUtility.IsUnloadActive(framework))
            return;

        long now = Environment.TickCount64;
        var current = config.Current;
        bool? ready = null;
        foreach (ref var slot in _entries.AsSpan())
        {
            if (now < slot.RetryAfter)
                continue;

            var entry = slot.Entry;
            try
            {
                entry.Register(bar);
                if (entry.IsEnabled(current) && (ready ??= config.IsSetupReadyForDisplay(current)))
                    entry.Update(current);
                else if (entry.IsShown)
                    entry.Hide(gameGui.GetAddonByName(AddonName));
                slot.RetryAfter = 0;
            }
            catch (Exception ex)
            {
                if (slot.RetryAfter == 0)
                    logger.LogWarning(ex, "Could not update server info bar entry {Title}", entry.Title);
                slot.RetryAfter = Environment.TickCount64 + 1000;
            }
        }
    }

    private void OnDraw(AddonEvent type, AddonArgs args)
    {
        using var scope = _lock.EnterScope();
        if (!_running || !framework.IsInFrameworkUpdateThread || FrameworkUnloadUtility.IsUnloadActive(framework))
            return;

        var addon = args.Addon;
        foreach (var (entry, _) in _entries)
        {
            try
            {
                entry.RefreshNativeTooltip(addon);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not refresh the server info bar tooltip for {Title}", entry.Title);
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_stop is not null || !_running)
                return _stop ??= Task.CompletedTask;

            _running = false;
            framework.Update -= OnFrameworkUpdate;
            lifecycle.UnregisterListener(AddonEvent.PostDraw, AddonName, OnDraw);
            return _stop = ReleaseEntriesAsync(cancellationToken);
        }
    }

    private async Task ReleaseEntriesAsync(CancellationToken cancellationToken)
    {
        bool released = false;
        try
        {
            if (!framework.IsFrameworkUnloading && _entries.Any(static slot => slot.Entry.IsShown))
            {
                released = await FrameworkThreadUtility.TryRunAsync(framework,
                    () => RemoveEntries(framework.IsFrameworkUnloading ? default : gameGui.GetAddonByName(AddonName)),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!released)
                RemoveEntries(default);
        }
    }

    private void RemoveEntries(AtkUnitBasePtr addon)
    {
        foreach (var (entry, _) in _entries)
        {
            try
            {
                entry.Remove(addon);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not clean up server info bar entry {Title}", entry.Title);
            }
        }
    }

    public void Dispose()
    {
        // Direct disposal must release managed entries without waiting for another game frame.
        _ = StopAsync(new CancellationToken(canceled: true));
    }
}
