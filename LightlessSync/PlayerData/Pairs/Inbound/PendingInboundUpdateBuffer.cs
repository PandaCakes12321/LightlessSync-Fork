using LightlessSync.API.Data;
using LightlessSync.PlayerData.Integrations;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> buffers inbound pair updates until the pair exists locally </summary>
internal sealed class PendingInboundUpdateBuffer : IDisposable
{
    private readonly ILogger _logger;
    private readonly CharacterSyncAlgebra _syncAlgebra;
    private readonly InboundDesiredStateReducer _reducer;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private Dictionary<string, Entry>? _entries;
    private ITimer? _pruneTimer;
    private bool _disposed;

    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PruneCheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FirstPruneDelay = DefaultTtl + TimeSpan.FromMilliseconds(1);

    private readonly record struct Entry(UserData User, InboundDesiredState State, DateTimeOffset ExpiresAt);

    public PendingInboundUpdateBuffer(ILogger logger, CharacterSyncAlgebra syncAlgebra, TimeProvider? time = null)
    {
        _logger = logger;
        _syncAlgebra = syncAlgebra;
        _reducer = new InboundDesiredStateReducer(syncAlgebra);
        _time = time ?? TimeProvider.System;
    }

    public void Buffer(PairReceivedUpdate update)
    {
        string uid = update.User.UID;
        if (string.IsNullOrWhiteSpace(uid) || (!update.IsFull && update.Patch.IsEmpty))
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            DateTimeOffset now = _time.GetUtcNow();
            if (_entries is null)
            {
                using AsyncFlowControl flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
                _pruneTimer = _time.CreateTimer(static state => ((PendingInboundUpdateBuffer)state!).PruneExpired(), this,
                    FirstPruneDelay, PruneCheckInterval);
                _entries = new(StringComparer.Ordinal);
            }

            InboundDesiredState previous = _entries.TryGetValue(uid, out var entry) && entry.ExpiresAt >= now
                ? entry.State
                : _reducer.Clear();
            InboundDesiredTransition transition = update.IsFull
                ? _reducer.Replace(previous, update.Baseline!)
                : _reducer.Patch(previous, update.Patch);
            _entries[uid] = new(update.User, transition.State, now + DefaultTtl);

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Buffered inbound {type} for unknown pair {uid}", update.IsFull ? "full state" : "patch",
                    uid);
            }
        }
    }

    public bool TryDrain(string uid, out PairReceivedUpdate update)
    {
        update = default;
        if (string.IsNullOrWhiteSpace(uid))
            return false;

        lock (_lock)
        {
            if (_entries is not { } entries || !entries.Remove(uid, out var entry))
                return false;
            if (entries.Count == 0)
                ClearLocked();
            if (entry.ExpiresAt < _time.GetUtcNow() || (!entry.State.HasBaseline && entry.State.PendingBeforeBaseline.IsEmpty))
                return false;

            update = entry.State.HasBaseline
                ? PairReceivedUpdate.Replace(entry.User, _syncAlgebra.ApplyPatch(CharacterSyncAlgebra.Empty, entry.State.Authority).Snapshot)
                : PairReceivedUpdate.ApplyPatch(entry.User, entry.State.PendingBeforeBaseline);
            return true;
        }
    }

    public void Clear()
    {
        lock (_lock)
            ClearLocked();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            ClearLocked();
        }
    }

    private void PruneExpired()
    {
        lock (_lock)
        {
            if (_entries is not { } entries)
                return;

            DateTimeOffset now = _time.GetUtcNow();
            foreach (var (uid, entry) in entries)
                if (entry.ExpiresAt < now)
                    entries.Remove(uid);
            if (entries.Count == 0)
                ClearLocked();
        }
    }

    private void ClearLocked()
    {
        _entries = null;
        _pruneTimer?.Dispose();
        _pruneTimer = null;
    }
}
