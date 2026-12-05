using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Plugin;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Events;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI;
using LightlessSync.UI.Components;
using LightlessSync.UI.Services;
using LightlessSync.UI.Style;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Routing;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Numerics;

namespace LightlessSync.UI.Settings;

public sealed class SettingsContext
{
    private const float SearchHighlightDurationSeconds = 0.72f;
    private const float SearchHighlightScrollRatio = 0.22f;

    private string? _searchHighlightTargetKey;
    private string? _searchHighlightScrollTargetKey;
    private float _searchHighlightRemainingSeconds;

    public required ILogger Logger { get; init; }
    public required LightlessMediator Mediator { get; init; }
    public required UiSharedService UiShared { get; init; }
    public required LightlessConfigService ConfigService { get; init; }
    public required UiThemeConfigService ThemeConfigService { get; init; }
    public required ApiController ApiController { get; init; }
    public required PairUiService PairUiService { get; init; }
    public required BlacklistService BlacklistService { get; init; }
    public required ServerConfigurationManager ServerConfigurationManager { get; init; }
    public required PlayerPerformanceConfigService PlayerPerformanceConfigService { get; init; }
    public required PairProcessingLimiter PairProcessingLimiter { get; init; }
    public required EventAggregator EventAggregator { get; init; }
    public required PerformanceCollectorService PerformanceCollector { get; init; }
    public required FileUploadManager FileTransferManager { get; init; }
    public required FileTransferOrchestrator FileTransferOrchestrator { get; init; }
    public required FileDownloadManager FileDownloadManager { get; init; }
    public required ShardHealthTracker ShardHealthTracker { get; init; }
    public required DownloadSessionStats DownloadSessionStats { get; init; }
    public required FileCacheManager FileCacheManager { get; init; }
    public required FileCompactor FileCompactor { get; init; }
    public required BtrfsCompressionManager BtrfsCompressionManager { get; init; }
    public required IpcManager IpcManager { get; init; }
    public required IDalamudPluginInterface PluginInterface { get; init; }
    public required CacheMonitor CacheMonitor { get; init; }
    public required DalamudUtilService DalamudUtilService { get; init; }
    public required EstateBroadcastCoordinator EstateBroadcastCoordinator { get; init; }
    public required LightFinderSyncshellService LightFinderSyncshellService { get; init; }
    public required HttpClient HttpClient { get; init; }
    public required GatewayRouteService GatewayRoutes { get; init; }
    public required ActorObjectService ActorObjectService { get; init; }
    public required OptimizationSettingsPanel OptimizationSettingsPanel { get; init; }
    internal ConcurrentDictionary<string, DownloadUiTrackedEntry> CurrentDownloads { get; init; } = null!;
    public required ILocalCharacterDataSnapshotProvider CharacterDataSnapshotProvider { get; init; } // For Debug
    public required XivDataAnalyzer XivDataAnalyzer { get; init; } // For Debug

    public void RequestSearchHighlight(string targetKey)
    {
        if (string.IsNullOrEmpty(targetKey))
        {
            return;
        }

        _searchHighlightTargetKey = targetKey;
        _searchHighlightScrollTargetKey = targetKey;
        _searchHighlightRemainingSeconds = SearchHighlightDurationSeconds;
    }

    public void ClearSearchHighlight()
    {
        _searchHighlightTargetKey = null;
        _searchHighlightScrollTargetKey = null;
        _searchHighlightRemainingSeconds = 0f;
    }

    public void AdvanceSearchHighlight(float deltaTime)
    {
        if (_searchHighlightRemainingSeconds <= 0f)
        {
            return;
        }

        _searchHighlightRemainingSeconds = MathF.Max(0f, _searchHighlightRemainingSeconds - MathF.Max(0f, deltaTime));
        if (_searchHighlightRemainingSeconds <= 0f)
        {
            _searchHighlightTargetKey = null;
            _searchHighlightScrollTargetKey = null;
        }
    }

