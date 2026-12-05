using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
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
        lock (_lock)
        {
            if (_running || _stop is not null || framework.IsFrameworkUnloading)
                return;

            lifecycle.RegisterListener(AddonEvent.PostDraw, AddonName, OnDraw);
            RefreshEntries();
            _running = true;
        }
    }

    private void OnDraw(AddonEvent type, AddonArgs args)
    {
        lock (_lock)
        {
            if (!_running || !framework.IsInFrameworkUpdateThread || FrameworkUnloadUtility.IsUnloadActive(framework))
                return;

            RefreshEntries(args);
        }
    }

    private void RefreshEntries(AddonArgs? draw = null)
    {
        long now = Environment.TickCount64;
        LightlessConfig? current = null;
        bool? ready = null;
        foreach (ref var slot in _entries.AsSpan())
        {
            if (now < slot.RetryAfter)
                continue;

            var entry = slot.Entry;
            try
            {
                if (draw is null || slot.RetryAfter != 0)
                    entry.Register(bar);
                if (draw is not null)
                {
                    current ??= config.Current;
                    if (entry.IsEnabled(current) && (ready ??= config.IsSetupReadyForDisplay(current)))
                        entry.Update(draw.Addon, current);
                    else
                        entry.Hide(draw.Addon);
                }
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

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_stop is not null)
                return _stop;
            if (!_running)
                return _stop = Task.CompletedTask;

            _running = false;
            lifecycle.UnregisterListener(AddonEvent.PostDraw, AddonName, OnDraw);
            return _stop = ReleaseEntriesAsync(cancellationToken);
        }
    }

    private async Task ReleaseEntriesAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_entries.Any(static slot => slot.Entry.IsShown) && !framework.IsFrameworkUnloading)
            {
                await FrameworkThreadUtility.TryRunAsync(framework, () =>
                {
                    if (framework.IsFrameworkUnloading)
                        return;
                    var addon = gameGui.GetAddonByName(AddonName);
                    CleanUpEntries(entry => entry.Hide(addon));
                }, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            CleanUpEntries(static entry => entry.Remove());
        }
    }

    private void CleanUpEntries(Action<IServerInfoBarEntry> action)
    {
        foreach (var (entry, _) in _entries)
        {
            try
            {
                action(entry);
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
