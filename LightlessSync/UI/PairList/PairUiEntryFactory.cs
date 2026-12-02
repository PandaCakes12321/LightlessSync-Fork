using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Intoner;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.Models;
using LightlessSync.UI.Services;
using Microsoft.Extensions.Logging;

namespace LightlessSync.UI.PairList;

public sealed class PairUiEntryFactory
{
    private readonly ILogger<PairUiEntryFactory> _logger;
    private readonly LocationShareService _locationShareService;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly PlayerPerformanceService _playerPerformanceService;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly IntonerLayoutUiService _intonerLayouts;
    private readonly PairUiService _pairUiService;
    private readonly Dictionary<string, PairUiPerformance> _performance = new(StringComparer.Ordinal);
    private int _performanceVersion = -1;

    internal PairUiEntryFactory(
        ILogger<PairUiEntryFactory> logger,
        LocationShareService locationShareService,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        PlayerPerformanceService playerPerformanceService,
        ServerConfigurationManager serverConfigurationManager,
        IntonerLayoutUiService intonerLayouts,
        PairUiService pairUiService)
    {
        _logger = logger;
        _locationShareService = locationShareService;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _playerPerformanceService = playerPerformanceService;
        _serverConfigurationManager = serverConfigurationManager;
        _intonerLayouts = intonerLayouts;
        _pairUiService = pairUiService;
    }

    internal PairUiPerformance GetPerformance(PairUiEntry entry)
    {
        int version = _pairUiService.MetricsVersion;
        if (_performanceVersion != version)
        {
            _performance.Clear();
            _performanceVersion = version;
        }

        string uid = entry.Ident.UserId;
        if (_performance.TryGetValue(uid, out PairUiPerformance? cached))
            return cached;

        PairDisplayRuntimeState runtime = entry.DisplayEntry.Pair.GetDisplayRuntimeState(
            includePerformanceMetrics: true, includeSoundActivity: false);
        PlayerPerformanceConfig config = _playerPerformanceConfigService.Current;
        PairUiThresholdWarning? warning = config.ShowPerformanceIndicator
            ? CreateThresholdWarning(uid, entry.AliasOrUid, entry.SelfPermissions.IsSticky(), runtime, config) : null;
        PairUiPerformance performance = new(runtime, warning);
        _performance[uid] = performance;
        return performance;
    }

    internal IReadOnlyList<PairUiEntry> GetEntries(
        PairCollectionView snapshot,
        PairUiEntryBuildOptions options,
        Func<Pair, bool>? include = null)
    {
        try
        {
            return BuildEntries(snapshot, options, include);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to build pair display entries.");
            return Array.Empty<PairUiEntry>();
        }
    }

    internal IReadOnlyList<PairUiEntry> BuildEntries(
        PairCollectionView snapshot,
        PairUiEntryBuildOptions options,
        Func<Pair, bool>? include)
        => BuildEntriesCore(snapshot, options, include);

    internal IReadOnlyList<PairUiEntry> BuildCachedEntries(
        PairCollectionView snapshot, PairUiEntryBuildOptions options, PairUiEntryCache cache)
    {
        IReadOnlyDictionary<string, string>? notes = options.IncludePairContext
            ? _serverConfigurationManager.GetCurrentUidNotes() : null;
        cache.BeginRefresh(snapshot.PairsByUid.Count, options, notes);
        if (cache.NeedsFullRefresh(snapshot.PairsByUid))
        {
            List<PairUiEntry> rebuilt = BuildEntriesCore(snapshot, options, include: null);
            cache.CompleteRefresh(rebuilt);
            return rebuilt;
        }

        List<PairUiEntry> entries = new(snapshot.PairsByUid.Count);
        int index = 0;
        foreach (var pair in snapshot.PairsByUid.Values)
        {
            var groups = options.IncludePairContext && snapshot.PairsWithGroups.TryGetValue(pair, out var value)
                ? value : Array.Empty<GroupFullInfoDto>();
            if (!cache.TryGet(index, pair, groups, out PairUiEntry entry))
            {
                entry = BuildUiEntry(pair, groups, notes, options);
            }
            entries.Add(entry);
            index++;
        }
        cache.CompleteRefresh(entries);
        return entries;
    }