    public void DrawSearchHighlightHeader(string targetKey, string text, Vector4 accentColor)
    {
        UiShared.UnderlinedBigText(text, accentColor);
        RegisterSearchHighlightOnLastItem(targetKey, accentColor, spanFullWidth: true);
    }

    public void RegisterSearchHighlightOnLastItem(string targetKey, Vector4 accentColor, bool spanFullWidth = false)
    {
        RegisterSearchHighlight(targetKey, accentColor, ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), spanFullWidth);
    }

    public void RegisterSearchHighlight(string targetKey, Vector4 accentColor, Vector2 rectMin, Vector2 rectMax, bool spanFullWidth = false)
    {
        if (!IsSearchHighlightTarget(targetKey))
        {
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var padding = new Vector2(9f, 5f) * scale;
        var highlightMin = rectMin - padding;
        var highlightMax = rectMax + padding;

        if (highlightMax.X <= highlightMin.X || highlightMax.Y <= highlightMin.Y)
        {
            return;
        }

        ScrollSearchHighlightTargetIntoView(targetKey, highlightMin, highlightMax);
        if (!IsSearchHighlightRectVisible(highlightMin, highlightMax))
        {
            return;
        }

        var highlightColor = accentColor with { W = 1f };
        Selune.RegisterHighlight(
            highlightMin,
            highlightMax,
            modeOverride: SeluneHighlightMode.Both,
            exactSize: true,
            clipToElement: true,
            roundingOverride: 6f,
            spanFullWidth: spanFullWidth,
            highlightColorOverride: highlightColor,
            highlightAlphaOverride: 1.05f);

        Selune.RegisterHighlight(
            highlightMin,
            highlightMax,
            modeOverride: SeluneHighlightMode.Both,
            borderOnly: true,
            borderThicknessOverride: 1.6f,
            exactSize: true,
            clipToElement: true,
            roundingOverride: 6f,
            spanFullWidth: spanFullWidth,
            highlightColorOverride: highlightColor,
            highlightAlphaOverride: 1.35f);
    }

    private void ScrollSearchHighlightTargetIntoView(string targetKey, Vector2 rectMin, Vector2 rectMax)
    {
        if (!string.Equals(_searchHighlightScrollTargetKey, targetKey, StringComparison.Ordinal))
        {
            return;
        }

        _searchHighlightScrollTargetKey = null;

        var scale = ImGuiHelpers.GlobalScale;
        var windowPos = ImGui.GetWindowPos();
        var windowSize = ImGui.GetWindowSize();
        var edgePadding = 18f * scale;
        var visibleMinY = windowPos.Y + edgePadding;
        var visibleMaxY = windowPos.Y + windowSize.Y - edgePadding;
        if (rectMin.Y >= visibleMinY && rectMax.Y <= visibleMaxY)
        {
            return;
        }

        var targetLocalY = rectMin.Y - windowPos.Y + ImGui.GetScrollY();
        var targetScrollY = MathF.Max(0f, targetLocalY - (windowSize.Y * SearchHighlightScrollRatio));
        ImGui.SetScrollY(targetScrollY);
        _searchHighlightRemainingSeconds = SearchHighlightDurationSeconds;
    }

    private static bool IsSearchHighlightRectVisible(Vector2 rectMin, Vector2 rectMax)
    {
        var clipMin = ImGui.GetWindowDrawList().GetClipRectMin();
        var clipMax = ImGui.GetWindowDrawList().GetClipRectMax();
        return rectMax.X >= clipMin.X
               && rectMin.X <= clipMax.X
               && rectMax.Y >= clipMin.Y
               && rectMin.Y <= clipMax.Y;
    }

    internal bool IsSearchHighlightTarget(string targetKey)
        => _searchHighlightRemainingSeconds > 0f
           && string.Equals(_searchHighlightTargetKey, targetKey, StringComparison.Ordinal);
}
