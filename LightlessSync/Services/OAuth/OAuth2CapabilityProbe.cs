using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.ServerConfiguration;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.Services.OAuth;

// Probes a server for supported OAuth providers; caches the result.
public sealed class OAuth2CapabilityProbe
{
    private readonly ILogger<OAuth2CapabilityProbe> _logger;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly TimeProvider _clock;
    private readonly Lock _probeLock = new();

    private sealed record CachedProbe(OAuth2CapabilityInfo Info, long CachedAt);

    private readonly ConcurrentDictionary<ServerStorage, CachedProbe> _cache = new();
    private readonly ConcurrentDictionary<ServerStorage, Task<OAuth2CapabilityInfo>> _inFlight = new();
    private static readonly TimeSpan UnknownReprobeAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan UnsupportedReprobeAfter = TimeSpan.FromMinutes(5);

    public event Action<ServerStorage>? Changed;

    public OAuth2CapabilityProbe(
        ILogger<OAuth2CapabilityProbe> logger,
        ServerConfigurationManager serverConfigurationManager,
        TimeProvider? clock = null)
    {
        _logger = logger;
        _serverConfigurationManager = serverConfigurationManager;
        _clock = clock ?? TimeProvider.System;
    }

    public OAuth2CapabilityInfo? Get(ServerStorage server)
        => _cache.GetValueOrDefault(server)?.Info;

    public bool IsFetching(ServerStorage server)
        => _inFlight.ContainsKey(server);

    public void Ensure(ServerStorage server)
    {
        if (_inFlight.ContainsKey(server)) return;
        if (GetFreshCachedInfo(server, retryUnknown: false) is not null) return;

        _ = GetOrStartProbe(server);
    }

    // Same as Ensure, but forces it to check now, instead of waiting the unknown-reprobe-window
    public async Task<OAuth2CapabilityInfo> EnsureAndAwaitAsync(ServerStorage server, CancellationToken ct)
    {
        if (_inFlight.TryGetValue(server, out var existing))
        {
            return await existing.WaitAsync(ct).ConfigureAwait(false);
        }

        if (GetFreshCachedInfo(server, retryUnknown: true) is { } cached)
        {
            return cached;
        }

        var task = GetOrStartProbe(server);
        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    private OAuth2CapabilityInfo? GetFreshCachedInfo(ServerStorage server, bool retryUnknown)
    {
        if (!_cache.TryGetValue(server, out var cached)) return null;
        if (cached.Info.Discord.IsSupported && cached.Info.XIVAuth.IsSupported) return cached.Info;
        if (retryUnknown && cached.Info.AnyUnknown) return null;

        var retryAfter = cached.Info.AnyUnknown ? UnknownReprobeAfter : UnsupportedReprobeAfter;
        return _clock.GetElapsedTime(cached.CachedAt) < retryAfter ? cached.Info : null;
    }

    public void Invalidate(ServerStorage server)
    {
        lock (_probeLock)
        {
            _cache.TryRemove(server, out _);
            _inFlight.TryRemove(server, out _);
        }

        Ensure(server);
    }

    public void OnUnlink(ServerStorage server)
    {
        lock (_probeLock)
        {
            _cache.TryRemove(server, out _);
            _inFlight.TryRemove(server, out _);
        }
    }

    private Task<OAuth2CapabilityInfo> GetOrStartProbe(ServerStorage server)
    {
        lock (_probeLock)
        {
            if (_inFlight.TryGetValue(server, out var existing))
            {
                return existing;
            }

            var task = FetchAsync(server);
            _inFlight[server] = task;
            _ = task.ContinueWith(completed => OnProbeCompleted(server, task, completed), TaskScheduler.Default);
            return task;
        }
    }

    private void OnProbeCompleted(ServerStorage server, Task<OAuth2CapabilityInfo> thisTask, Task<OAuth2CapabilityInfo> completed)
    {
        lock (_probeLock)
        {
            if (!_inFlight.TryGetValue(server, out var current) || !ReferenceEquals(current, thisTask))
            {
                return;
            }

            var now = DateTime.UtcNow;
            var info = completed.IsCompletedSuccessfully
                ? completed.Result
                : new OAuth2CapabilityInfo(
                    ProviderCapability.OfUnknown(now),
                    ProviderCapability.OfUnknown(now));
            _cache[server] = new CachedProbe(info, _clock.GetTimestamp());
            _inFlight.TryRemove(server, out _);
        }

        Changed?.Invoke(server);
    }

    private async Task<OAuth2CapabilityInfo> FetchAsync(ServerStorage server)
    {
        var now = DateTime.UtcNow;
        try
        {
            var discordTask = _serverConfigurationManager.CheckDiscordOAuth(server.ServerUri);
            var xivAuthTask = _serverConfigurationManager.CheckXIVAuthOAuth(server.ServerUri);
            await Task.WhenAll(discordTask, xivAuthTask).ConfigureAwait(false);
            return new OAuth2CapabilityInfo(discordTask.Result, xivAuthTask.Result);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OAuth2 capability fetch failed for {server}", server.ServerName);
            return new OAuth2CapabilityInfo(
                ProviderCapability.OfUnknown(now),
                ProviderCapability.OfUnknown(now));
        }
    }
}