    private List<PairUiEntry> BuildEntriesCore(
        PairCollectionView snapshot, PairUiEntryBuildOptions options, Func<Pair, bool>? include)
    {
        IReadOnlyDictionary<string, string>? notes = options.IncludePairContext
            ? _serverConfigurationManager.GetCurrentUidNotes() : null;
        var entries = include is null ? new List<PairUiEntry>(snapshot.PairsByUid.Count) : [];
        foreach (var pair in snapshot.PairsByUid.Values)
        {
            if (include is not null && !include(pair))
                continue;
            var groups = options.IncludePairContext && snapshot.PairsWithGroups.TryGetValue(pair, out var value)
                ? value : Array.Empty<GroupFullInfoDto>();
            entries.Add(BuildUiEntry(pair, groups, notes, options));
        }
        return entries;
    }

    private PairUiEntry BuildUiEntry(
        Pair pair,
        IReadOnlyList<GroupFullInfoDto> groups,
        IReadOnlyDictionary<string, string>? notes,
        PairUiEntryBuildOptions options)
    {
        var entry = new PairDisplayEntry(pair, groups);
        var userPair = pair.UserPair;
        var userData = pair.UserData;
        var uid = userData.UID;
        var runtimeState = pair.GetDisplayRuntimeState(includePerformanceMetrics: false, options.IncludeSoundActivity);
        var location = options.IncludePairContext
            ? PairUiLocation.From(_locationShareService.GetSnapshot(uid))
            : null;

        var alias = userData.AliasOrUID;
        if (string.IsNullOrWhiteSpace(alias))
        {
            alias = uid;
        }

        var displayName = !string.IsNullOrWhiteSpace(runtimeState.PlayerName)
            ? runtimeState.PlayerName
            : alias;

        var note = notes is not null
            && notes.TryGetValue(uid, out var configuredNote)
            && !string.IsNullOrEmpty(configuredNote)
            ? configuredNote
            : string.Empty;
        var ownPermissions = userPair.OwnPermissions;
        var otherPermissions = userPair.OtherPermissions;
        var ownPaused = ownPermissions.IsPaused();
        var otherPaused = otherPermissions.IsPaused();
        var maskAsOffline = otherPaused && !ownPaused;
        var isPaused = ownPaused;
        var isOnline = pair.IsOnline && !maskAsOffline;
        var isVisible = runtimeState.IsVisible && !maskAsOffline;

        return new PairUiEntry(
            entry,
            alias,
            displayName,
            note,
            isVisible,
            isOnline,
            pair.IsDirectlyPaired,
            pair.IsTemporaryOnly,
            pair.IsOneSidedPair,
            pair.HasAnyConnection(),
            isPaused,
            ownPermissions,
            otherPermissions,
            userPair.IndividualPairStatus,
            runtimeState.RecentSoundActivity is { } soundActivity
                ? PairUiSoundActivity.From(soundActivity, uid, alias)
                : null,
            location,
            _intonerLayouts.GetPair(uid));
    }

    private PairUiThresholdWarning? CreateThresholdWarning(
        string uid,
        string aliasOrUid,
        bool hasPreferredPermissions,
        PairDisplayRuntimeState runtimeState,
        PlayerPerformanceConfig config)
    {
        var heightDetails = _playerPerformanceService.TryGetHeightThresholdWarning(uid, out var details)
            ? details
            : null;

        return PairUiThresholdWarning.Create(
            uid,
            aliasOrUid,
            hasPreferredPermissions,
            runtimeState.Vram.VramThresholdBytes,
            runtimeState.Triangles?.Active ?? -1,
            heightDetails,
            config);
    }
}

internal readonly record struct PairUiEntryBuildOptions(
    bool IncludeSoundActivity,
    bool IncludePairContext = true);

internal sealed record PairUiPerformance(PairDisplayRuntimeState State, PairUiThresholdWarning? Warning);
