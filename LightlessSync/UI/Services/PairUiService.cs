using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Optimization;
using Microsoft.Extensions.Logging;
using System.Collections.ObjectModel;

namespace LightlessSync.UI.Services;

public sealed class PairUiService : DisposableMediatorSubscriberBase, IHighPriorityMediatorSubscriber
{
    private readonly PairManager _pairManager;
    private readonly Lock _snapshotLock = new();
    private PairCollectionView _snapshot = PairCollectionView.Empty;
    private int _snapshotVersion;
    private int _builtSnapshotVersion = -1;
    private int _pairStateVersion;
    private int _metricsVersion;
    private int _builtTotalsVersion = -1;
    private PairPerformanceTotals? _totals;
    private IReadOnlySet<string> _visiblePairHashes = new ReadOnlySet<string>(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    private int _builtVisiblePairVersion = -1;

    public PairUiService(ILogger<PairUiService> logger, PairManager pairManager, LightlessMediator mediator)
        : base(logger, mediator)
    {
        _pairManager = pairManager;
        Mediator.Subscribe<RefreshUiMessage>(this, message => InvalidateSnapshot(
            pairStateChanged: true, collectionChanged: message.PairUid is null));
        Mediator.Subscribe<PairDataChangedMessage>(this, _ => InvalidateSnapshot(pairStateChanged: true));
        Mediator.Subscribe<VisibilityChange>(this, _ => InvalidateSnapshot(
            pairStateChanged: true, collectionChanged: false));
        Mediator.Subscribe<PairPerformanceMetricsChangedMessage>(this, _ => Interlocked.Increment(ref _metricsVersion));
    }

    internal int PairStateVersion => Volatile.Read(ref _pairStateVersion);
    internal int MetricsVersion => Volatile.Read(ref _metricsVersion);

    internal IReadOnlySet<string> GetVisiblePairHashes()
    {
        lock (_snapshotLock)
        {
            int version = PairStateVersion;
            if (_builtVisiblePairVersion == version)
                return _visiblePairHashes;

            HashSet<string> hashes = new(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in _pairManager.EnumeratePairs())
            {
                string ident = pair.Ident;
                if (pair.IsVisible && !string.IsNullOrEmpty(ident))
                    hashes.Add(ident);
            }

            _visiblePairHashes = new ReadOnlySet<string>(hashes);
            _builtVisiblePairVersion = version;
            return _visiblePairHashes;
        }
    }

    internal PairPerformanceTotals GetPerformanceTotals()
    {
        int version = MetricsVersion;
        if (_totals != null && _builtTotalsVersion == version)
            return _totals;

        lock (_snapshotLock)
        {
            version = MetricsVersion;
            if (_totals != null && _builtTotalsVersion == version)
                return _totals;

            _totals = PairPerformanceTotals.FromStates(GetSnapshot().PairsByUid.Values
                .Select(static pair => pair.GetDisplayRuntimeState(PairDisplayDetails.Performance)));
            _builtTotalsVersion = version;
            return _totals;
        }
    }

    public PairCollectionView GetSnapshot()
    {
        var snapshotVersion = Volatile.Read(ref _snapshotVersion);
        if (_builtSnapshotVersion == snapshotVersion)
        {
            return _snapshot;
        }

        using var refreshProfile = LightlessProfiler.Measure(ProfileZone.PairUiSnapshotRefresh);
        lock (_snapshotLock)
        {
            snapshotVersion = Volatile.Read(ref _snapshotVersion);
            if (_builtSnapshotVersion == snapshotVersion)
            {
                return _snapshot;
            }

            using var buildProfile = LightlessProfiler.Measure(ProfileZone.PairUiSnapshotBuild);
            _snapshot = _pairManager.GetCollectionView();
            _builtSnapshotVersion = snapshotVersion;
            return _snapshot;
        }
    }

    public Pair? GetLastAddedPair()
        => _pairManager.GetLastAddedUser();

    public void ClearLastAddedPair()
        => _pairManager.ClearLastAddedUser();

    private void InvalidateSnapshot(bool pairStateChanged = false, bool collectionChanged = true)
    {
        if (collectionChanged)
            Interlocked.Increment(ref _snapshotVersion);
        Interlocked.Increment(ref _metricsVersion);
        if (pairStateChanged)
        {
            Interlocked.Increment(ref _pairStateVersion);
        }
    }
}
