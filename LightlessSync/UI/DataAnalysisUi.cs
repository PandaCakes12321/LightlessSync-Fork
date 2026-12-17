using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.UI.Models;
using LightlessSync.UI.Optimization;
using LightlessSync.UI.Services;
using LightlessSync.UI.Tooltips;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using OtterTex;
using Penumbra.Api.Enums;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using ImageSharpImage = SixLabors.ImageSharp.Image;

namespace LightlessSync.UI;

public class DataAnalysisUi : WindowMediatorSubscriberBase
{
    private const float MinTextureFilterPaneWidth = 305f;
    private const float MaxTextureFilterPaneWidth = 405f;
    private const float MinTextureDetailPaneWidth = 480f;
    private const float MaxTextureDetailPaneWidth = 720f;
    private const float TextureFilterSplitterWidth = 8f;
    private const float TextureDetailSplitterWidth = 12f;
    private const float TextureDetailSplitterCollapsedWidth = 18f;
    private const float MinTextureTableWidth = 1100f;
    private const float SelectedFilePanelLogicalHeight = 90f;
    private const float TextureHoverPreviewDelaySeconds = 1.75f;
    private const float TextureHoverPreviewSize = 350f;
    private const float MinModelDetailPaneWidth = 520f;
    private const float MaxModelDetailPaneWidth = 860f;
    private static readonly Vector4 SelectedTextureRowTextColor = new(0f, 0f, 0f, 1f);

    private readonly CharacterAnalyzer _characterAnalyzer;
    private readonly ValueProgress<TextureConversionProgress> _conversionProgress = new();
    private readonly TextureIconService _ffxivCategoryIconService;
    private readonly IpcManager _ipcManager;
    private readonly UiSharedService _uiSharedService;
    private readonly LightlessConfigService _configService;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfig;
    private readonly TransientResourceManager _transientResourceManager;
    private readonly TransientConfigService _transientConfigService;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly TextureCompressionService _textureCompressionService;
    private readonly TextureMetadataHelper _textureMetadataHelper;
    private readonly TextureProcessingQueue _processingQueue;
    private readonly RuntimeScopeWorkTracker _shutdownWorkTracker = new();
    private readonly SemaphoreSlim _previewWorker = new(1, 1);

    private readonly Dictionary<string, TextureCompressionTarget> _textureSelections = new(CachePathUtils.LocalPathComparer);
    private readonly HashSet<string> _markedTexturePaths = new(CachePathUtils.LocalPathComparer);
    private readonly HashSet<string> _selectedModelKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Hash, TexturePreviewState State)> _texturePreviews = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TextureDownscaleService.TexHeaderInfo?> _textureResolutionCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _storedPathsToRemove = [];
    private List<TextureCompressionReviewItem> _textureCompressionReviewItems = [];
    private TextureCompressionReviewSummary _textureCompressionReviewSummary = TextureCompressionReviewSummary.Empty;
    private readonly Dictionary<string, string> _filePathResolve = [];

    private CharacterAnalysisView _analysis = CharacterAnalysisView.Empty;
    private Task<CharacterAnalysisView>? _analysisViewTask;
    private CancellationTokenSource _conversionCancellationTokenSource = new();
    private CancellationTokenSource _modelDecimationCts = new();
    private CancellationTokenSource _transientRecordCts = new();

    private Task? _conversionTask;
    private Task? _modelDecimationTask;

    private float _textureFilterPaneWidth = 320f;
    private float _textureDetailPaneWidth = 360f;
    private float _texturePreviewSize = 360f;
    private float _modelDetailPaneWidth = 720f;

    private string _selectedFileTypeTab = string.Empty;
    private string _selectedFileKey = string.Empty;
    private string _textureSearch = string.Empty;
    private string _modelSearch = string.Empty;
    private string _textureSlotFilter = "All";
    private string _selectedTextureKey = string.Empty;
    private string _selectedStoredCharacter = string.Empty;
    private string _selectedJobEntry = string.Empty;
    private string _filterGamePath = string.Empty;
    private string _filterFilePath = string.Empty;
    private TextureRow? _hoveredTextureRow;
    private TextureRow? _textureHover;

    private int _conversionTotalJobs;
    private int _modelDecimationCurrentProgress = 0;
    private int _modelDecimationTotalJobs = 0;

    private int _analysisRefreshRequested;
    private int _textureSelectionClearPending;
    private int _modelSelectionClearPending;
    private bool _modalOpen = false;
    private bool _showModal = false;
    private bool _showTextureCompressionReview = false;
    private bool _textureCompressionReviewOpen = false;
    private bool _textureRowsDirty = true;
    private bool _textureDetailCollapsed = false;
    private bool _conversionFailed;
    private bool _modelDecimationFailed;
    private bool _dismissedModelBatchWarning;
    private bool _showModelBatchResultSummary;
    private bool _modelBatchWarningNeverShowPending;
    private bool _modelBatchWarningPendingInitialized;
    private string _modelDecimationCurrentHash = string.Empty;
    private double _textureHoverStartTime = 0;
#if DEBUG
    private bool _debugCompressionModalOpen = false;
    private TextureConversionProgress? _debugConversionProgress;
#endif
    private bool _showAlreadyAddedTransients = false;
    private bool _acknowledgeReview = false;

    private TextureAnalysis _textureAnalysis = new([]);
    private Task<TextureAnalysis>? _textureRowsBuildTask;
    private CancellationTokenSource? _textureRowsBuildCts;

    private ObjectKind _selectedObjectTab;

    private TextureUsageCategory? _textureCategoryFilter = null;
    private TextureMapKind? _textureMapFilter = null;
    private TextureCompressionTarget? _textureTargetFilter = null;
    private TextureFormatSortMode _textureFormatSortMode = TextureFormatSortMode.None;
    private ModelBatchResultSummary? _modelBatchResultSummary;

    public DataAnalysisUi(ILogger<DataAnalysisUi> logger, LightlessMediator mediator,
        CharacterAnalyzer characterAnalyzer, IpcManager ipcManager,
        PerformanceCollectorService performanceCollectorService, TextureIconService ffxivCategoryIconService,
        UiSharedService uiSharedService,
        LightlessConfigService configService,
        PlayerPerformanceConfigService playerPerformanceConfig, TransientResourceManager transientResourceManager,
        TransientConfigService transientConfigService, ModelDecimationService modelDecimationService,
        TextureCompressionService textureCompressionService, TextureMetadataHelper textureMetadataHelper,
        TextureProcessingQueue processingQueue, ShutdownParticipants shutdownParticipants)
        : base(logger, mediator, "Lightless Character Data Analysis", performanceCollectorService)
    {
        _characterAnalyzer = characterAnalyzer;
        _ffxivCategoryIconService = ffxivCategoryIconService;
        _ipcManager = ipcManager;
        _uiSharedService = uiSharedService;
        _configService = configService;
        _playerPerformanceConfig = playerPerformanceConfig;
        _transientResourceManager = transientResourceManager;
        _transientConfigService = transientConfigService;
        _modelDecimationService = modelDecimationService;
        _textureCompressionService = textureCompressionService;
        _textureMetadataHelper = textureMetadataHelper;
        _processingQueue = processingQueue;
        Mediator.Subscribe<CharacterDataAnalyzedMessage>(this, _ => RequestAnalysisRefresh());
        WindowBuilder.For(this)
            .SetSizeConstraints(new Vector2(1240, 680), new Vector2(3840, 2160))
            .Apply();

        shutdownParticipants.Register(ShutdownAsync);
    }

    private readonly record struct ModelBatchEntrySnapshot(string Label, long Triangles, long Size);

    private enum ModelBatchResultState
    {
        Reduced,
        Unchanged,
        Failed,
    }

    private sealed class ModelBatchResultEntry
    {
        public required string Label { get; init; }
        public required ModelBatchResultState State { get; init; }
        public long TrianglesBefore { get; init; }
        public long TrianglesAfter { get; init; }
        public long SizeBefore { get; init; }
        public long SizeAfter { get; init; }
    }

    private sealed class ModelBatchResultSummary
    {
        public int RequestedCount { get; init; }
        public int ProcessedCount { get; init; }
        public int ReducedCount { get; init; }
        public int UnchangedCount { get; init; }
        public int FailedCount { get; init; }
        public long TrianglesBefore { get; init; }
        public long TrianglesAfter { get; init; }
        public long SizeBefore { get; init; }
        public long SizeAfter { get; init; }
        public bool BatchFailed { get; init; }
        public bool WasCancelled { get; init; }
        public IReadOnlyList<ModelBatchResultEntry> Entries { get; init; } = Array.Empty<ModelBatchResultEntry>();
    }

    protected override void DrawInternal()
    {
        _hoveredTextureRow = null;
        HandleTextureCompressionReviewModal();
        HandleConversionModal();
        DrawContentTabs();
        DrawTextureHoverTooltip();
    }

    private bool TextureConversionRunning => _conversionTask != null && !_conversionTask.IsCompleted;

    private void HandleTextureCompressionReviewModal()
    {
        if (!_showTextureCompressionReview)
        {
            return;
        }

        if (TextureConversionRunning)
        {
            CloseTextureCompressionReviewModal();
            return;
        }

        if (!_textureCompressionReviewOpen)
        {
            ImGui.OpenPopup("Review Texture Compression");
            _textureCompressionReviewOpen = true;
        }

        if (ImGui.BeginPopupModal("Review Texture Compression", UiSharedService.PopupWindowFlags))
        {
            DrawTextureCompressionReviewModalContent();
            ImGui.EndPopup();
        }
        else
        {
            _textureCompressionReviewOpen = false;
        }
    }

    private void DrawTextureCompressionReviewModalContent()
    {
        var scale = ImGuiHelpers.GlobalScale;
        if (_textureCompressionReviewItems.Count == 0)
        {
            UiSharedService.ColorText("No compressible textures are selected.", ImGuiColors.DalamudGrey);
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Close"))
            {
                CloseTextureCompressionReviewPopup();
            }

            UiSharedService.SetScaledWindowSize(520);
            return;
        }

        DrawTextureCompressionReviewSummary(_textureCompressionReviewSummary, scale);

        ImGuiHelpers.ScaledDummy(6);
        UiSharedService.TextWrapped("Only these local files will be modified. Hover a texture for the full local and game paths.");
        ImGuiHelpers.ScaledDummy(4);

        var tableHeight = GetTextureCompressionReviewTableHeight(_textureCompressionReviewItems.Count, scale);
        using (var child = ImRaii.Child("textureCompressionReviewList", new Vector2(-1f, tableHeight), true))
        {
            if (child)
            {
                DrawTextureCompressionReviewTable();
            }
        }

        ImGuiHelpers.ScaledDummy(8);
        using (ImRaii.Disabled(TextureConversionRunning))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.CompressArrowsAlt, "Start compression", 190f * scale))
            {
                var requests = BuildTextureCompressionRequests(_textureCompressionReviewItems);
                CloseTextureCompressionReviewPopup();
                StartTextureConversion(requests);
            }
        }

        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Cancel", 120f * scale))
        {
            CloseTextureCompressionReviewPopup();
        }

        UiSharedService.SetScaledWindowSize(860, 430);
    }

    private void DrawTextureCompressionReviewSummary(TextureCompressionReviewSummary summary, float scale)
    {
        var accent = UIColors.Get("LightlessPurple");
        var accentBg = new Vector4(accent.X, accent.Y, accent.Z, 0.16f);
        var accentBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.38f);
        var targetLabel = summary.Target.TooltipText == null ? "Target format" : "Target formats";

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, MathF.Max(1f, ImGui.GetStyle().ChildBorderSize)))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12f * scale, 6f * scale)))
        using (ImRaii.PushColor(ImGuiCol.ChildBg, UiSharedService.Color(accentBg)))
        using (ImRaii.PushColor(ImGuiCol.Border, UiSharedService.Color(accentBorder)))
        using (var summaryChild = ImRaii.Child("textureCompressionReviewSummary", new Vector2(-1f, 70f * scale), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (summaryChild)
            {
                if (ImGui.BeginTable("textureCompressionReviewSummaryTable", 3, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.PadOuterX))
                {
                    ImGui.TableNextRow();
                    DrawTextureCompressionReviewSummaryCell(FontAwesomeIcon.FileSignature, accent, $"{summary.FileCount:N0}", "Files to change", scale);
                    DrawTextureCompressionReviewSummaryCell(FontAwesomeIcon.FileArchive, ImGuiColors.DalamudGrey, UiSharedService.ByteToString(summary.OriginalSize), "Selected size", scale);
                    DrawTextureCompressionReviewSummaryCell(FontAwesomeIcon.CompressArrowsAlt, UIColors.Get("LightlessYellow2"), summary.Target.DisplayText, targetLabel, scale, summary.Target.TooltipText);
                    ImGui.EndTable();
                }
            }
        }
    }

    private static float GetTextureCompressionReviewTableHeight(int rowCount, float scale)
    {
        var visibleRows = Math.Clamp(rowCount, 1, 8);
        var tableHeight = MathF.Min(
            ImGui.GetTextLineHeightWithSpacing() * (visibleRows + 2.2f) + 12f * scale,
            320f * scale);

        return MathF.Min(tableHeight, MathF.Max(150f * scale, ImGui.GetContentRegionAvail().Y - 86f * scale));
    }

    private void DrawTextureCompressionReviewSummaryCell(FontAwesomeIcon icon, Vector4 color, string value, string label, float scale, string? tooltipText = null)
    {
        ImGui.TableNextColumn();
        _uiSharedService.IconText(icon, color);
        ImGui.SameLine(0f, 6f * scale);
        using (ImRaii.Group())
        {
            using (ImRaii.PushColor(ImGuiCol.Text, color))
            {
                ImGui.TextUnformatted(value);
            }

            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            {
                ImGui.TextUnformatted(label);
            }
        }

        if (!string.IsNullOrEmpty(tooltipText) && ImGui.IsItemHovered())
        {
            UiSharedService.DrawLightlessTooltipText(tooltipText);
        }
    }

    private static TextureCompressionReviewSummary BuildTextureCompressionReviewSummary(IReadOnlyList<TextureCompressionReviewItem> items)
    {
        long originalSize = 0;
        Dictionary<TextureCompressionTarget, int> targetCounts = [];
        foreach (var item in items)
        {
            originalSize += item.OriginalSize;
            targetCounts[item.Target] = targetCounts.TryGetValue(item.Target, out var count) ? count + 1 : 1;
        }

        return new TextureCompressionReviewSummary(items.Count, originalSize, BuildTextureCompressionReviewTargetSummary(targetCounts));
    }

    private static TextureCompressionReviewTargetSummary BuildTextureCompressionReviewTargetSummary(IReadOnlyDictionary<TextureCompressionTarget, int> targetCounts)
    {
        if (targetCounts.Count == 0)
        {
            return TextureCompressionReviewTargetSummary.Empty;
        }

        if (targetCounts.Count == 1)
        {
            return new TextureCompressionReviewTargetSummary(targetCounts.Keys.First().ToString(), null);
        }

        var targets = targetCounts
            .OrderBy(static pair => pair.Key)
            .Select(static pair => $"{pair.Key} x{pair.Value:N0}")
            .ToList();

        return new TextureCompressionReviewTargetSummary("Mixed", string.Join(Environment.NewLine, targets));
    }

    private void DrawTextureCompressionReviewTable()
    {
        var scale = ImGuiHelpers.GlobalScale;
        using var table = ImRaii.Table("textureCompressionReviewTable", 5,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.BordersOuter | ImGuiTableFlags.BordersInnerV,
            new Vector2(-1f, -1f));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Texture", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Target", ImGuiTableColumnFlags.WidthFixed, 80f * scale);
        ImGui.TableSetupColumn("Current", ImGuiTableColumnFlags.WidthFixed, 95f * scale);
        ImGui.TableSetupColumn("Map", ImGuiTableColumnFlags.WidthFixed, 86f * scale);
        ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthFixed, 105f * scale);
        ImGui.TableHeadersRow();

        foreach (var item in _textureCompressionReviewItems)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.DisplayName);
            AttachReviewItemPathTooltip(item);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.Target.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.Format);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.MapKind.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(UiSharedService.ByteToString(item.OriginalSize));
        }
    }

    private void AttachReviewItemPathTooltip(TextureCompressionReviewItem item)
    {
        if (!ImGui.IsItemHovered())
        {
            return;
        }

        TooltipContent content = new();
        content.Section("Will change:").Text(item.PrimaryFilePath);
        if (item.GamePaths.Count > 0)
            content.Section("Used by:").Text(string.Join(Environment.NewLine, item.GamePaths));
        TooltipRenderer.Draw(content, maximumWidth: 520f);
    }

    private void CloseTextureCompressionReviewPopup()
    {
        CloseTextureCompressionReviewModal();
        ImGui.CloseCurrentPopup();
    }

    private void CloseTextureCompressionReviewModal()
    {
        _showTextureCompressionReview = false;
        _textureCompressionReviewOpen = false;
        _textureCompressionReviewItems = [];
        _textureCompressionReviewSummary = TextureCompressionReviewSummary.Empty;
    }

    private void HandleConversionModal()
    {
        bool hasConversion = _conversionTask != null;
#if DEBUG
        bool showDebug = _debugCompressionModalOpen && !hasConversion;
#else
        const bool showDebug = false;
#endif
        if (!hasConversion && !showDebug)
        {
            return;
        }

        if (hasConversion && _conversionTask!.IsCompleted)
        {
            ResetConversionModalState();
            if (!showDebug)
            {
                return;
            }
        }

        _showModal = true;
        if (ImGui.BeginPopupModal("Texture Compression in Progress", UiSharedService.PopupWindowFlags))
        {
            DrawConversionModalContent(showDebug);
            ImGui.EndPopup();
        }
        else
        {
            _modalOpen = false;
        }

        if (_showModal && !_modalOpen)
        {
            ImGui.OpenPopup("Texture Compression in Progress");
            _modalOpen = true;
        }
    }

    private void DrawConversionModalContent(bool isDebugPreview)
    {
        var scale = ImGuiHelpers.GlobalScale;
        TextureConversionProgress? progress;
#if DEBUG
        progress = isDebugPreview ? _debugConversionProgress : _conversionProgress.Value;
#else
        progress = _conversionProgress.Value;
#endif
        var total = progress?.Total ?? Math.Max(_conversionTotalJobs, 1);
        var completed = progress != null
            ? Math.Clamp(progress.Completed + 1, 0, total)
            : 0;
        var percent = total > 0 ? Math.Clamp(completed / (float)total, 0f, 1f) : 0f;

        var job = progress?.CurrentJob;
        var inputPath = job?.InputFile ?? string.Empty;
        var targetLabel = job != null ? job.TargetType.ToString() : "Unknown";
        var currentLabel = !string.IsNullOrEmpty(inputPath)
            ? Path.GetFileName(inputPath)
            : job != null ? Path.GetFileName(job.OutputFile) : "Preparing...";
        var mapKind = !string.IsNullOrEmpty(inputPath)
            ? _textureMetadataHelper.DetermineMapKind(inputPath)
            : TextureMapKind.Unknown;

        var accent = UIColors.Get("LightlessPurple");
        var accentBg = new Vector4(accent.X, accent.Y, accent.Z, 0.18f);
        var accentBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.4f);
        var headerHeight = MathF.Max(ImGui.GetTextLineHeightWithSpacing() * 2.6f, 46f * scale);

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, MathF.Max(1f, ImGui.GetStyle().ChildBorderSize)))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12f * scale, 6f * scale)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(12f * scale, 2f * scale)))
        using (ImRaii.PushColor(ImGuiCol.ChildBg, UiSharedService.Color(accentBg)))
        using (ImRaii.PushColor(ImGuiCol.Border, UiSharedService.Color(accentBorder)))
        using (var header = ImRaii.Child("compressionHeader", new Vector2(-1f, headerHeight), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (header)
            {
                if (ImGui.BeginTable("compressionHeaderTable", 2,
                    ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.NoHostExtendX))
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    DrawCompressionTitle(accent, scale);

                    var statusText = isDebugPreview ? "Preview mode" : "Working...";
                    var statusColor = isDebugPreview ? UIColors.Get("LightlessYellow") : ImGuiColors.DalamudGrey;
                    UiSharedService.ColorText(statusText, statusColor);

                    ImGui.TableNextColumn();
                    var progressText = $"{completed}/{total}";
                    var percentText = $"{percent * 100f:0}%";
                    var summaryText = $"{progressText} ({percentText})";
                    var summaryWidth = ImGui.CalcTextSize(summaryText).X;
                    ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, ImGui.GetColumnWidth() - summaryWidth));
                    UiSharedService.ColorText(summaryText, ImGuiColors.DalamudGrey);

                    ImGui.EndTable();
                }
            }
        }

        ImGuiHelpers.ScaledDummy(6);

        using (ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, 4f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(0f, 4f * scale)))
        using (ImRaii.PushColor(ImGuiCol.FrameBg, UiSharedService.Color(new Vector4(0.15f, 0.15f, 0.18f, 1f))))
        using (ImRaii.PushColor(ImGuiCol.PlotHistogram, UiSharedService.Color(accent)))
        {
            ImGui.ProgressBar(percent, new Vector2(-1f, 0f), $"{percent * 100f:0}%");
        }

        ImGuiHelpers.ScaledDummy(6);

        var infoAccent = UIColors.Get("LightlessBlue");
        var infoBg = new Vector4(infoAccent.X, infoAccent.Y, infoAccent.Z, 0.12f);
        var infoBorder = new Vector4(infoAccent.X, infoAccent.Y, infoAccent.Z, 0.32f);
        const int detailRows = 3;
        var detailHeight = MathF.Max(ImGui.GetTextLineHeightWithSpacing() * (detailRows + 1.2f), 72f * scale);

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 5f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, MathF.Max(1f, ImGui.GetStyle().ChildBorderSize)))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10f * scale, 6f * scale)))
        using (ImRaii.PushColor(ImGuiCol.ChildBg, UiSharedService.Color(infoBg)))
        using (ImRaii.PushColor(ImGuiCol.Border, UiSharedService.Color(infoBorder)))
        using (var details = ImRaii.Child("compressionDetail", new Vector2(-1f, detailHeight), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (details)
            {
                if (ImGui.BeginTable("compressionDetailTable", 2,
                    ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.PadOuterX))
                {
                    DrawDetailRow("Current file", currentLabel, inputPath);
                    DrawDetailRow("Target format", targetLabel, null);
                    DrawDetailRow("Map type", mapKind.ToString(), null);
                    ImGui.EndTable();
                }
            }
        }

        if (_conversionFailed && !isDebugPreview)
        {
            ImGuiHelpers.ScaledDummy(4);
            _uiSharedService.IconText(FontAwesomeIcon.ExclamationTriangle, ImGuiColors.DalamudRed);
            ImGui.SameLine(0f, 6f * scale);
            UiSharedService.TextWrapped("Conversion encountered errors. Please review the log for details.", color: ImGuiColors.DalamudRed);
        }

        ImGuiHelpers.ScaledDummy(6);
        if (!isDebugPreview)
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.StopCircle, "Cancel conversion"))
            {
                _conversionCancellationTokenSource.Cancel();
            }
        }
        else
        {
#if DEBUG
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Close preview"))
            {
                CloseDebugCompressionModal();
            }
#endif
        }

        UiSharedService.SetScaledWindowSize(600);

        void DrawDetailRow(string label, string value, string? tooltip)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            {
                ImGui.TextUnformatted(label);
            }
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(value);
            if (!string.IsNullOrEmpty(tooltip))
            {
                UiSharedService.AttachToolTip(tooltip);
            }
        }

        void DrawCompressionTitle(Vector4 iconColor, float localScale)
        {
            const string title = "Texture Compression";
            var spacing = 6f * localScale;

            var iconText = FontAwesomeIcon.CompressArrowsAlt.ToIconString();
            Vector2 iconSize;
            using (_uiSharedService.IconFont.Push())
            {
                iconSize = ImGui.CalcTextSize(iconText);
            }

            Vector2 titleSize;
            using (_uiSharedService.MediumFont.Push())
            {
                titleSize = ImGui.CalcTextSize(title);
            }

            var lineHeight = MathF.Max(iconSize.Y, titleSize.Y);
            var iconOffsetY = (lineHeight - iconSize.Y) / 2f;
            var textOffsetY = (lineHeight - titleSize.Y) / 2f;

            var start = ImGui.GetCursorScreenPos();
            var drawList = ImGui.GetWindowDrawList();

            using (_uiSharedService.IconFont.Push())
            {
                drawList.AddText(new Vector2(start.X, start.Y + iconOffsetY), UiSharedService.Color(iconColor), iconText);
            }

            using (_uiSharedService.MediumFont.Push())
            {
                var textPos = new Vector2(start.X + iconSize.X + spacing, start.Y + textOffsetY);
                drawList.AddText(textPos, ImGui.GetColorU32(ImGuiCol.Text), title);
            }

            ImGui.Dummy(new Vector2(iconSize.X + spacing + titleSize.X, lineHeight));
        }
    }

    private void ResetConversionModalState()
    {
        _conversionTask = null;
        _showModal = false;
        _modalOpen = false;
        _conversionProgress.Clear();
        _conversionTotalJobs = 0;
    }

#if DEBUG
    private void OpenCompressionDebugModal()
    {
        if (_conversionTask != null && !_conversionTask.IsCompleted)
        {
            return;
        }

        _debugCompressionModalOpen = true;
        _debugConversionProgress = new TextureConversionProgress(
            Completed: 3,
            Total: 10,
            CurrentJob: new TextureConversionJob(
                @"C:\Lightless\Mods\Textures\example_diffuse.tex",
                @"C:\Lightless\Mods\Textures\example_diffuse_bc7.tex",
                Penumbra.Api.Enums.TextureType.Bc7Tex));
        _showModal = true;
        _modalOpen = false;
    }

    private void ResetDebugCompressionModalState()
    {
        _debugCompressionModalOpen = false;
        _debugConversionProgress = null;
    }

    private void CloseDebugCompressionModal()
    {
        ResetDebugCompressionModalState();
        _showModal = false;
        _modalOpen = false;
        ImGui.CloseCurrentPopup();
    }
#endif

    private void RefreshAnalysisCache()
    {
        if (Interlocked.Exchange(ref _textureSelectionClearPending, 0) != 0)
        {
            _markedTexturePaths.Clear();
            _textureSelections.Clear();
            InvalidateTextureRows();
        }
        if (Interlocked.Exchange(ref _modelSelectionClearPending, 0) != 0)
            _selectedModelKeys.Clear();

        if (_analysisViewTask is { IsCompleted: true } completed)
        {
            _analysisViewTask = null;
            if (completed.IsCompletedSuccessfully)
            {
                _analysis = completed.Result;
                InvalidateTextureRows();
                _selectedModelKeys.RemoveWhere(key => !_analysis.Models.ContainsKey(key));
            }
            else if (completed.IsFaulted)
            {
                _logger.LogWarning(completed.Exception, "Failed to prepare character analysis.");
            }
        }

        if (_analysisViewTask is null && Interlocked.Exchange(ref _analysisRefreshRequested, 0) != 0)
            _shutdownWorkTracker.TryRun(BuildAnalysisViewAsync, out _analysisViewTask);
    }

    private async Task<CharacterAnalysisView> BuildAnalysisViewAsync(CancellationToken token)
    {
        var entries = await _characterAnalyzer.CaptureFileAnalysisAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return new CharacterAnalysisView(entries);
    }

    private void RequestAnalysisRefresh() => Interlocked.Exchange(ref _analysisRefreshRequested, 1);

    private void DrawContentTabs()
    {
        using var tabBar = ImRaii.TabBar("analysisRecordingTabBar");
        if (!tabBar)
            return;
        DrawAnalysisTab();
        DrawTransientFilesTab();
    }

    private void DrawAnalysisTab()
    {
        using var tabItem = ImRaii.TabItem("Analysis");
        if (!tabItem)
        {
            return;
        }

        using var id = ImRaii.PushId("analysis");
        RefreshAnalysisCache();
        DrawAnalysis();
    }

    private void DrawTransientFilesTab()
    {
        using var tabItem = ImRaii.TabItem("Transient Files");
        if (!tabItem)
        {
            return;
        }

        using var tabbar = ImRaii.TabBar("transientData");

        using (var transientData = ImRaii.TabItem("Stored Transient File Data"))
        {
            using var id = ImRaii.PushId("data");
            if (transientData)
            {
                DrawStoredData();
            }
        }

        using (var transientRecord = ImRaii.TabItem("Record Transient Data"))
        {
            using var id = ImRaii.PushId("recording");
            if (transientRecord)
            {
                DrawRecording();
            }
        }
    }

    private void DrawStoredData()
    {
        UiSharedService.DrawTree("What is this? (Explanation / Help)", () =>
        {
            UiSharedService.TextWrapped("This tab allows you to see which transient files are attached to your character.");
            UiSharedService.TextWrapped("Transient files are files that cannot be resolved to your character permanently. Lightless gathers these files in the background while you execute animations, VFX, sound effects, etc.");
            UiSharedService.TextWrapped("When sending your character data to others, Lightless will combine the files listed in \"All Jobs\" and the corresponding currently used job.");
            UiSharedService.TextWrapped("The purpose of this tab is primarily informational for you to see which files you are carrying with you. You can remove added game paths, however if you are using the animations etc. again, "
                + "Lightless will automatically attach these after using them. If you disable associated mods in Penumbra, the associated entries here will also be deleted automatically.");
        });

        ImGuiHelpers.ScaledDummy(5);

        var config = _transientConfigService.Current.TransientConfigs;
        using (ImRaii.Disabled(!config.ContainsKey(_selectedStoredCharacter) || !UiSharedService.CtrlPressed()))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Clear All Transient Data")
                && _transientResourceManager.ClearAllTransientData(_selectedStoredCharacter))
            {
                _storedPathsToRemove.Clear();
                _selectedJobEntry = string.Empty;
                ResetSelectionFilters();
            }
        }
        UiSharedService.AttachToolTip("Select a character and hold CTRL to delete all of its stored transient data: every job animation and VFX, pets, minions and mounts."
            + UiSharedService.TooltipSeparator + "Lightless detects the files again the next time you use them, so they may take a few seconds to sync the next time.");

        ImGuiHelpers.ScaledDummy(5);

        Vector2 availableContentRegion = Vector2.Zero;
        DrawCharacterColumn();

        ImGui.SameLine();

        bool selectedData = config.TryGetValue(_selectedStoredCharacter, out var transientStorage) && transientStorage != null;
        DrawJobColumn();

        ImGui.SameLine();
        DrawAttachedFilesColumn();

        return;

        void DrawCharacterColumn()
        {
            using (ImRaii.Group())
            {
                ImGui.TextUnformatted("Character");
                ImGui.Separator();
                ImGuiHelpers.ScaledDummy(3);
                availableContentRegion = ImGui.GetContentRegionAvail();
                using (ImRaii.ListBox("##characters", new Vector2(200, availableContentRegion.Y)))
                {
                    foreach (var entry in config)
                    {
                        var name = entry.Key.Split("_");
                        if (!_uiSharedService.WorldData.TryGetValue(ushort.Parse(name[1]), out var worldname))
                        {
                            continue;
                        }

                        bool isSelected = string.Equals(_selectedStoredCharacter, entry.Key, StringComparison.Ordinal);
                        if (ImGui.Selectable(name[0] + " (" + worldname + ")", isSelected))
                        {
                            _selectedStoredCharacter = entry.Key;
                            _selectedJobEntry = string.Empty;
                            ResetSelectionFilters();
                        }
                    }
                }
            }
        }

        void DrawJobColumn()
        {
            using (ImRaii.Group())
            {
                ImGui.TextUnformatted("Job");
                ImGui.Separator();
                ImGuiHelpers.ScaledDummy(3);
                using (ImRaii.ListBox("##data", new Vector2(150, availableContentRegion.Y)))
                {
                    if (!selectedData)
                    {
                        return;
                    }

                    if (ImGui.Selectable("All Jobs", string.Equals(_selectedJobEntry, "alljobs", StringComparison.Ordinal)))
                    {
                        _selectedJobEntry = "alljobs";
                    }

                    foreach (var job in transientStorage!.JobSpecificCache)
                    {
                        if (!_uiSharedService.JobData.TryGetValue(job.Key, out var jobName))
                        {
                            continue;
                        }

                        if (ImGui.Selectable(jobName, string.Equals(_selectedJobEntry, job.Key.ToString(), StringComparison.Ordinal)))
                        {
                            _selectedJobEntry = job.Key.ToString();
                            ResetSelectionFilters();
                        }
                    }
                }
            }
        }

        void DrawAttachedFilesColumn()
        {
            using (ImRaii.Group())
            {
                uint? selectedJobId = uint.TryParse(_selectedJobEntry, out var jobId) ? jobId : null;
                SnapshotList<string>? selectedList = null;
                if (selectedData)
                {
                    if (string.Equals(_selectedJobEntry, "alljobs", StringComparison.Ordinal))
                        selectedList = transientStorage!.GlobalPersistentCache;
                    else if (selectedJobId is { } selectedJob)
                        transientStorage!.JobSpecificCache.TryGetValue(selectedJob, out selectedList);
                }

                var selectedPaths = selectedList?.Snapshot ?? [];
                ImGui.TextUnformatted($"Attached Files (Total Files: {selectedPaths.Count})");
                ImGui.Separator();
                ImGuiHelpers.ScaledDummy(3);
                using (ImRaii.Disabled(selectedList is null))
                {
                    var restContent = availableContentRegion.X - ImGui.GetCursorPosX();
                    using var group = ImRaii.Group();
                    if (_uiSharedService.IconTextButton(FontAwesomeIcon.ArrowRight, "Resolve Game Paths to used File Paths"))
                    {
                        var paths = selectedPaths.ToArray();
                        _shutdownWorkTracker.TryRun(async token =>
                        {
                            token.ThrowIfCancellationRequested();
                            if (!_ipcManager.Penumbra.APIAvailable)
                            {
                                return;
                            }

                            var (forward, _) = await _ipcManager.Penumbra.ResolvePathsAsync(paths, []).ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            for (var i = 0; i < paths.Length && i < forward.Length; i++)
                            {
                                var result = forward[i];
                                if (string.IsNullOrEmpty(result))
                                {
                                    continue;
                                }

                                if (!_filePathResolve.TryAdd(paths[i], result))
                                {
                                    _filePathResolve[paths[i]] = result;
                                }
                            }
                        }, out _);
                    }
                    ImGui.SameLine();
                    if (_uiSharedService.IconTextButton(FontAwesomeIcon.Eraser, "Clear Game Path File Resolves"))
                    {
                        _filePathResolve.Clear();
                    }
                    ImGui.SameLine();
                    using (ImRaii.Disabled(!_storedPathsToRemove.Any()))
                    {
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Delete Selected Game Paths"))
                        {
                            foreach (var entry in _storedPathsToRemove)
                            {
                                transientStorage!.RemovePath(entry, ObjectKind.Player);
                            }

                            selectedPaths = selectedList!.Snapshot;
                            _storedPathsToRemove.Clear();
                            _transientConfigService.Save();
                            _transientResourceManager.RebuildSemiTransientResources();
                            _filterFilePath = string.Empty;
                            _filterGamePath = string.Empty;
                        }
                    }
                    ImGui.SameLine();
                    using (ImRaii.Disabled(!UiSharedService.CtrlPressed()))
                    {
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Clear ALL Game Paths"))
                        {
                            transientStorage!.ClearPlayerPaths(selectedJobId);
                            selectedPaths = [];
                            _transientConfigService.Save();
                            _transientResourceManager.RebuildSemiTransientResources();
                            _filterFilePath = string.Empty;
                            _filterGamePath = string.Empty;
                        }
                    }
                    UiSharedService.AttachToolTip("Hold CTRL to delete all game paths from the displayed list"
                        + UiSharedService.TooltipSeparator + "You usually do not need to do this. All animation and VFX data will be automatically handled through Lightless.");
                    ImGuiHelpers.ScaledDummy(5);
                    ImGuiHelpers.ScaledDummy(30);
                    ImGui.SameLine();
                    ImGui.SetNextItemWidth((restContent - 30) / 2f);
                    ImGui.InputTextWithHint("##filterGamePath", "Filter by Game Path", ref _filterGamePath, 255);
                    ImGui.SameLine();
                    ImGui.SetNextItemWidth((restContent - 30) / 2f);
                    ImGui.InputTextWithHint("##filterFilePath", "Filter by File Path", ref _filterFilePath, 255);

                    using (var dataTable = ImRaii.Table("##table", 3, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg))
                    {
                        if (dataTable)
                        {
                            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 30);
                            ImGui.TableSetupColumn("Game Path", ImGuiTableColumnFlags.WidthFixed, (restContent - 30) / 2f);
                            ImGui.TableSetupColumn("File Path", ImGuiTableColumnFlags.WidthFixed, (restContent - 30) / 2f);
                            ImGui.TableSetupScrollFreeze(0, 1);
                            ImGui.TableHeadersRow();
                            int id = 0;
                            foreach (var entry in selectedPaths)
                            {
                                if (!string.IsNullOrWhiteSpace(_filterGamePath) && !entry.Contains(_filterGamePath, StringComparison.OrdinalIgnoreCase))
                                    continue;
                                bool hasFileResolve = _filePathResolve.TryGetValue(entry, out var filePath);

                                if (hasFileResolve && !string.IsNullOrEmpty(_filterFilePath) && !filePath!.Contains(_filterFilePath, StringComparison.OrdinalIgnoreCase))
                                    continue;

                                using var imguiid = ImRaii.PushId(id++);
                                ImGui.TableNextColumn();
                                bool isSelected = _storedPathsToRemove.Contains(entry, StringComparer.Ordinal);
                                if (ImGui.Checkbox("##", ref isSelected))
                                {
                                    if (isSelected)
                                        _storedPathsToRemove.Add(entry);
                                    else
                                        _storedPathsToRemove.Remove(entry);
                                }
                                ImGui.TableNextColumn();
                                ImGui.TextUnformatted(entry);
                                UiSharedService.AttachToolTip(entry + UiSharedService.TooltipSeparator + "Click to copy to clipboard");
                                if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
                                {
                                    ImGui.SetClipboardText(entry);
                                }
                                ImGui.TableNextColumn();
                                if (hasFileResolve)
                                {
                                    ImGui.TextUnformatted(filePath ?? "Unk");
                                    UiSharedService.AttachToolTip(filePath ?? "Unk" + UiSharedService.TooltipSeparator + "Click to copy to clipboard");
                                    if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
                                    {
                                        ImGui.SetClipboardText(filePath);
                                    }
                                }
                                else
                                {
                                    ImGui.TextUnformatted("-");
                                    UiSharedService.AttachToolTip("Resolve Game Paths to used File Paths to display the associated file paths.");
                                }
                            }
                        }
                    }
                }
            }
        }

        void ResetSelectionFilters()
        {
            _storedPathsToRemove.Clear();
            _filePathResolve.Clear();
            _filterFilePath = string.Empty;
            _filterGamePath = string.Empty;
        }
    }


    private void DrawRecording()
    {
        DrawRecordingHelpSection();
        DrawRecordingControlButtons();

        if (_transientResourceManager.IsTransientRecording)
        {
            DrawRecordingActiveWarning();
        }

        ImGuiHelpers.ScaledDummy(5);
        DrawRecordingReviewControls();
        ImGuiHelpers.ScaledDummy(5);
        DrawRecordedTransientsTable();
    }

    private static void DrawRecordingHelpSection()
    {
        UiSharedService.DrawTree("What is this? (Explanation / Help)", () =>
        {
            UiSharedService.TextWrapped("This tab allows you to attempt to fix mods that do not sync correctly, especially those with modded models and animations." + Environment.NewLine + Environment.NewLine
                + "To use this, start the recording, execute one or multiple emotes/animations you want to attempt to fix and check if new data appears in the table below." + Environment.NewLine
                + "If it doesn't, Lightless is not able to catch the data or already has recorded the animation files (check 'Show previously added transient files' to see if not all is already present)." + Environment.NewLine + Environment.NewLine
                + "For most animations, vfx, etc. it is enough to just run them once unless they have random variations. Longer animations do not require to play out in their entirety to be captured.");
            ImGuiHelpers.ScaledDummy(5);
            UiSharedService.DrawGroupedCenteredColorText("Important Note: If you need to fix an animation that should apply across multiple jobs, you need to repeat this process with at least one additional job, " +
                "otherwise the animation will only be fixed for the currently active job. This goes primarily for emotes that are used across multiple jobs.",
                UIColors.Get("LightlessYellow"), 800);
            ImGuiHelpers.ScaledDummy(5);
            UiSharedService.DrawGroupedCenteredColorText("WARNING: WHILE RECORDING TRANSIENT DATA, DO NOT CHANGE YOUR APPEARANCE, ENABLED MODS OR ANYTHING. JUST DO THE ANIMATION(S) OR WHATEVER YOU NEED DOING AND STOP THE RECORDING.",
                ImGuiColors.DalamudRed, 800);
            ImGuiHelpers.ScaledDummy(5);
        });
    }

    private void DrawRecordingControlButtons()
    {
        using (ImRaii.Disabled(_transientResourceManager.IsTransientRecording))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Play, "Start Transient Recording"))
            {
                _transientRecordCts.Cancel();
                _transientRecordCts.Dispose();
                _transientRecordCts = new();
                _transientResourceManager.StartRecording(_transientRecordCts.Token);
                _acknowledgeReview = false;
            }
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(!_transientResourceManager.IsTransientRecording))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Stop, "Stop Transient Recording"))
            {
                _transientRecordCts.Cancel();
            }
        }
    }

    private void DrawRecordingActiveWarning()
    {
        ImGui.SameLine();
        UiSharedService.ColorText($"RECORDING - Time Remaining: {_transientResourceManager.RecordTimeRemaining.Value}", UIColors.Get("LightlessYellow"));
        ImGuiHelpers.ScaledDummy(5);
        UiSharedService.DrawGroupedCenteredColorText("DO NOT CHANGE YOUR APPEARANCE OR MODS WHILE RECORDING, YOU CAN ACCIDENTALLY MAKE SOME OF YOUR APPEARANCE RELATED MODS PERMANENT.", ImGuiColors.DalamudRed, 800);
    }

    private void DrawRecordingReviewControls()
    {
        ImGui.Checkbox("Show previously added transient files in the recording", ref _showAlreadyAddedTransients);
        _uiSharedService.DrawHelpText("Use this only if you want to see what was previously already caught by Lightless");
        ImGuiHelpers.ScaledDummy(5);

        using (ImRaii.Disabled(_transientResourceManager.IsTransientRecording || _transientResourceManager.RecordedTransients.All(k => !k.AddTransient) || !_acknowledgeReview))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Save Recorded Transient Data"))
            {
                _transientResourceManager.SaveRecording();
                _acknowledgeReview = false;
            }
        }
        ImGui.SameLine();
        ImGui.Checkbox("I acknowledge I have reviewed the recorded data", ref _acknowledgeReview);
        if (_transientResourceManager.RecordedTransients.Any(k => !k.AlreadyTransient))
        {
            ImGuiHelpers.ScaledDummy(5);
            UiSharedService.DrawGroupedCenteredColorText("Please review the recorded mod files before saving and deselect files that got into the recording on accident.", UIColors.Get("LightlessYellow"));
            ImGuiHelpers.ScaledDummy(5);
        }
    }

    private void DrawRecordedTransientsTable()
    {
        var width = ImGui.GetContentRegionAvail();
        using var table = ImRaii.Table("Recorded Transients", 4, ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg);
        if (!table)
        {
            return;
        }

        int id = 0;
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 30);
        ImGui.TableSetupColumn("Owner", ImGuiTableColumnFlags.WidthFixed, 100);
        ImGui.TableSetupColumn("Game Path", ImGuiTableColumnFlags.WidthFixed, (width.X - 30 - 100) / 2f);
        ImGui.TableSetupColumn("File Path", ImGuiTableColumnFlags.WidthFixed, (width.X - 30 - 100) / 2f);
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableHeadersRow();
        var transients = _transientResourceManager.RecordedTransients.ToList();
        transients.Reverse();
        foreach (var value in transients)
        {
            if (value.AlreadyTransient && !_showAlreadyAddedTransients)
                continue;

            using var imguiid = ImRaii.PushId(id++);
            if (value.AlreadyTransient)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);
            }
            ImGui.TableNextColumn();
            bool addTransient = value.AddTransient;
            if (ImGui.Checkbox("##add", ref addTransient))
            {
                _transientResourceManager.SetRecordedTransientSelection(value, addTransient);
            }
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(value.Owner.Name);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(value.GamePath);
            UiSharedService.AttachToolTip(value.GamePath);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(value.FilePath);
            UiSharedService.AttachToolTip(value.FilePath);
            if (value.AlreadyTransient)
            {
                ImGui.PopStyleColor();
            }
        }
    }

    private void DrawAnalysis()
    {
        UiSharedService.DrawTree("What is this? (Explanation / Help)", () =>
        {
            UiSharedService.TextWrapped("This tab shows you all files and their sizes that are currently in use through your character and associated entities in Lightless");
        });

        if (_analysis.Objects.Count == 0)
            return;

        bool isAnalyzing = _characterAnalyzer.IsAnalysisRunning;
        if (isAnalyzing)
        {
            UiSharedService.ColorTextWrapped($"Analyzing {_characterAnalyzer.CurrentFile}/{_characterAnalyzer.TotalFiles}",
                UIColors.Get("LightlessYellow"));
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.StopCircle, "Cancel analysis"))
            {
                _characterAnalyzer.CancelAnalyze();
            }
        }
        else if (_analysis.Total.HasPendingSizes)
        {
            UiSharedService.ColorTextWrapped("Some entries in the analysis have file size not determined yet, press the button below to analyze your current data",
                UIColors.Get("LightlessYellow"));
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.PlayCircle, "Start analysis (missing entries)"))
                _ = _characterAnalyzer.ComputeAnalysis(print: false);
        }
        else if (_uiSharedService.IconTextButton(FontAwesomeIcon.PlayCircle, "Start analysis (recalculate all entries)"))
            _ = _characterAnalyzer.ComputeAnalysis(print: false, recalculate: true);

        ImGui.Separator();
        DrawAnalysisOverview(_analysis);

        using var tabbar = ImRaii.TabBar("objectSelection");
        if (!tabbar)
            return;

        foreach (var files in _analysis.Objects)
        {
            using var id = ImRaii.PushId(files.Id);
            using var tab = ImRaii.TabItem(files.TabLabel);
            if (!tab)
                continue;

            if (_selectedObjectTab != files.Kind)
            {
                _selectedObjectTab = files.Kind;
                _selectedFileKey = string.Empty;
                _selectedFileTypeTab = string.Empty;
            }

            DrawObjectOverview(files);
            DrawTextureWorkspace(files);
        }
    }

    public override void OnOpen()
    {
        RequestAnalysisRefresh();
        _selectedFileKey = string.Empty;
        SelectTexture(string.Empty);
        _markedTexturePaths.Clear();
        _textureSelections.Clear();
        _selectedModelKeys.Clear();
        ResetTextureFilters();
        InvalidateTextureRows();
        _conversionFailed = false;
        _modelDecimationFailed = false;
#if DEBUG
        ResetDebugCompressionModalState();
#endif
        var savedFormatSort = _configService.Current.TextureFormatSortMode;
        if (!Enum.IsDefined(typeof(TextureFormatSortMode), savedFormatSort))
        {
            savedFormatSort = TextureFormatSortMode.None;
        }

        SetTextureFormatSortMode(savedFormatSort, persist: false);
    }

    public override void OnClose()
    {
        ClearTexturePreviews();
        base.OnClose();
    }

    private void ClearTexturePreviews()
    {
        foreach (var preview in _texturePreviews.Values)
        {
            preview.State.Dispose();
        }

        _texturePreviews.Clear();
        _hoveredTextureRow = _textureHover = null;
        _textureHoverStartTime = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            base.Dispose(disposing);
            return;
        }

        _transientRecordCts.Cancel();
        try
        {
            _shutdownWorkTracker.Dispose();
        }
        finally
        {
            base.Dispose(disposing);
            ClearTexturePreviews();
            _previewWorker.Dispose();
            _textureRowsBuildCts?.Dispose();
            _conversionCancellationTokenSource.Dispose();
            _modelDecimationCts.Dispose();
            _transientRecordCts.Dispose();
        }
    }

    public Task ShutdownAsync()
    {
        return ShutdownSequence.RunConcurrentlyAsync(_shutdownWorkTracker.ShutdownAsync,
            () => _transientRecordCts.CancelAsync());
    }

    private void EnsureTextureRows()
    {
        if (_textureRowsDirty && _textureRowsBuildTask == null)
        {
            _textureRowsBuildCts?.Dispose();
            _textureRowsBuildCts = new();
            var snapshot = _analysis.Entries;
            var buildToken = _textureRowsBuildCts.Token;
            if (!_shutdownWorkTracker.TryRun(token => Task.FromResult(TextureAnalysis.Build(snapshot, _textureMetadataHelper, token)), buildToken,
                    out _textureRowsBuildTask))
            {
                _textureRowsBuildTask = null;
            }
        }

        if (_textureRowsBuildTask == null || !_textureRowsBuildTask.IsCompleted)
        {
            return;
        }

        var completedTask = _textureRowsBuildTask;
        bool superseded = _textureRowsBuildCts?.IsCancellationRequested == true;
        _textureRowsBuildTask = null;
        _textureRowsBuildCts?.Dispose();
        _textureRowsBuildCts = null;

        if (superseded || completedTask.IsCanceled)
        {
            _ = completedTask.Exception;
            return;
        }

        if (completedTask.IsFaulted)
        {
            _logger.LogWarning(completedTask.Exception, "Failed to build texture rows.");
            _textureRowsDirty = false;
            return;
        }

        ApplyTextureRowBuild(completedTask.Result);
        _textureRowsDirty = false;
    }

    private void ApplyTextureRowBuild(TextureAnalysis result)
    {
        _textureAnalysis = result;
        _textureResolutionCache.Clear();

        _markedTexturePaths.RemoveWhere(path => !result.CompressibleFiles.ContainsKey(path));

        foreach (var key in _texturePreviews.Keys.ToArray())
        {
            if (!result.ValidKeys.Contains(key))
            {
                ResetPreview(key);
            }
        }

        foreach (var path in _textureSelections.Keys.ToArray())
        {
            if (!result.CompressibleFiles.ContainsKey(path))
            {
                _textureSelections.Remove(path);
                continue;
            }

            _textureSelections[path] = _textureCompressionService.NormalizeTarget(_textureSelections[path]);
        }

        if (!string.IsNullOrEmpty(_selectedTextureKey) && !result.ValidKeys.Contains(_selectedTextureKey))
        {
            SelectTexture(string.Empty);
        }
    }

    private void InvalidateTextureRows()
    {
        _textureRowsDirty = true;
        _textureRowsBuildCts?.Cancel();
    }

    private void ResetTextureFilters()
    {
        _textureCategoryFilter = null;
        _textureSlotFilter = "All";
        _textureMapFilter = null;
        _textureTargetFilter = null;
        _textureSearch = string.Empty;
    }

    private void DrawAnalysisOverview(CharacterAnalysisView analysis)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var accent = UIColors.Get("LightlessGreen");
        var accentBg = new Vector4(accent.X, accent.Y, accent.Z, 0.18f);
        var accentBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.4f);
        var infoColor = ImGuiColors.DalamudGrey;
        var total = analysis.Total;
        var diff = total.OriginalSize - total.CompressedSize;
        string? diffText = null;
        Vector4? diffColor = null;
        if (diff > 0)
        {
            diffText = $"Saved {UiSharedService.ByteToString(diff)}";
            diffColor = UIColors.Get("LightlessGreen");
        }
        else if (diff < 0)
        {
            diffText = $"Over by {UiSharedService.ByteToString(Math.Abs(diff))}";
            diffColor = UIColors.Get("DimRed");
        }

        var summaryHeight = MathF.Max(ImGui.GetTextLineHeightWithSpacing() * 2.4f, 44f * scale);

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, MathF.Max(1f, ImGui.GetStyle().ChildBorderSize)))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12f * scale, 6f * scale)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(18f * scale, 4f * scale)))
        using (ImRaii.PushColor(ImGuiCol.ChildBg, UiSharedService.Color(accentBg)))
        using (ImRaii.PushColor(ImGuiCol.Border, UiSharedService.Color(accentBorder)))
        using (var child = ImRaii.Child("analysisOverview", new Vector2(-1f, summaryHeight), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (child)
            {
                using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(8f * scale, 4f * scale)))
                {
                    if (ImGui.BeginTable("analysisOverviewTable", 4, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.PadOuterX | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.NoHostExtendX))
                    {
                        ImGui.TableNextRow();
                        DrawSummaryCell(FontAwesomeIcon.ListUl, accent, $"{total.Count:N0}", total.Count == 1 ? "Tracked file" : "Tracked files", infoColor, scale, tooltip: analysis.Breakdown);
                        DrawSummaryCell(FontAwesomeIcon.FileArchive, ImGuiColors.DalamudGrey, UiSharedService.ByteToString(total.OriginalSize), "Actual size", infoColor, scale);
                        DrawSummaryCell(FontAwesomeIcon.CompressArrowsAlt, UIColors.Get("LightlessYellow2"), UiSharedService.ByteToString(total.CompressedSize), "Compressed size", infoColor, scale, diffText, diffColor);
                        DrawSummaryCell(FontAwesomeIcon.ChartLine, UIColors.Get("LightlessPurple"), total.Triangles.ToString("N0", CultureInfo.InvariantCulture), "Modded triangles", infoColor, scale);
                        ImGui.EndTable();
                    }
                }
            }
        }

        ImGuiHelpers.ScaledDummy(6);
    }

    private void DrawObjectOverview(CharacterAnalysisView.ObjectFiles files)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var accent = UIColors.Get("LightlessPurple");
        var accentBg = new Vector4(accent.X, accent.Y, accent.Z, 0.16f);
        var accentBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.32f);
        var infoColor = ImGuiColors.DalamudGrey;
        var objectKind = files.Kind;
        var (fileCount, actualSize, compressedSize, triangles, _) = files.Total;
        var savings = actualSize - compressedSize;
        string? compressedExtra = null;
        Vector4? compressedExtraColor = null;
        if (savings > 0)
        {
            compressedExtra = $"Saved {UiSharedService.ByteToString(savings)}";
            compressedExtraColor = UIColors.Get("LightlessGreen");
        }
        else if (savings < 0)
        {
            compressedExtra = $"Over by {UiSharedService.ByteToString(Math.Abs(savings))}";
            compressedExtraColor = UIColors.Get("DimRed");
        }

        long actualVram = files.TextureGroup?.Total.OriginalSize ?? 0;

        string? vramExtra = null;
        Vector4? vramExtraColor = null;
        var vramSub = files.TextureGroup != null ? "VRAM usage" : "VRAM usage (no textures)";
        var showThresholds = _playerPerformanceConfig.Current.WarnOnExceedingThresholds
                              || _playerPerformanceConfig.Current.ShowPerformanceIndicator;
        if (showThresholds && actualVram > 0)
        {
            var thresholdBytes = Math.Max(0, _playerPerformanceConfig.Current.VRAMSizeWarningThresholdMiB) * 1024L * 1024L;
            if (thresholdBytes > 0)
            {
                if (actualVram > thresholdBytes)
                {
                    vramExtra = $"Over by {UiSharedService.ByteToString(actualVram - thresholdBytes)}";
                    vramExtraColor = UIColors.Get("LightlessYellow");
                }
                else
                {
                    vramExtra = $"Remaining {UiSharedService.ByteToString(thresholdBytes - actualVram)}";
                    vramExtraColor = UIColors.Get("LightlessGreen");
                }
            }
        }

        string? triExtra = null;
        Vector4? triExtraColor = null;
        if (showThresholds)
        {
            var triThreshold = Math.Max(0, _playerPerformanceConfig.Current.TrisWarningThresholdThousands) * 1000;
            if (triThreshold > 0)
            {
                if (triangles > triThreshold)
                {
                    triExtra = $"Over by {(triangles - triThreshold).ToString("N0", CultureInfo.InvariantCulture)}";
                    triExtraColor = UIColors.Get("LightlessYellow");
                }
                else
                {
                    triExtra = $"Remaining {(triThreshold - triangles).ToString("N0", CultureInfo.InvariantCulture)}";
                    triExtraColor = UIColors.Get("LightlessGreen");
                }
            }
        }

        var summaryHeight = MathF.Max(ImGui.GetTextLineHeightWithSpacing() * 2.4f, 46f * scale);
        var availableWidth = ImGui.GetContentRegionAvail().X;
        var summaryWidth = objectKind == ObjectKind.Player
            ? availableWidth
            : MathF.Min(availableWidth, 760f * scale);

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 5f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, MathF.Max(1f, ImGui.GetStyle().ChildBorderSize)))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12f * scale, 6f * scale)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(18f * scale, 4f * scale)))
        using (ImRaii.PushColor(ImGuiCol.ChildBg, UiSharedService.Color(accentBg)))
        using (ImRaii.PushColor(ImGuiCol.Border, UiSharedService.Color(accentBorder)))
        using (var child = ImRaii.Child($"objectOverview##{objectKind}", new Vector2(summaryWidth, summaryHeight), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (child)
            {
                using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(8f * scale, 4f * scale)))
                {
                    if (ImGui.BeginTable($"objectOverviewTable##{objectKind}", 5, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.PadOuterX | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.NoHostExtendX))
                    {
                        ImGui.TableNextRow();
                        DrawSummaryCell(FontAwesomeIcon.ClipboardList, accent, $"{fileCount:N0}", $"{objectKind} files", infoColor, scale, tooltip: files.Breakdown);
                        DrawSummaryCell(FontAwesomeIcon.FileArchive, ImGuiColors.DalamudGrey, UiSharedService.ByteToString(actualSize), "Actual size", infoColor, scale);
                        DrawSummaryCell(FontAwesomeIcon.CompressArrowsAlt, UIColors.Get("LightlessYellow2"), UiSharedService.ByteToString(compressedSize), "Compressed size", infoColor, scale, compressedExtra, compressedExtraColor);
                        DrawSummaryCell(FontAwesomeIcon.Memory, UIColors.Get("LightlessBlue"), UiSharedService.ByteToString(actualVram), vramSub, infoColor, scale, vramExtra, vramExtraColor);
                        DrawSummaryCell(FontAwesomeIcon.ProjectDiagram, UIColors.Get("LightlessPurple"), triangles.ToString("N0", CultureInfo.InvariantCulture), "Modded triangles", infoColor, scale, triExtra, triExtraColor);
                        ImGui.EndTable();
                    }
                }
            }
        }

        ImGuiHelpers.ScaledDummy(4);
    }

    private readonly record struct TextureCompressionReviewSummary(
        int FileCount,
        long OriginalSize,
        TextureCompressionReviewTargetSummary Target)
    {
        public static TextureCompressionReviewSummary Empty { get; } = new(0, 0, TextureCompressionReviewTargetSummary.Empty);
    }

    private readonly record struct TextureCompressionReviewTargetSummary(
        string DisplayText,
        string? TooltipText)
    {
        public static TextureCompressionReviewTargetSummary Empty { get; } = new("-", null);
    }

    private sealed record TextureCompressionReviewItem(
        string DisplayName,
        string PrimaryFilePath,
        IReadOnlyList<string> GamePaths,
        string Format,
        TextureMapKind MapKind,
        TextureCompressionTarget Target,
        long OriginalSize);

    private void DrawTextureWorkspace(CharacterAnalysisView.ObjectFiles files)
    {
        var objectKind = files.Kind;
        var modelGroup = files.ModelGroup;
        var otherFileGroups = files.OtherGroups;
        if (modelGroup is null && otherFileGroups.Count == 0)
        {
            DrawTextureTabContent(objectKind);
            return;
        }

        using var tabBar = ImRaii.TabBar($"textureWorkspaceTabs##{objectKind}");
        if (!tabBar)
            return;

        using (var texturesTab = ImRaii.TabItem($"Textures###textures_{objectKind}"))
        {
            if (texturesTab)
                DrawTextureTabContent(objectKind);
        }

        if (modelGroup is not null)
        {
            using var modelsTab = ImRaii.TabItem($"Models###models_{objectKind}");
            if (modelsTab)
                DrawModelWorkspace(modelGroup);
        }

        if (otherFileGroups.Count > 0)
        {
            using var otherFilesTab = ImRaii.TabItem($"Other file types###other_{objectKind}");
            if (otherFilesTab)
                DrawOtherFileWorkspace(otherFileGroups);
        }
    }

    private void DrawTextureTabContent(ObjectKind objectKind)
    {
        EnsureTextureRows();
        var scale = ImGuiHelpers.GlobalScale;
        if (_textureRowsBuildTask is { IsCompleted: false } && _textureAnalysis.Rows.Count == 0)
        {
            UiSharedService.ColorText("Building texture list.", ImGuiColors.DalamudGrey);
            return;
        }
        var filter = new TextureAnalysis.Filter(objectKind, _textureCategoryFilter, _textureSlotFilter,
            _textureMapFilter, _textureTargetFilter, _textureSearch);
        var view = _textureAnalysis.GetView(filter);
        if (_selectedTextureKey.Length != 0 && view.Find(_selectedTextureKey) is null)
            SelectTexture(view.Rows.FirstOrDefault()?.Key ?? string.Empty);

        var availableSize = ImGui.GetContentRegionAvail();
        var windowPos = ImGui.GetWindowPos();
        var spacingX = ImGui.GetStyle().ItemSpacing.X;
        var filterSplitterWidth = TextureFilterSplitterWidth * scale;
        var detailSplitterWidth = (_textureDetailCollapsed ? TextureDetailSplitterCollapsedWidth : TextureDetailSplitterWidth) * scale;
        var totalSplitterWidth = filterSplitterWidth + detailSplitterWidth;
        var totalSpacing = 2 * spacingX;
        const float minFilterWidth = MinTextureFilterPaneWidth;
        const float minDetailWidth = MinTextureDetailPaneWidth;
        const float minCenterWidth = 340f;

        var detailMinForLayout = _textureDetailCollapsed ? 0f : minDetailWidth;
        var dynamicFilterMax = Math.Max(minFilterWidth, availableSize.X - detailMinForLayout - minCenterWidth - totalSplitterWidth - totalSpacing);
        var filterMaxBound = Math.Min(MaxTextureFilterPaneWidth, dynamicFilterMax);
        var filterWidth = Math.Clamp(_textureFilterPaneWidth, minFilterWidth, filterMaxBound);

        var dynamicDetailMax = Math.Max(detailMinForLayout, availableSize.X - filterWidth - minCenterWidth - totalSplitterWidth - totalSpacing);
        var detailMaxBound = _textureDetailCollapsed ? 0f : Math.Min(MaxTextureDetailPaneWidth, dynamicDetailMax);
        var detailWidth = _textureDetailCollapsed ? 0f : Math.Clamp(_textureDetailPaneWidth, minDetailWidth, detailMaxBound);

        var centerWidth = availableSize.X - filterWidth - detailWidth - totalSplitterWidth - totalSpacing;

        if (centerWidth < minCenterWidth)
        {
            var deficit = minCenterWidth - centerWidth;
            if (!_textureDetailCollapsed)
            {
                detailWidth = Math.Clamp(detailWidth - deficit, minDetailWidth,
                    Math.Min(MaxTextureDetailPaneWidth, Math.Max(minDetailWidth, availableSize.X - filterWidth - minCenterWidth - totalSplitterWidth - totalSpacing)));
                centerWidth = availableSize.X - filterWidth - detailWidth - totalSplitterWidth - totalSpacing;
                if (centerWidth < minCenterWidth)
                {
                    deficit = minCenterWidth - centerWidth;
                    filterWidth = Math.Clamp(filterWidth - deficit, minFilterWidth,
                        Math.Min(MaxTextureFilterPaneWidth, Math.Max(minFilterWidth, availableSize.X - detailWidth - minCenterWidth - totalSplitterWidth - totalSpacing)));
                    detailWidth = Math.Clamp(detailWidth, minDetailWidth,
                        Math.Min(MaxTextureDetailPaneWidth, Math.Max(minDetailWidth, availableSize.X - filterWidth - minCenterWidth - totalSplitterWidth - totalSpacing)));
                    centerWidth = availableSize.X - filterWidth - detailWidth - totalSplitterWidth - totalSpacing;
                    if (centerWidth < minCenterWidth)
                    {
                        centerWidth = minCenterWidth;
                    }
                }
            }
            else
            {
                filterWidth = Math.Clamp(filterWidth - deficit, minFilterWidth,
                    Math.Min(MaxTextureFilterPaneWidth, Math.Max(minFilterWidth, availableSize.X - minCenterWidth - totalSplitterWidth - totalSpacing)));
                centerWidth = availableSize.X - filterWidth - detailWidth - totalSplitterWidth - totalSpacing;
                if (centerWidth < minCenterWidth)
                {
                    centerWidth = minCenterWidth;
                }
            }
        }

        _textureFilterPaneWidth = filterWidth;
        if (!_textureDetailCollapsed)
        {
            _textureDetailPaneWidth = detailWidth;
        }

        ImGui.BeginGroup();
        using (var filters = ImRaii.Child("textureFilters", new Vector2(filterWidth, 0), true))
        {
            if (filters)
            {
                DrawTextureFilters(view.Source);
            }
        }
        ImGui.EndGroup();

        var filterMin = ImGui.GetItemRectMin();
        var filterMax = ImGui.GetItemRectMax();
        var filterHeight = filterMax.Y - filterMin.Y;
        var filterTopLocal = filterMin - windowPos;
        var maxFilterResize = Math.Min(MaxTextureFilterPaneWidth, Math.Max(minFilterWidth, availableSize.X - minCenterWidth - detailMinForLayout - totalSplitterWidth - totalSpacing));
        DrawVerticalResizeHandle("##textureFilterSplitter", filterTopLocal.Y, filterHeight, ref _textureFilterPaneWidth, minFilterWidth, maxFilterResize, out _);

        var selectedRow = view.Find(_selectedTextureKey);
        ImGui.BeginGroup();
        using (var tableChild = ImRaii.Child("textureTableArea", new Vector2(centerWidth, 0), false))
        {
            if (tableChild)
                selectedRow = DrawTextureTable(view);
        }
        ImGui.EndGroup();

        var tableMin = ImGui.GetItemRectMin();
        var tableMax = ImGui.GetItemRectMax();
        var tableHeight = tableMax.Y - tableMin.Y;
        var tableTopLocal = tableMin - windowPos;
        var maxDetailResize = Math.Min(MaxTextureDetailPaneWidth, Math.Max(minDetailWidth, availableSize.X - _textureFilterPaneWidth - minCenterWidth - totalSplitterWidth - totalSpacing));
        var detailToggle = DrawVerticalResizeHandle(
            "##textureDetailSplitter",
            tableTopLocal.Y,
            tableHeight,
            ref _textureDetailPaneWidth,
            minDetailWidth,
            maxDetailResize,
            out var detailDragging,
            invert: true,
            showToggle: true,
            isCollapsed: _textureDetailCollapsed);
        if (detailToggle)
        {
            _textureDetailCollapsed = !_textureDetailCollapsed;
        }
        if (_textureDetailCollapsed && detailDragging)
        {
            _textureDetailCollapsed = false;
        }

        if (!_textureDetailCollapsed)
        {
            ImGui.BeginGroup();
            using (var detailChild = ImRaii.Child("textureDetailPane", new Vector2(detailWidth, 0), true))
            {
                if (detailChild)
                    DrawTextureDetail(selectedRow);
            }
            ImGui.EndGroup();
        }
    }

    private void DrawTextureFilters(TextureAnalysis.ObjectTextures source)
    {
        var categories = source.Categories;
        var slots = source.Slots;
        var mapKinds = source.Maps;
        int totalTextureCount = source.Rows.Count;
        var scale = ImGuiHelpers.GlobalScale;
        var accent = UIColors.Get("LightlessBlue");
        var accentBg = new Vector4(accent.X, accent.Y, accent.Z, 0.14f);
        var accentBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.35f);
        var infoColor = ImGuiColors.DalamudGrey;

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, MathF.Max(1f, ImGui.GetStyle().ChildBorderSize)))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12f * scale, 6f * scale)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(18f * scale, 4f * scale)))
        using (ImRaii.PushColor(ImGuiCol.ChildBg, UiSharedService.Color(accentBg)))
        using (ImRaii.PushColor(ImGuiCol.Border, UiSharedService.Color(accentBorder)))
        {
            var lineHeight = ImGui.GetTextLineHeightWithSpacing();
            var summaryHeight = MathF.Max(lineHeight * 2.4f, ImGui.GetFrameHeightWithSpacing() * 2.2f);
            using (var totals = ImRaii.Child("textureTotalsSummary", new Vector2(-1f, summaryHeight), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
            {
                if (totals)
                {
                    using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(8f * scale, 4f * scale)))
                    {
                        if (ImGui.BeginTable("textureTotalsSummaryTable", 3, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.PadOuterX | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.NoHostExtendX))
                        {
                            ImGui.TableNextRow();
                            DrawSummaryCell(FontAwesomeIcon.Images, accent, $"{totalTextureCount:N0}", totalTextureCount == 1 ? "tex file" : "tex files", infoColor, scale);
                            DrawSummaryCell(FontAwesomeIcon.FileArchive, ImGuiColors.DalamudGrey, UiSharedService.ByteToString(source.OriginalSize), "Actual size", infoColor, scale);
                            DrawSummaryCell(FontAwesomeIcon.CompressArrowsAlt, UIColors.Get("LightlessYellow2"), UiSharedService.ByteToString(source.CompressedSize), "Compressed size", infoColor, scale);
                            ImGui.EndTable();
                        }
                    }
                }
            }
        }

        ImGuiHelpers.ScaledDummy(1);

        ImGui.TextUnformatted("Filters");
        ImGui.Separator();

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##textureSearch", "Search hash, path, or file name...", ref _textureSearch, 256);

        ImGuiHelpers.ScaledDummy(6);

        DrawEnumFilterCombo("Category", "All Categories", ref _textureCategoryFilter, categories);
        DrawStringFilterCombo("Slot", ref _textureSlotFilter, slots, "All");
        DrawEnumFilterCombo("Map Type", "All Map Types", ref _textureMapFilter, mapKinds);

        if (_textureTargetFilter.HasValue && !_textureCompressionService.IsTargetSelectable(_textureTargetFilter.Value))
        {
            _textureTargetFilter = null;
        }

        DrawEnumFilterCombo("Compression", "Any Compression", ref _textureTargetFilter, _textureCompressionService.SelectableTargets);

        ImGuiHelpers.ScaledDummy(8);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Undo, "Reset filters"))
        {
            ResetTextureFilters();
        }

        ImGuiHelpers.ScaledDummy(6);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(4);
        UiSharedService.ColorText("Texture row colors", UIColors.Get("LightlessPurple"));
        DrawTextureRowLegendItem("Selected", UIColors.Get("LightlessYellow"), "This row is selected in the texture table.");
        DrawTextureRowLegendItem("Already compressed", UIColors.Get("LightlessGreenDefault"), "Texture is already stored in a compressed format.");
        DrawTextureRowLegendItem("Missing analysis data", UIColors.Get("DimRed"), "File size data has not been computed yet.");
    }

    private static void DrawTextureRowLegendItem(string label, Vector4 color, string description)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var swatchSize = new Vector2(12f * scale, 12f * scale);
        ImGui.ColorButton($"##textureRowLegend{label}", color, ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoDragDrop, swatchSize);
        ImGui.SameLine(0f, 6f * scale);
        var wrapPos = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        UiSharedService.TextWrapped($"{label}: {description}", wrapPos);
    }

    private static void DrawEnumFilterCombo<T>(
        string label,
        string allLabel,
        ref T? currentSelection,
        IEnumerable<T> options)
        where T : struct, Enum
    {
        var displayLabel = currentSelection?.ToString() ?? allLabel;
        if (!ImGui.BeginCombo(label, displayLabel))
        {
            return;
        }

        bool noSelection = !currentSelection.HasValue;
        if (ImGui.Selectable(allLabel, noSelection))
        {
            currentSelection = null;
        }
        if (noSelection)
        {
            ImGui.SetItemDefaultFocus();
        }

        var comparer = EqualityComparer<T>.Default;
        foreach (var option in options)
        {
            bool selected = currentSelection.HasValue && comparer.Equals(currentSelection.Value, option);
            if (ImGui.Selectable(option.ToString(), selected))
            {
                currentSelection = option;
            }
            if (selected)
            {
                ImGui.SetItemDefaultFocus();
            }
        }

        ImGui.EndCombo();
    }

    private static void DrawStringFilterCombo(
        string label,
        ref string currentSelection,
        IEnumerable<string> options,
        string allLabel)
    {
        var displayLabel = string.IsNullOrEmpty(currentSelection) || string.Equals(currentSelection, allLabel, StringComparison.Ordinal)
            ? allLabel
            : currentSelection;
        if (!ImGui.BeginCombo(label, displayLabel))
        {
            return;
        }

        bool allSelected = string.Equals(currentSelection, allLabel, StringComparison.Ordinal);
        if (ImGui.Selectable(allLabel, allSelected))
        {
            currentSelection = allLabel;
        }
        if (allSelected)
        {
            ImGui.SetItemDefaultFocus();
        }

        foreach (var option in options)
        {
            bool selected = string.Equals(currentSelection, option, StringComparison.OrdinalIgnoreCase);
            if (ImGui.Selectable(option, selected))
            {
                currentSelection = option;
            }
            if (selected)
            {
                ImGui.SetItemDefaultFocus();
            }
        }

        ImGui.EndCombo();
    }

    private void DrawSummaryCell(
        FontAwesomeIcon icon,
        Vector4 iconColor,
        string mainText,
        string subText,
        Vector4 subColor,
        float scale,
        string? extraText = null,
        Vector4? extraColor = null,
        string? tooltip = null)
    {
        ImGui.TableNextColumn();
        var spacing = new Vector2(6f * scale, 2f * scale);
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, spacing))
        {
            ImGui.BeginGroup();
            _uiSharedService.IconText(icon, iconColor);
            ImGui.SameLine(0f, 4f * scale);
            using (ImRaii.PushColor(ImGuiCol.Text, iconColor))
            {
                ImGui.TextUnformatted(mainText);
            }
            using (ImRaii.PushColor(ImGuiCol.Text, subColor))
            {
                ImGui.TextUnformatted(subText);
            }
            if (!string.IsNullOrWhiteSpace(extraText))
            {
                ImGui.SameLine(0f, 4f * scale);
                using (ImRaii.PushColor(ImGuiCol.Text, extraColor ?? subColor))
                {
                    ImGui.TextUnformatted(extraText);
                }
            }
            ImGui.EndGroup();
        }

        if (!string.IsNullOrWhiteSpace(tooltip) && ImGui.IsItemHovered())
        {
            UiSharedService.DrawLightlessTooltipText(tooltip);
        }
    }

    private static void DrawPanelBox(string id, Vector4 background, Vector4 border, float rounding, Vector2 padding, Action content)
    {
        using (ImRaii.PushId(id))
        {
            var startPos = ImGui.GetCursorScreenPos();
            var availableWidth = ImGui.GetContentRegionAvail().X;
            var drawList = ImGui.GetWindowDrawList();

            drawList.ChannelsSplit(2);
            drawList.ChannelsSetCurrent(1);

            using (ImRaii.Group())
            {
                ImGui.Dummy(new Vector2(0f, padding.Y));
                ImGui.Indent(padding.X);
                content();
                ImGui.Unindent(padding.X);
                ImGui.Dummy(new Vector2(0f, padding.Y));
            }

            var rectMin = startPos;
            var rectMax = new Vector2(startPos.X + availableWidth, ImGui.GetItemRectMax().Y);
            var borderThickness = MathF.Max(1f, ImGui.GetStyle().ChildBorderSize);

            drawList.ChannelsSetCurrent(0);
            drawList.AddRectFilled(rectMin, rectMax, UiSharedService.Color(background), rounding);
            drawList.AddRect(rectMin, rectMax, UiSharedService.Color(border), rounding, ImDrawFlags.None, borderThickness);
            drawList.ChannelsMerge();
        }
    }

    private void DrawModelWorkspace(CharacterAnalysisView.FileGroup modelGroup)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGuiHelpers.ScaledDummy(0);
        var accent = UIColors.Get("LightlessBlue");
        var baseItemSpacing = ImGui.GetStyle().ItemSpacing;
        var warningAccent = UIColors.Get("LightlessOrange");
        var config = _playerPerformanceConfig.Current;
        var showWarning = !_dismissedModelBatchWarning && config.ShowBatchModelDecimationWarning;
        var showResultSummary = !showWarning && _showModelBatchResultSummary && _modelBatchResultSummary != null;
        var sectionAvail = ImGui.GetContentRegionAvail().Y;
        var childHeight = MathF.Max(0f, sectionAvail - 2f * scale);
        var warningRectValid = false;

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, MathF.Max(1f, ImGui.GetStyle().ChildBorderSize)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(4f * scale, 2f * scale)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(12f * scale, 4f * scale)))
        using (var child = ImRaii.Child("modelFiles", new Vector2(-1f, childHeight), false))
        {
            if (child)
            {
                warningRectValid = true;
                using (ImRaii.Disabled(showWarning || showResultSummary))
                {
                    var modelTotals = modelGroup.Total;

                    var availableWidth = ImGui.GetContentRegionAvail().X;
                    var splitSpacingX = 4f * scale;
                    var spacingX = splitSpacingX;
                    var minDetailWidth = MinModelDetailPaneWidth * scale;
                    var maxDetailWidth = Math.Min(MaxModelDetailPaneWidth * scale, Math.Max(minDetailWidth, availableWidth - (360f * scale) - spacingX));
                    var minTableWidth = 360f * scale;

                    var detailWidth = Math.Clamp(_modelDetailPaneWidth, minDetailWidth, maxDetailWidth);
                    var tableWidth = availableWidth - detailWidth - spacingX;
                    if (tableWidth < minTableWidth)
                    {
                        detailWidth = Math.Max(0f, availableWidth - minTableWidth - spacingX);
                        tableWidth = availableWidth - detailWidth - spacingX;
                        if (tableWidth <= 0f)
                        {
                            tableWidth = availableWidth;
                            detailWidth = 0f;
                        }
                    }
                    if (detailWidth > 0f)
                    {
                        _modelDetailPaneWidth = detailWidth;
                    }

                    ImGui.BeginGroup();
                    using (var leftChild = ImRaii.Child("modelMainPane", new Vector2(detailWidth > 0f ? tableWidth : -1f, 0f), false))
                    {
                        if (leftChild)
                        {
                            var badgeBg = new Vector4(accent.X, accent.Y, accent.Z, 0.18f);
                            var badgeBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.35f);
                            var summaryHeight = MathF.Max(ImGui.GetTextLineHeightWithSpacing() * 2.6f, 36f * scale);
                            var summaryWidth = MathF.Min(520f * scale, ImGui.GetContentRegionAvail().X);
                            using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f * scale))
                            using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, MathF.Max(1f, ImGui.GetStyle().ChildBorderSize)))
                            using (ImRaii.PushColor(ImGuiCol.ChildBg, UiSharedService.Color(badgeBg)))
                            using (ImRaii.PushColor(ImGuiCol.Border, UiSharedService.Color(badgeBorder)))
                            using (var summaryChild = ImRaii.Child("modelSummary", new Vector2(summaryWidth, summaryHeight), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
                            {
                                if (summaryChild)
                                {
                                    var infoColor = ImGuiColors.DalamudGrey;
                                    var countColor = UIColors.Get("LightlessBlue");
                                    var actualColor = ImGuiColors.DalamudGrey;
                                    var compressedColor = UIColors.Get("LightlessYellow2");
                                    var triColor = UIColors.Get("LightlessPurple");

                                    using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10f * scale, 4f * scale)))
                                    using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(12f * scale, 2f * scale)))
                                    using (var summaryTable = ImRaii.Table("modelSummaryTable", 4,
                                               ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.PadOuterX | ImGuiTableFlags.NoHostExtendX,
                                               new Vector2(-1f, -1f)))
                                    {
                                        if (summaryTable)
                                        {
                                            ImGui.TableNextRow();
                                            DrawSummaryCell(FontAwesomeIcon.LayerGroup, countColor,
                                                modelTotals.Count.ToString("N0", CultureInfo.InvariantCulture),
                                                "Model files", infoColor, scale);
                                            DrawSummaryCell(FontAwesomeIcon.FileArchive, actualColor,
                                                UiSharedService.ByteToString(modelTotals.OriginalSize),
                                                "Actual size", infoColor, scale);
                                            DrawSummaryCell(FontAwesomeIcon.CompressArrowsAlt, compressedColor,
                                                UiSharedService.ByteToString(modelTotals.CompressedSize),
                                                "Compressed size", infoColor, scale);
                                            DrawSummaryCell(FontAwesomeIcon.ProjectDiagram, triColor,
                                                modelTotals.Triangles.ToString("N0", CultureInfo.InvariantCulture),
                                                "Triangles", infoColor, scale);
                                        }
                                    }
                                }
                            }

                            using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, baseItemSpacing))
                            {
                                DrawModelBatchPanel();
                                DrawModelBatchActions();
                            }

                            using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(4f * scale, 4f * scale)))
                            using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(18f * scale, 4f * scale)))
                            using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(4f * scale, 3f * scale)))
                            using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(6f * scale, 3f * scale)))
                            {
                                DrawTable(modelGroup);
                            }
                        }
                    }
                    ImGui.EndGroup();

                    if (detailWidth > 0f)
                    {
                        var leftMin = ImGui.GetItemRectMin();
                        var leftMax = ImGui.GetItemRectMax();
                        var leftHeight = leftMax.Y - leftMin.Y;
                        var leftTopLocal = leftMin - ImGui.GetWindowPos();
                        var maxDetailResize = Math.Min(MaxModelDetailPaneWidth * scale, Math.Max(minDetailWidth, availableWidth - minTableWidth - spacingX));
                        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(splitSpacingX, ImGui.GetStyle().ItemSpacing.Y)))
                        {
                        DrawVerticalResizeHandle(
                            "##modelDetailSplitter",
                            leftTopLocal.Y,
                            leftHeight,
                            ref _modelDetailPaneWidth,
                            minDetailWidth,
                            maxDetailResize,
                            out _,
                            invert: true,
                            splitterWidthOverride: TextureDetailSplitterWidth);
                        }

                        ImGui.BeginGroup();
                        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 5f * scale))
                        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, MathF.Max(1f, ImGui.GetStyle().ChildBorderSize)))
                        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(4f * scale, 4f * scale)))
                        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(12f * scale, 4f * scale)))
                        using (var detailChild = ImRaii.Child("modelDetailPane", new Vector2(detailWidth, 0f), true))
                        {
                            if (detailChild)
                            {
                                DrawModelDetailPane(modelGroup);
                            }
                        }
                        ImGui.EndGroup();
                    }
                }
            }
        }

        if (showWarning && warningRectValid)
        {
            if (!_modelBatchWarningPendingInitialized)
            {
                _modelBatchWarningNeverShowPending = !config.ShowBatchModelDecimationWarning;
                _modelBatchWarningPendingInitialized = true;
            }

            DrawModelBatchWarningOverlay(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), config, warningAccent);
        }
        else if (showResultSummary && warningRectValid)
        {
            _modelBatchWarningPendingInitialized = false;
            DrawModelBatchResultOverlay(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), _modelBatchResultSummary!, warningAccent);
        }
        else
        {
            _modelBatchWarningPendingInitialized = false;
        }
    }

    private void DrawOtherFileWorkspace(IReadOnlyList<CharacterAnalysisView.FileGroup> otherFileGroups)
    {
        if (otherFileGroups.Count == 0)
        {
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;

        ImGuiHelpers.ScaledDummy(8);
        var accent = UIColors.Get("LightlessBlue");
        var sectionAvail = ImGui.GetContentRegionAvail().Y;
        var activeGroup = otherFileGroups[0];

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, MathF.Max(1f, ImGui.GetStyle().ChildBorderSize)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12f * scale, 6f * scale)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(12f * scale, 4f * scale)))
        using (var child = ImRaii.Child("otherFileTypes", new Vector2(-1f, sectionAvail - (SelectedFilePanelLogicalHeight * scale) - 12f * scale), true))
        {
            if (child)
            {
                UiSharedService.ColorText("Other file types", UIColors.Get("LightlessPurple"));
                ImGuiHelpers.ScaledDummy(4);

                using var tabBar = ImRaii.TabBar("otherFileTabs", ImGuiTabBarFlags.NoCloseWithMiddleMouseButton);
                if (!tabBar)
                    return;

                foreach (var fileGroup in otherFileGroups)
                {
                    var totals = fileGroup.Total;
                    var requiresCompute = totals.HasPendingSizes;
                    using var tabCol = ImRaii.PushColor(ImGuiCol.Tab, UiSharedService.Color(UIColors.Get("LightlessYellow")), requiresCompute);
                    var textCol = ImRaii.PushColor(ImGuiCol.Text, UiSharedService.Color(new Vector4(0, 0, 0, 1)),
                        requiresCompute && !string.Equals(_selectedFileTypeTab, fileGroup.Key, StringComparison.Ordinal));
                    using var tabItem = ImRaii.TabItem(fileGroup.TabLabel);
                    textCol.Dispose();

                    if (!tabItem)
                        continue;

                    activeGroup = fileGroup;

                    if (!string.Equals(_selectedFileTypeTab, fileGroup.Key, StringComparison.Ordinal))
                    {
                        _selectedFileTypeTab = fileGroup.Key;
                        _selectedFileKey = string.Empty;
                    }

                    var badgeBg = new Vector4(accent.X, accent.Y, accent.Z, 0.18f);
                    var badgeBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.35f);
                    var summaryHeight = MathF.Max(ImGui.GetTextLineHeightWithSpacing() * 2.6f, 36f * scale);
                    var summaryWidth = MathF.Min(420f * scale, ImGui.GetContentRegionAvail().X);
                    using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f * scale))
                    using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, MathF.Max(1f, ImGui.GetStyle().ChildBorderSize)))
                    using (ImRaii.PushColor(ImGuiCol.ChildBg, UiSharedService.Color(badgeBg)))
                    using (ImRaii.PushColor(ImGuiCol.Border, UiSharedService.Color(badgeBorder)))
                    using (var summaryChild = ImRaii.Child($"otherFileSummary##{fileGroup.Key}", new Vector2(summaryWidth, summaryHeight), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
                    {
                        if (summaryChild)
                        {
                            var infoColor = ImGuiColors.DalamudGrey;
                            var countColor = UIColors.Get("LightlessBlue");
                            var actualColor = ImGuiColors.DalamudGrey;
                            var compressedColor = UIColors.Get("LightlessYellow2");

                            using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10f * scale, 4f * scale)))
                            using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(12f * scale, 2f * scale)))
                            {
                                using var summaryTable = ImRaii.Table("otherFileSummaryTable", 3,
                                    ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.PadOuterX | ImGuiTableFlags.NoHostExtendX,
                                    new Vector2(-1f, -1f));
                                if (summaryTable)
                                {
                                    ImGui.TableNextRow();
                                    DrawSummaryCell(FontAwesomeIcon.LayerGroup, countColor,
                                        totals.Count.ToString("N0", CultureInfo.InvariantCulture),
                                        $"{fileGroup.Key} files", infoColor, scale);
                                    DrawSummaryCell(FontAwesomeIcon.FileArchive, actualColor,
                                        UiSharedService.ByteToString(totals.OriginalSize),
                                        "Actual size", infoColor, scale);
                                    DrawSummaryCell(FontAwesomeIcon.CompressArrowsAlt, compressedColor,
                                        UiSharedService.ByteToString(totals.CompressedSize),
                                        "Compressed size", infoColor, scale);
                                }
                            }
                        }
                    }

                    using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12f * scale, 6f * scale)))
                    using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(18f * scale, 4f * scale)))
                    using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(4f * scale, 3f * scale)))
                    using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(6f * scale, 3f * scale)))
                    {
                        DrawTable(fileGroup);
                    }

                }
            }
        }

        DrawSelectedFileDetails(activeGroup);
    }

    private void DrawModelBatchPanel()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var config = _playerPerformanceConfig.Current;
        var accent = UIColors.Get("LightlessOrange");
        var panelBg = new Vector4(accent.X, accent.Y, accent.Z, 0.12f);
        var panelBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.35f);

        DrawPanelBox("model-batch-panel", panelBg, panelBorder, 6f * scale, new Vector2(10f * scale, 6f * scale), () =>
        {
            using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(12f * scale, 4f * scale)))
            {
                _uiSharedService.IconText(FontAwesomeIcon.ProjectDiagram, accent);
                ImGui.SameLine(0f, 6f * scale);
                UiSharedService.ColorText("Batch decimation", accent);
            }

            UiSharedService.TextWrapped("Mark models in the table to add them to the decimation queue. Settings here apply only to batch decimation.");

            if (_modelDecimationFailed)
            {
                UiSharedService.ColorTextWrapped("Model decimation failed. Check logs for details.", UIColors.Get("DimRed"));
            }

            ImGuiHelpers.ScaledDummy(4);

            using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(6f * scale, 2f * scale)))
            using (var settingsTable = ImRaii.Table("modelBatchSettings", 2,
                       ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoBordersInBody))
            {
                if (settingsTable)
                {
                    ImGui.TableSetupColumn("Label", ImGuiTableColumnFlags.WidthFixed, 220f * scale);
                    ImGui.TableSetupColumn("Control", ImGuiTableColumnFlags.WidthStretch);

                    ImGui.TableNextRow();
                    ImGui.TableSetColumnIndex(0);
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted("Target triangle ratio");
                    var defaultTargetPercent = (float)(ModelDecimationDefaults.BatchTargetRatio * 100.0);
                    UiSharedService.AttachToolTip($"Percentage of triangles to keep after decimation. Default: {defaultTargetPercent:0}%.\nRight-click to reset.");

                    ImGui.TableSetColumnIndex(1);
                    var targetPercent = (float)(config.BatchModelDecimationTargetRatio * 100.0);
                    var clampedPercent = Math.Clamp(targetPercent, 1f, 99f);
                    if (Math.Abs(clampedPercent - targetPercent) > float.Epsilon)
                    {
                        config.BatchModelDecimationTargetRatio = clampedPercent / 100.0;
                        _playerPerformanceConfig.Save();
                        targetPercent = clampedPercent;
                    }

                    ImGui.SetNextItemWidth(220f * scale);
                    if (ImGui.SliderFloat("##batch-decimation-target", ref targetPercent, 1f, 99f, "%.0f%%"))
                    {
                        config.BatchModelDecimationTargetRatio = Math.Clamp(targetPercent / 100f, 0.01f, 0.99f);
                        _playerPerformanceConfig.Save();
                    }
                    if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
                    {
                        config.BatchModelDecimationTargetRatio = ModelDecimationDefaults.BatchTargetRatio;
                        _playerPerformanceConfig.Save();
                    }

                    ImGui.TableNextRow();
                    ImGui.TableSetColumnIndex(0);
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted("Avoid body intersection");
                    UiSharedService.AttachToolTip($"Uses the body mesh as a collision guard to reduce clothing clipping. Slower and may reduce decimation. Default: {(ModelDecimationDefaults.BatchAvoidBodyIntersection ? "On" : "Off")}.\nRight-click to reset.");

                    ImGui.TableSetColumnIndex(1);
                    var avoidBodyIntersection = config.BatchModelDecimationAvoidBodyIntersection;
                    if (UiSharedService.CheckboxWithBorder("##batch-decimation-body-collision", ref avoidBodyIntersection, accent, 1.5f))
                    {
                        config.BatchModelDecimationAvoidBodyIntersection = avoidBodyIntersection;
                        _playerPerformanceConfig.Save();
                    }
                    if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
                    {
                        config.BatchModelDecimationAvoidBodyIntersection = ModelDecimationDefaults.BatchAvoidBodyIntersection;
                        _playerPerformanceConfig.Save();
                    }
                }
            }

            ImGuiHelpers.ScaledDummy(4);
        });
    }

    private void DrawModelBatchWarningOverlay(Vector2 panelMin, Vector2 panelMax, PlayerPerformanceConfig config, Vector4 accent)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var overlaySize = panelMax - panelMin;

        if (overlaySize.X <= 0f || overlaySize.Y <= 0f)
        {
            return;
        }

        var previousCursor = ImGui.GetCursorPos();
        var windowPos = ImGui.GetWindowPos();
        ImGui.SetCursorPos(panelMin - windowPos);

        var bgColor = ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg];
        bgColor.W = 0.9f;

        var overlayFlags = ImGuiWindowFlags.NoScrollbar
                           | ImGuiWindowFlags.NoScrollWithMouse
                           | ImGuiWindowFlags.NoSavedSettings;

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 0f))
        using (ImRaii.PushColor(ImGuiCol.Border, Vector4.Zero))
        using (ImRaii.PushColor(ImGuiCol.ChildBg, bgColor))
        using (var overlay = ImRaii.Child("##model_decimation_warning_overlay", overlaySize, false, overlayFlags))
        {
            if (overlay)
            {
                var contentMin = ImGui.GetWindowContentRegionMin();
                var contentMax = ImGui.GetWindowContentRegionMax();
                var contentSize = contentMax - contentMin;
                var text = "Model decimation is a destructive process but the algorithm was built with multiple safety features to avoid damage to the mesh and prevent clipping.\nIt is advised to back up your important mods or models/meshes before running decimation as it's not recoverable.";
                var cardWidth = MathF.Min(520f * scale, contentSize.X - (32f * scale));
                cardWidth = MathF.Max(cardWidth, 320f * scale);
                var cardPadding = new Vector2(12f * scale, 10f * scale);
                var wrapWidth = cardWidth - (cardPadding.X * 2f);
                var textSize = ImGui.CalcTextSize(text, false, wrapWidth);
                var headerHeight = ImGui.GetTextLineHeightWithSpacing();
                var rowHeight = MathF.Max(ImGui.GetFrameHeight(), headerHeight);
                var buttonHeight = ImGui.GetFrameHeight();
                var mediumGap = 6f * scale;
                var headerGap = 4f * scale;
                var cardHeight = (cardPadding.Y * 2f)
                    + headerHeight
                    + headerGap
                    + textSize.Y
                    + mediumGap
                    + rowHeight
                    + mediumGap
                    + buttonHeight;

                var cardMin = new Vector2(
                    contentMin.X + Math.Max(0f, (contentSize.X - cardWidth) * 0.5f),
                    contentMin.Y + Math.Max(0f, (contentSize.Y - cardHeight) * 0.5f));
                var cardMax = cardMin + new Vector2(cardWidth, cardHeight);
                var cardMinScreen = ImGui.GetWindowPos() + cardMin;
                var cardMaxScreen = ImGui.GetWindowPos() + cardMax;

                var drawList = ImGui.GetWindowDrawList();
                var cardBg = new Vector4(accent.X, accent.Y, accent.Z, 0.24f);
                var cardBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.6f);
                drawList.AddRectFilled(cardMinScreen, cardMaxScreen, UiSharedService.Color(cardBg), 6f * scale);
                drawList.AddRect(cardMinScreen, cardMaxScreen, UiSharedService.Color(cardBorder), 6f * scale);

                var baseX = cardMin.X + cardPadding.X;
                var currentY = cardMin.Y + cardPadding.Y;

                ImGui.SetCursorPos(new Vector2(baseX, currentY));
                var warningColor = UIColors.Get("LightlessYellow");
                _uiSharedService.IconText(FontAwesomeIcon.ExclamationTriangle, warningColor);
                ImGui.SameLine(0f, 6f * scale);
                UiSharedService.ColorText("Model Decimation", warningColor);

                currentY += headerHeight + headerGap;
                ImGui.SetCursorPos(new Vector2(baseX, currentY));
                using (ImRaiiScope.TextWrapPos(baseX + wrapWidth))
                {
                    ImGui.TextUnformatted(text);
                }

                currentY += textSize.Y + mediumGap;
                ImGui.SetCursorPos(new Vector2(baseX, currentY));

                var neverShowAgain = _modelBatchWarningNeverShowPending;
                if (UiSharedService.CheckboxWithBorder("##batch-decimation-warning-never", ref neverShowAgain, accent, 1.5f))
                {
                    _modelBatchWarningNeverShowPending = neverShowAgain;
                }
                ImGui.SameLine(0f, 6f * scale);
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("Never show again");

                currentY += rowHeight + mediumGap;
                var buttonWidth = 200f * scale;
                var buttonX = cardMin.X + Math.Max(0f, (cardWidth - buttonWidth) * 0.5f);
                ImGui.SetCursorPos(new Vector2(buttonX, currentY));
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Check, "I understand", buttonWidth, center: true))
                {
                    config.ShowBatchModelDecimationWarning = !_modelBatchWarningNeverShowPending;
                    _playerPerformanceConfig.Save();
                    _dismissedModelBatchWarning = true;
                }
            }
        }

        ImGui.SetCursorPos(previousCursor);
    }

    private void DrawModelBatchResultOverlay(Vector2 panelMin, Vector2 panelMax, ModelBatchResultSummary summary, Vector4 accent)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var overlaySize = panelMax - panelMin;

        if (overlaySize.X <= 0f || overlaySize.Y <= 0f)
        {
            return;
        }

        var previousCursor = ImGui.GetCursorPos();
        var windowPos = ImGui.GetWindowPos();
        ImGui.SetCursorPos(panelMin - windowPos);

        var bgColor = ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg];
        bgColor.W = 0.9f;

        var overlayFlags = ImGuiWindowFlags.NoScrollbar
                           | ImGuiWindowFlags.NoScrollWithMouse
                           | ImGuiWindowFlags.NoSavedSettings;

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 0f))
        using (ImRaii.PushColor(ImGuiCol.Border, Vector4.Zero))
        using (ImRaii.PushColor(ImGuiCol.ChildBg, bgColor))
        using (var overlay = ImRaii.Child("##model_decimation_result_overlay", overlaySize, false, overlayFlags))
        {
            if (overlay)
            {
                var contentMin = ImGui.GetWindowContentRegionMin();
                var contentMax = ImGui.GetWindowContentRegionMax();
                var contentSize = contentMax - contentMin;
                var cardWidth = MathF.Min(560f * scale, contentSize.X - (32f * scale));
                cardWidth = MathF.Max(cardWidth, 360f * scale);

                var resultRowCount = summary.Entries.Count;
                var summarySectionHeight = 120f * scale;
                var preferredResultSectionHeight = resultRowCount > 0 ? 170f * scale : 0f;
                var baseCardHeight = 154f * scale + summarySectionHeight;
                var extraHeight = preferredResultSectionHeight > 0f ? preferredResultSectionHeight + (8f * scale) : 0f;
                var maxCardHeight = MathF.Max(220f * scale, contentSize.Y - (24f * scale));
                var cardHeight = MathF.Min(maxCardHeight, baseCardHeight + extraHeight);

                var cardPos = new Vector2(
                    contentMin.X + Math.Max(0f, (contentSize.X - cardWidth) * 0.5f),
                    contentMin.Y + Math.Max(0f, (contentSize.Y - cardHeight) * 0.5f));

                var cardBg = new Vector4(accent.X, accent.Y, accent.Z, 0.24f);
                var cardBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.6f);

                ImGui.SetCursorPos(cardPos);
                using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f * scale))
                using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, MathF.Max(1f, ImGui.GetStyle().ChildBorderSize)))
                using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12f * scale, 10f * scale)))
                using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(10f * scale, 6f * scale)))
                using (ImRaii.PushColor(ImGuiCol.ChildBg, UiSharedService.Color(cardBg)))
                using (ImRaii.PushColor(ImGuiCol.Border, UiSharedService.Color(cardBorder)))
                using (var card = ImRaii.Child("##model_decimation_result_card", new Vector2(cardWidth, cardHeight), true, ImGuiWindowFlags.NoSavedSettings))
                {
                    if (card)
                    {
                        var titleColor = summary.BatchFailed || summary.FailedCount > 0
                        ? UIColors.Get("DimRed")
                        : summary.ReducedCount > 0
                            ? UIColors.Get("LightlessGreen")
                            : UIColors.Get("LightlessYellow");
                    var removedTriangles = Math.Max(0L, summary.TrianglesBefore - summary.TrianglesAfter);
                    var sizeDelta = summary.SizeBefore - summary.SizeAfter;
                    var sizeMagnitude = Math.Abs(sizeDelta);
                    var sizeLabel = sizeDelta >= 0 ? "saved" : "overhead";
                    var removedPercent = summary.TrianglesBefore > 0
                        ? (removedTriangles * 100d) / summary.TrianglesBefore
                        : 0d;
                    var title = summary.WasCancelled
                        ? "Batch decimation cancelled"
                        : summary.BatchFailed
                            ? "Batch decimation failed"
                            : "Batch decimation complete";

                    _uiSharedService.IconText(FontAwesomeIcon.ProjectDiagram, titleColor);
                    ImGui.SameLine(0f, 6f * scale);
                    UiSharedService.ColorText(title, titleColor);

                    var sectionBg = new Vector4(0f, 0f, 0f, 0.26f);
                    var sectionBorder = new Vector4(1f, 1f, 1f, 0.18f);
                    var sectionFlags = ImGuiWindowFlags.NoSavedSettings
                                     | ImGuiWindowFlags.NoScrollbar
                                     | ImGuiWindowFlags.NoScrollWithMouse;

                    using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f * scale))
                    using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 1f))
                    using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10f * scale, 8f * scale)))
                    using (ImRaii.PushColor(ImGuiCol.ChildBg, UiSharedService.Color(sectionBg)))
                    using (ImRaii.PushColor(ImGuiCol.Border, UiSharedService.Color(sectionBorder)))
                    using (var summaryCard = ImRaii.Child("##model_batch_result_summary_card", new Vector2(-1f, summarySectionHeight), true, sectionFlags))
                    {
                        if (summaryCard)
                        {
                            using (var statsTable = ImRaii.Table(
                                       "modelBatchResultStats",
                                       4,
                                       ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.NoHostExtendX))
                            {
                                if (statsTable)
                                {
                                    DrawModelBatchResultStat(
                                        summary.ProcessedCount.ToString(CultureInfo.InvariantCulture),
                                        summary.WasCancelled ? "Processed" : "Selected",
                                        UIColors.Get("LightlessBlue"));
                                    DrawModelBatchResultStat(
                                        summary.ReducedCount.ToString(CultureInfo.InvariantCulture),
                                        "Reduced",
                                        UIColors.Get("LightlessGreen"));
                                    DrawModelBatchResultStat(
                                        summary.UnchangedCount.ToString(CultureInfo.InvariantCulture),
                                        "Unchanged",
                                        UIColors.Get("LightlessYellow"));
                                    DrawModelBatchResultStat(
                                        summary.FailedCount.ToString(CultureInfo.InvariantCulture),
                                        "Failed",
                                        summary.FailedCount > 0 ? UIColors.Get("DimRed") : ImGuiColors.DalamudGrey);
                                }
                            }

                            ImGui.Separator();
                            UiSharedService.TextWrapped(
                                $"Triangles: {summary.TrianglesBefore:N0} -> {summary.TrianglesAfter:N0} ({removedTriangles:N0} removed, {removedPercent:0.#}% removed)");
                            UiSharedService.TextWrapped(
                                $"File size: {UiSharedService.ByteToString(summary.SizeBefore)} -> {UiSharedService.ByteToString(summary.SizeAfter)} ({UiSharedService.ByteToString(sizeMagnitude)} {sizeLabel})");
                        }
                    }

                    if (summary.Entries.Count > 0)
                    {
                        var buttonAreaHeight = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.Y + (6f * scale);
                        var resultSectionHeight = MathF.Max(96f * scale, ImGui.GetContentRegionAvail().Y - buttonAreaHeight);

                        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f * scale))
                        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 1f))
                        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10f * scale, 8f * scale)))
                        using (ImRaii.PushColor(ImGuiCol.ChildBg, UiSharedService.Color(sectionBg)))
                        using (ImRaii.PushColor(ImGuiCol.Border, UiSharedService.Color(sectionBorder)))
                        using (var resultCard = ImRaii.Child("##model_batch_result_table_card", new Vector2(-1f, resultSectionHeight), true, sectionFlags))
                        {
                            if (resultCard)
                            {
                                using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
                                {
                                    ImGui.TextUnformatted("Per model results");
                                }

                                var resultTableHeight = Math.Max(0f, ImGui.GetContentRegionAvail().Y);
                                using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(6f * scale, 4f * scale)))
                                using (var resultTable = ImRaii.Table(
                                           "modelBatchResultRows",
                                           3,
                                           ImGuiTableFlags.RowBg
                                           | ImGuiTableFlags.BordersInnerH
                                           | ImGuiTableFlags.BordersInnerV
                                           | ImGuiTableFlags.SizingStretchProp
                                           | ImGuiTableFlags.ScrollY
                                           | ImGuiTableFlags.NoSavedSettings,
                                           new Vector2(-1f, resultTableHeight)))
                                {
                                    if (resultTable)
                                    {
                                        ImGui.TableSetupColumn("Model", ImGuiTableColumnFlags.WidthStretch, 0.58f);
                                        ImGui.TableSetupColumn("State", ImGuiTableColumnFlags.WidthFixed, 100f * scale);
                                        ImGui.TableSetupColumn("Triangles", ImGuiTableColumnFlags.WidthStretch, 0.42f);
                                        ImGui.TableHeadersRow();

                                        foreach (var resultEntry in summary.Entries)
                                        {
                                            var (stateText, stateColor) = GetModelBatchResultStateStyle(resultEntry.State);

                                            ImGui.TableNextRow();

                                            ImGui.TableNextColumn();
                                            ImGui.TextUnformatted(resultEntry.Label);

                                            ImGui.TableNextColumn();
                                            using (ImRaii.PushColor(ImGuiCol.Text, stateColor))
                                            {
                                                ImGui.TextUnformatted(stateText);
                                            }

                                            ImGui.TableNextColumn();
                                            ImGui.TextUnformatted($"{resultEntry.TrianglesBefore:N0} -> {resultEntry.TrianglesAfter:N0}");
                                        }
                                    }
                                }
                            }
                        }
                    }

                    ImGuiHelpers.ScaledDummy(2);
                    var buttonWidth = 180f * scale;
                    var buttonX = Math.Max(0f, (ImGui.GetContentRegionAvail().X - buttonWidth) * 0.5f);
                    ImGui.SetCursorPosX(ImGui.GetCursorPosX() + buttonX);
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Check, "Close", buttonWidth, center: true))
                        {
                            _showModelBatchResultSummary = false;
                        }
                    }
                }
            }
        }

        ImGui.SetCursorPos(previousCursor);

        void DrawModelBatchResultStat(string value, string label, Vector4 valueColor)
        {
            ImGui.TableNextColumn();
            using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(4f * scale, 2f * scale)))
            {
                using (ImRaii.PushColor(ImGuiCol.Text, valueColor))
                {
                    ImGui.TextUnformatted(value);
                }

                using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
                {
                    ImGui.TextUnformatted(label);
                }
            }
        }
    }

    private static (string Label, Vector4 Color) GetModelBatchResultStateStyle(ModelBatchResultState state)
        => state switch
        {
            ModelBatchResultState.Reduced => ("Reduced", UIColors.Get("LightlessGreen")),
            ModelBatchResultState.Failed => ("Failed", UIColors.Get("DimRed")),
            _ => ("Unchanged", UIColors.Get("LightlessYellow")),
        };

    private void DrawModelBatchActions()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var selectionCount = _selectedModelKeys.Count;
        var decimationRunning = _modelDecimationTask != null && !_modelDecimationTask.IsCompleted;

        using (ImRaii.Disabled(decimationRunning || selectionCount == 0))
        {
            var label = selectionCount > 0 ? $"Decimate {selectionCount} selected" : "Decimate selected";
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.ProjectDiagram, label, 220f * scale))
            {
                StartModelDecimationBatch();
            }
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(decimationRunning || _selectedModelKeys.Count == 0))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Broom, "Clear marks", 160f * scale))
            {
                _selectedModelKeys.Clear();
            }
        }

        if (decimationRunning)
        {
            ImGui.SameLine();
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.StopCircle, "Cancel", 120f * scale))
            {
                _modelDecimationCts.Cancel();
            }
        }

        ImGui.SameLine();
        var searchWidth = 220f * scale;
        var searchStartX = ImGui.GetCursorPosX();
        var searchAvail = ImGui.GetContentRegionAvail().X;
        var searchX = searchStartX + Math.Max(0f, searchAvail - searchWidth);
        ImGui.SetCursorPosX(searchX);
        ImGui.SetNextItemWidth(searchWidth);
        var search = _modelSearch;
        if (ImGui.InputTextWithHint("##model-search", "Search models...", ref search, 128))
        {
            _modelSearch = search;
        }
        UiSharedService.AttachToolTip("Filter model rows by name, hash, or path.");

        if (decimationRunning)
        {
            var total = Math.Max(_modelDecimationTotalJobs, 1);
            var completed = Math.Clamp(_modelDecimationCurrentProgress, 0, total);
            var progress = (float)completed / total;
            var label = string.IsNullOrEmpty(_modelDecimationCurrentHash)
                ? $"{completed}/{total}"
                : $"{completed}/{total} • {_modelDecimationCurrentHash}";
            ImGui.ProgressBar(progress, new Vector2(-1f, 0f), label);
        }
    }

    private void DrawModelDetailPane(CharacterAnalysisView.FileGroup modelGroup)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var selected = modelGroup.Find(_selectedFileKey);

        UiSharedService.ColorText("Model Details", UIColors.Get("LightlessPurple"));
        if (selected != null)
        {
            var sourcePath = selected.FilePaths.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                ImGui.SameLine();
                ImGui.TextUnformatted(Path.GetFileName(sourcePath));
                UiSharedService.AttachToolTip("Source file: " + sourcePath);
            }
        }
        ImGui.Separator();

        if (selected == null)
        {
            UiSharedService.ColorText("Select a model to view details.", ImGuiColors.DalamudGrey);
            return;
        }

        using (ImRaii.Child("modelDetailInfo", new Vector2(-1f, 0f), true, ImGuiWindowFlags.AlwaysVerticalScrollbar))
        {
            var labelColor = ImGuiColors.DalamudGrey;
            using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(6f * scale, 2f * scale)))
            {
                var metaFlags = ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.PadOuterX;
                if (ImGui.BeginTable("modelMetaOverview", 2, metaFlags))
                {
                    MetaRow(FontAwesomeIcon.Cube, "Object", _selectedObjectTab.ToString());
                    MetaRow(FontAwesomeIcon.Fingerprint, "Hash", selected.Hash, UIColors.Get("LightlessBlue"));

                    var pendingColor = selected.IsComputed ? (Vector4?)null : UIColors.Get("LightlessYellow");
                    var triangleLabel = selected.Triangles > 0
                        ? selected.Triangles.ToString("N0", CultureInfo.InvariantCulture)
                        : "Pending";
                    MetaRow(FontAwesomeIcon.ProjectDiagram, "Triangles", triangleLabel, pendingColor);

                    var originalLabel = selected.IsComputed
                        ? UiSharedService.ByteToString(selected.OriginalSize)
                        : "Pending";
                    var compressedLabel = selected.IsComputed
                        ? UiSharedService.ByteToString(selected.CompressedSize)
                        : "Pending";
                    MetaRow(FontAwesomeIcon.Database, "Original", originalLabel, pendingColor);
                    MetaRow(FontAwesomeIcon.CompressArrowsAlt, "Compressed", compressedLabel, pendingColor);

                    ImGui.EndTable();
                }
            }

            ImGuiHelpers.ScaledDummy(4);

            if (selected.IsComputed)
            {
                var savedBytes = selected.OriginalSize - selected.CompressedSize;
                var savedMagnitude = Math.Abs(savedBytes);
                var savedColor = savedBytes > 0 ? UIColors.Get("LightlessGreen")
                    : savedBytes < 0 ? UIColors.Get("DimRed")
                    : ImGuiColors.DalamudGrey;
                var savedLabel = savedBytes > 0 ? "Saved" : savedBytes < 0 ? "Over" : "Delta";
                var savedPercent = selected.OriginalSize > 0 && savedMagnitude > 0
                    ? $"{savedMagnitude * 100d / selected.OriginalSize:0.#}%"
                    : null;

                using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(6f * scale, 2f * scale)))
                {
                    var statFlags = ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.PadOuterX;
                    if (ImGui.BeginTable("modelSizeSummary", 3, statFlags))
                    {
                        ImGui.TableNextRow();
                        StatCell(FontAwesomeIcon.Database, ImGuiColors.DalamudGrey, UiSharedService.ByteToString(selected.OriginalSize), "Original");
                        StatCell(FontAwesomeIcon.CompressArrowsAlt, UIColors.Get("LightlessYellow2"), UiSharedService.ByteToString(selected.CompressedSize), "Compressed");
                        StatCell(FontAwesomeIcon.ChartLine, savedColor, savedMagnitude > 0 ? UiSharedService.ByteToString(savedMagnitude) : "No change", savedLabel, savedPercent, savedColor);
                        ImGui.EndTable();
                    }
                }
            }
            else
            {
                UiSharedService.ColorTextWrapped("Size and triangle data are still being computed.", UIColors.Get("LightlessYellow"));
            }

            ImGuiHelpers.ScaledDummy(6);
            DrawPathList("File Paths", selected.FilePaths, "No file paths recorded.");
            DrawPathList("Game Paths", selected.GamePaths, "No game paths recorded.");

            void MetaRow(FontAwesomeIcon icon, string label, string value, Vector4? valueColor = null)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                _uiSharedService.IconText(icon, labelColor);
                ImGui.SameLine(0f, 4f * scale);
                using (ImRaii.PushColor(ImGuiCol.Text, labelColor))
                {
                    ImGui.TextUnformatted(label);
                }

                ImGui.TableNextColumn();
                if (valueColor.HasValue)
                {
                    using (ImRaii.PushColor(ImGuiCol.Text, valueColor.Value))
                    {
                        ImGui.TextUnformatted(value);
                    }
                }
                else
                {
                    ImGui.TextUnformatted(value);
                }
            }

            void StatCell(FontAwesomeIcon icon, Vector4 iconColor, string mainText, string caption, string? extra = null, Vector4? extraColor = null)
            {
                ImGui.TableNextColumn();
                _uiSharedService.IconText(icon, iconColor);
                ImGui.SameLine(0f, 4f * scale);
                using (ImRaii.PushColor(ImGuiCol.Text, iconColor))
                {
                    ImGui.TextUnformatted(mainText);
                }
                using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
                {
                    ImGui.TextUnformatted(caption);
                }
                if (!string.IsNullOrEmpty(extra))
                {
                    ImGui.SameLine(0f, 4f * scale);
                    using (ImRaii.PushColor(ImGuiCol.Text, extraColor ?? iconColor))
                    {
                        ImGui.TextUnformatted(extra);
                    }
                }
            }

            void DrawPathList(string title, IReadOnlyList<string> entries, string emptyMessage)
            {
                var count = entries.Count;
                using var headerDefault = ImRaii.PushColor(ImGuiCol.Header, UiSharedService.Color(new Vector4(0.15f, 0.15f, 0.18f, 0.95f)));
                using var headerHover = ImRaii.PushColor(ImGuiCol.HeaderHovered, UiSharedService.Color(new Vector4(0.2f, 0.2f, 0.25f, 1f)));
                using var headerActive = ImRaii.PushColor(ImGuiCol.HeaderActive, UiSharedService.Color(new Vector4(0.25f, 0.25f, 0.3f, 1f)));
                var label = $"{title} ({count})";
                if (!ImGui.CollapsingHeader(label, count == 0 ? ImGuiTreeNodeFlags.Leaf : ImGuiTreeNodeFlags.None))
                {
                    return;
                }

                if (count == 0)
                {
                    UiSharedService.ColorText(emptyMessage, ImGuiColors.DalamudGrey);
                    return;
                }

                var tableFlags = ImGuiTableFlags.PadOuterX | ImGuiTableFlags.NoHostExtendX | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.BordersOuter;
                if (ImGui.BeginTable($"{title}Table", 2, tableFlags))
                {
                    ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, 28f * scale);
                    ImGui.TableSetupColumn("Path", ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableHeadersRow();

                    for (int i = 0; i < entries.Count; i++)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted($"{i + 1}.");

                        ImGui.TableNextColumn();
                        var wrapPos = ImGui.GetCursorPosX() + ImGui.GetColumnWidth();
                        ImGui.PushTextWrapPos(wrapPos);
                        ImGui.TextUnformatted(entries[i]);
                        ImGui.PopTextWrapPos();
                    }

                    ImGui.EndTable();
                }
            }
        }
    }

    private void DrawSelectedFileDetails(CharacterAnalysisView.FileGroup? fileGroup)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var accent = UIColors.Get("LightlessBlue");
        var accentBg = new Vector4(accent.X, accent.Y, accent.Z, 0.12f);
        var accentBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.3f);

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 5f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, MathF.Max(1f, ImGui.GetStyle().ChildBorderSize)))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10f * scale, 6f * scale)))
        using (ImRaii.PushColor(ImGuiCol.ChildBg, UiSharedService.Color(accentBg)))
        using (ImRaii.PushColor(ImGuiCol.Border, UiSharedService.Color(accentBorder)))
        using (var child = ImRaii.Child("selectedFileDetails", new Vector2(-1f, SelectedFilePanelLogicalHeight * scale), true))
        {
            if (!child)
            {
                return;
            }

            if (fileGroup?.Find(_selectedFileKey) is not { } item)
            {
                UiSharedService.ColorText("Select a file row to view details.", ImGuiColors.DalamudGrey);
                return;
            }

            UiSharedService.ColorText("Selected file:", UIColors.Get("LightlessBlue"));
            ImGui.SameLine();
            UiSharedService.ColorText(item.Hash, UIColors.Get("LightlessYellow"));

            ImGuiHelpers.ScaledDummy(2);

            UiSharedService.ColorText("Local file path:", UIColors.Get("LightlessBlue"));
            ImGui.SameLine();
            UiSharedService.TextWrapped(item.FilePaths.FirstOrDefault() ?? "Unavailable");
            if (item.FilePaths.Count > 1)
            {
                ImGui.SameLine();
                ImGui.TextUnformatted($"(and {item.FilePaths.Count - 1} more)");
                ImGui.SameLine();
                _uiSharedService.IconText(FontAwesomeIcon.InfoCircle);
                UiSharedService.AttachToolTip(string.Join(Environment.NewLine, item.FilePaths.Skip(1)));
            }

            UiSharedService.ColorText("Used by game path:", UIColors.Get("LightlessBlue"));
            ImGui.SameLine();
            UiSharedService.TextWrapped(item.GamePaths.FirstOrDefault() ?? "Unavailable");
            if (item.GamePaths.Count > 1)
            {
                ImGui.SameLine();
                ImGui.TextUnformatted($"(and {item.GamePaths.Count - 1} more)");
                ImGui.SameLine();
                _uiSharedService.IconText(FontAwesomeIcon.InfoCircle);
                UiSharedService.AttachToolTip(string.Join(Environment.NewLine, item.GamePaths.Skip(1)));
            }
        }
    }

    private TextureRow? DrawTextureTable(TextureAnalysis.View view)
    {
        var rows = view.Rows;
        long totalOriginal = view.OriginalSize;
        long totalCompressed = view.CompressedSize;
        var scale = ImGuiHelpers.GlobalScale;
        if (rows.Count > 0)
        {
            var accent = UIColors.Get("LightlessBlue");
            var accentBg = new Vector4(accent.X, accent.Y, accent.Z, 0.14f);
            var accentBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.35f);
            var originalColor = ImGuiColors.DalamudGrey;
            var compressedColor = UIColors.Get("LightlessYellow2");
            var infoColor = ImGuiColors.DalamudGrey;
            var countLabel = rows.Count == 1 ? "Matching texture" : "Matching textures";
            var diff = totalOriginal - totalCompressed;
            var diffMagnitude = Math.Abs(diff);
            var diffColor = diff > 0 ? UIColors.Get("LightlessGreen")
                : diff < 0 ? UIColors.Get("DimRed")
                : ImGuiColors.DalamudGrey;
            var diffLabel = diff > 0 ? "Saved" : diff < 0 ? "Overhead" : "Lossless";
            var diffPercent = diffMagnitude > 0 && totalOriginal > 0
                ? ((diffMagnitude * 100d) / totalOriginal).ToString("0", CultureInfo.InvariantCulture) + "%"
                : null;

            using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f * scale))
            using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, MathF.Max(1f, ImGui.GetStyle().ChildBorderSize)))
            using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12f * scale, 6f * scale)))
            using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(18f * scale, 4f * scale)))
            using (ImRaii.PushColor(ImGuiCol.ChildBg, UiSharedService.Color(accentBg)))
            using (ImRaii.PushColor(ImGuiCol.Border, UiSharedService.Color(accentBorder)))
            {
                var lineHeight = ImGui.GetTextLineHeightWithSpacing();
                var summaryHeight = MathF.Max(lineHeight * 2.4f, ImGui.GetFrameHeightWithSpacing() * 2.2f);
                using (var summary = ImRaii.Child("textureCompressionSummary", new Vector2(-1f, summaryHeight), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
                {
                    if (summary)
                    {
                        using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(8f * scale, 4f * scale)))
                        {
                            using var summaryTable = ImRaii.Table("textureCompressionSummaryTable", 4,
                                ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.PadOuterX
                                | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.NoHostExtendX);
                            if (summaryTable)
                            {
                                ImGui.TableNextRow();
                                DrawSummaryStat(FontAwesomeIcon.Images, accent, $"{rows.Count:N0}", countLabel, infoColor);
                                DrawSummaryStat(FontAwesomeIcon.FileArchive, originalColor, UiSharedService.ByteToString(totalOriginal), "Original total", infoColor);
                                DrawSummaryStat(FontAwesomeIcon.CompressArrowsAlt, compressedColor, UiSharedService.ByteToString(totalCompressed), "Compressed total", infoColor);
                                DrawSummaryStat(
                                    FontAwesomeIcon.ChartLine,
                                    diffColor,
                                    diffMagnitude > 0 ? UiSharedService.ByteToString(diffMagnitude) : "No change",
                                    diffLabel,
                                    diffColor,
                                    diffPercent,
                                    diffColor);

                            }
                        }
                    }
                }
            }
        }
        else
        {
            if (view.Source.Rows.Count > 0)
            {
                UiSharedService.TextWrapped("No textures match the current filters. Try clearing filters or refreshing the analysis session.");
            }
            else
            {
                UiSharedService.ColorText("No textures recorded for this object.", ImGuiColors.DalamudGrey);
            }
        }

        UiSharedService.TextWrapped("Mark textures using the checkbox to add them to the compression queue. You can adjust the target format for each texture before starting the batch compression.");

        bool conversionRunning = _conversionTask != null && !_conversionTask.IsCompleted;
        int activeSelectionCount = _markedTexturePaths.Count;
        bool hasSelection = activeSelectionCount > 0;
        using (ImRaii.Disabled(conversionRunning || !hasSelection))
        {
            var label = hasSelection ? $"Compress {activeSelectionCount} selected" : "Compress selected";
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.CompressArrowsAlt, label, 220f * scale))
            {
                OpenTextureCompressionReview();
            }
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(!hasSelection && _textureSelections.Count == 0))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Broom, "Clear marks", 160f * scale))
            {
                _markedTexturePaths.Clear();
                _textureSelections.Clear();
            }
        }
        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Sync, "Refresh", 130f * scale))
        {
            InvalidateTextureRows();
        }
#if DEBUG
        ImGui.SameLine();
        using (ImRaii.Disabled(conversionRunning || !UiSharedService.CtrlPressed()))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Cog, "Preview popup (debug)", 200f * scale))
            {
                OpenCompressionDebugModal();
            }
        }
        UiSharedService.AttachToolTip("Hold CTRL to open the compression popup preview.");
#endif

        DrawTextureTableRows(view);
        return view.Find(_selectedTextureKey);

        void DrawSummaryStat(FontAwesomeIcon icon, Vector4 iconColor, string mainText, string subText, Vector4 subColor, string? extraText = null, Vector4? extraColor = null)
        {
            ImGui.TableNextColumn();
            using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(6f * scale, 2f * scale)))
            using (ImRaii.Group())
            {
                _uiSharedService.IconText(icon, iconColor);
                ImGui.SameLine(0f, 6f * scale);
                using (ImRaii.PushColor(ImGuiCol.Text, iconColor))
                {
                    ImGui.TextUnformatted(mainText);
                }
                using (ImRaii.PushColor(ImGuiCol.Text, subColor))
                {
                    ImGui.TextUnformatted(subText);
                }
                if (!string.IsNullOrWhiteSpace(extraText))
                {
                    ImGui.SameLine(0f, 6f * scale);
                    using (ImRaii.PushColor(ImGuiCol.Text, extraColor ?? iconColor))
                    {
                        ImGui.TextUnformatted(extraText);
                    }
                }
            }
        }
    }

    private void DrawTextureTableRows(TextureAnalysis.View view)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float minWidth = MinTextureTableWidth * scale;
        bool scrollColumns = ImGui.GetContentRegionAvail().X < minWidth + ImGui.GetStyle().ScrollbarSize;
        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp
                    | ImGuiTableFlags.BordersOuter | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.Sortable;
        if (scrollColumns)
            flags |= ImGuiTableFlags.ScrollX;
        using var table = ImRaii.Table("textureDataTable", 9, flags, new Vector2(-1, 0), scrollColumns ? minWidth : 0f);
        if (!table)
            return;

        ImGui.TableSetupColumn("##select", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort, 32f * scale);
        ImGui.TableSetupColumn("Texture", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort, 310f * scale);
        const ImGuiTableColumnFlags Metadata = ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.NoSort;
        ImGui.TableSetupColumn("Slot", Metadata, 0.55f);
        ImGui.TableSetupColumn("Map", Metadata, 0.85f);
        ImGui.TableSetupColumn("Format", Metadata, 0.80f);
        ImGui.TableSetupColumn("Recommended", Metadata, 0.95f);
        ImGui.TableSetupColumn("Target", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort, 140f * scale);
        const ImGuiTableColumnFlags SortableSize = ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.PreferSortDescending;
        ImGui.TableSetupColumn("Original", SortableSize, 0.85f);
        ImGui.TableSetupColumn("Compressed", SortableSize, 1f);
        ImGui.TableSetupScrollFreeze(0, 1);
        DrawTextureTableHeaderRow();

        var sortSpecs = ImGui.TableGetSortSpecs();
        var column = TextureAnalysis.SizeColumn.None;
        bool descending = false;
        if (!sortSpecs.IsNull && sortSpecs.SpecsCount > 0)
        {
            var spec = sortSpecs.Specs[0];
            column = spec.ColumnIndex switch
            {
                7 => TextureAnalysis.SizeColumn.Original,
                8 => TextureAnalysis.SizeColumn.Compressed,
                _ => TextureAnalysis.SizeColumn.None,
            };
            descending = spec.SortDirection != ImGuiSortDirection.Ascending;
            sortSpecs.SpecsDirty = false;
        }

        var rows = view.GetOrderedRows(new TextureAnalysis.Order(_textureFormatSortMode, column, descending));
        float contentHeight = MathF.Max(ImGui.GetFrameHeight(), TextureIconService.GetCategoryRowHeight());
        contentHeight = MathF.Max(contentHeight, _uiSharedService.GetIconSize(FontAwesomeIcon.Check).Y);
        UiVirtualList.DrawTableRows(rows, UiVirtualListOptions.TableRows(contentHeight), (row, _) => DrawTextureRow(row));
    }

    private void DrawTextureTableHeaderRow()
    {
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);

        DrawHeaderCell(0, "##select");
        DrawHeaderCell(1, "Texture");
        DrawHeaderCell(2, "Slot");
        DrawHeaderCell(3, "Map");
        DrawFormatHeaderCell();
        DrawHeaderCell(5, "Recommended");
        DrawHeaderCell(6, "Target");
        DrawHeaderCell(7, "Original");
        DrawHeaderCell(8, "Compressed");
    }

    private static void DrawHeaderCell(int columnIndex, string label)
    {
        if (ImGui.TableSetColumnIndex(columnIndex))
            ImGui.TableHeader(label);
    }

    private void DrawFormatHeaderCell()
    {
        if (!ImGui.TableSetColumnIndex(4))
            return;
        ImGui.TableHeader(GetFormatHeaderLabel());

        if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
        {
            CycleTextureFormatSortMode();
        }

        if (ImGui.IsItemHovered())
        {
            UiSharedService.DrawLightlessTooltipText("Click to cycle sort: normal, compressed first, uncompressed first.");
        }
    }

    private string GetFormatHeaderLabel()
        => _textureFormatSortMode switch
        {
            TextureFormatSortMode.CompressedFirst => "Format (C)##formatHeader",
            TextureFormatSortMode.UncompressedFirst => "Format (U)##formatHeader",
            _ => "Format##formatHeader"
        };

    private void SetTextureFormatSortMode(TextureFormatSortMode mode, bool persist = true)
    {
        if (_textureFormatSortMode == mode)
        {
            return;
        }

        _textureFormatSortMode = mode;
        if (persist)
        {
            _configService.Current.TextureFormatSortMode = mode;
            _configService.Save();
        }
    }

    private void CycleTextureFormatSortMode()
    {
        var nextMode = _textureFormatSortMode switch
        {
            TextureFormatSortMode.None => TextureFormatSortMode.CompressedFirst,
            TextureFormatSortMode.CompressedFirst => TextureFormatSortMode.UncompressedFirst,
            _ => TextureFormatSortMode.None
        };

        SetTextureFormatSortMode(nextMode);
    }

    private void OpenTextureCompressionReview()
    {
        if (TextureConversionRunning)
        {
            return;
        }

        var reviewItems = BuildTextureCompressionReviewItems();
        if (reviewItems.Count == 0)
        {
            CloseTextureCompressionReviewModal();
            return;
        }

        _textureCompressionReviewItems = reviewItems;
        _textureCompressionReviewSummary = BuildTextureCompressionReviewSummary(reviewItems);
        _showTextureCompressionReview = true;
        _textureCompressionReviewOpen = false;
    }

    private List<TextureCompressionReviewItem> BuildTextureCompressionReviewItems()
    {
        var reviewItems = new List<TextureCompressionReviewItem>(_markedTexturePaths.Count);
        foreach (var marked in _markedTexturePaths)
        {
            if (!_textureAnalysis.CompressibleFiles.TryGetValue(marked, out var row))
                continue;

            reviewItems.Add(new TextureCompressionReviewItem(
                row.DisplayName,
                row.PrimaryFilePath,
                row.GamePaths,
                row.Format,
                row.MapKind,
                GetTextureTarget(row),
                row.OriginalSize));
        }

        return reviewItems;
    }

    private TextureCompressionTarget GetTextureTarget(TextureRow row)
    {
        if (!_textureSelections.TryGetValue(row.PrimaryFilePath, out var target))
        {
            var source = _textureAnalysis.CompressibleFiles.GetValueOrDefault(row.PrimaryFilePath) ?? row;
            target = source.SuggestedTarget ?? source.CurrentTarget ?? _textureCompressionService.DefaultTarget;
        }
        return _textureCompressionService.NormalizeTarget(target);
    }

    private static List<TextureCompressionRequest> BuildTextureCompressionRequests(IReadOnlyList<TextureCompressionReviewItem> reviewItems)
        => reviewItems
            .Select(static item => new TextureCompressionRequest(item.PrimaryFilePath, Array.Empty<string>(), item.Target))
            .ToList();

    private void StartTextureConversion(List<TextureCompressionRequest> requests)
    {
        if (TextureConversionRunning)
        {
            return;
        }

        if (requests.Count == 0)
        {
            return;
        }

        _conversionCancellationTokenSource = _conversionCancellationTokenSource.CancelRecreate();
        _conversionTotalJobs = requests.Count;
        _conversionProgress.Clear();
        _conversionFailed = false;

        var conversionToken = _conversionCancellationTokenSource.Token;
        if (!_shutdownWorkTracker.TryRun(
                token => _processingQueue.Enqueue(queueToken => RunTextureConversionAsync(requests, queueToken), token),
                conversionToken, out _conversionTask))
        {
            _conversionTask = null;
            return;
        }

        _showModal = true;
    }

    private void StartModelDecimationBatch()
    {
        if (_modelDecimationTask is { IsCompleted: false })
        {
            return;
        }

        var selectedEntries = _analysis.Models.Values
            .Where(entry => _selectedModelKeys.Contains(entry.Hash))
            .ToList();

        if (selectedEntries.Count == 0)
        {
            return;
        }

        _modelDecimationCts = _modelDecimationCts.CancelRecreate();
        _modelDecimationTotalJobs = selectedEntries.Count;
        _modelDecimationCurrentProgress = 0;
        _modelDecimationCurrentHash = string.Empty;
        _modelDecimationFailed = false;
        _showModelBatchResultSummary = false;
        _modelBatchResultSummary = null;

        var settings = GetBatchDecimationSettings();
        var decimationToken = _modelDecimationCts.Token;
        if (!_shutdownWorkTracker.TryRun(token => RunModelDecimationAsync(selectedEntries, settings, token), decimationToken,
                out _modelDecimationTask))
        {
            _modelDecimationTask = null;
        }
    }

    private async Task RunTextureConversionAsync(List<TextureCompressionRequest> requests, CancellationToken token)
    {
        try
        {
            await _textureCompressionService
                .ConvertTexturesAsync(requests, _conversionProgress, token, allowPenumbraMutation: true)
                .ConfigureAwait(false);

            if (!token.IsCancellationRequested)
            {
                var affectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var request in requests)
                {
                    affectedPaths.Add(request.PrimaryFilePath);
                    affectedPaths.UnionWith(request.DuplicateFilePaths);
                }

                if (affectedPaths.Count > 0)
                {
                    try
                    {
                        await _characterAnalyzer.UpdateFileEntriesAsync(affectedPaths, token, force: true).ConfigureAwait(false);
                        RequestAnalysisRefresh();
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception updateEx)
                    {
                        _logger.LogWarning(updateEx, "Failed to refresh compressed size data after texture conversion.");
                    }
                    finally
                    {
                        if (!token.IsCancellationRequested)
                        {
                            Mediator.Publish(new LocalModdedPathRefreshRequestedMessage());
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Texture compression was cancelled.");
        }
        catch (Exception ex)
        {
            _conversionFailed = true;
            _logger.LogError(ex, "Texture compression failed.");
        }
        finally
        {
            Interlocked.Exchange(ref _textureSelectionClearPending, 1);
        }
    }

    private async Task RunModelDecimationAsync(
        List<CharacterAnalyzer.FileDataEntry> entries,
        ModelDecimationSettings settings,
        CancellationToken token)
    {
        var affectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var processedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var snapshots = entries.ToDictionary(
            entry => entry.Hash,
            entry => new ModelBatchEntrySnapshot(
                GetModelBatchEntryLabel(entry),
                entry.Triangles,
                entry.OriginalSize > 0 ? entry.OriginalSize : entry.CompressedSize),
            StringComparer.OrdinalIgnoreCase);
        var wasCancelled = false;
        try
        {
            var completed = 0;
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();

                var sourcePath = await ResolveBatchModelSourcePathAsync(entry, token).ConfigureAwait(false);
                _modelDecimationCurrentHash = string.IsNullOrWhiteSpace(sourcePath)
                    ? entry.Hash
                    : Path.GetFileName(sourcePath);
                _modelDecimationCurrentProgress = completed;
                if (string.IsNullOrWhiteSpace(sourcePath))
                {
                    processedHashes.Add(entry.Hash);
                    completed++;
                    continue;
                }

                _modelDecimationService.ScheduleBatchDecimation(entry.Hash, sourcePath, settings, allowPenumbraMutation: true, cancellationToken: token);
                await _modelDecimationService.WaitForPendingJobsAsync(new[] { entry.Hash }, token).ConfigureAwait(false);

                processedHashes.Add(entry.Hash);
                affectedPaths.Add(sourcePath);
                completed++;
                _modelDecimationCurrentProgress = completed;
            }
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
            _logger.LogInformation("Model decimation batch was cancelled.");
        }
        catch (Exception ex)
        {
            _modelDecimationFailed = true;
            _logger.LogError(ex, "Model decimation batch failed.");
        }
        finally
        {
            if (affectedPaths.Count > 0)
            {
                try
                {
                    await _characterAnalyzer.UpdateFileEntriesAsync(affectedPaths, CancellationToken.None, force: true).ConfigureAwait(false);
                    RequestAnalysisRefresh();
                    try
                    {
                        _ipcManager.Penumbra.TryRequestImmediateRedraw(0, RedrawType.Redraw);
                    }
                    catch (Exception redrawEx)
                    {
                        _logger.LogWarning(redrawEx, "Failed to request redraw after batch model decimation.");
                    }
                }
                catch (Exception updateEx)
                {
                    _logger.LogWarning(updateEx, "Failed to refresh model analysis after batch model decimation.");
                }
            }

            _modelBatchResultSummary = await BuildModelBatchResultSummaryAsync(entries, processedHashes, snapshots, wasCancelled, _modelDecimationFailed)
                .ConfigureAwait(false);
            _showModelBatchResultSummary = _modelBatchResultSummary.ProcessedCount > 0 || wasCancelled || _modelDecimationFailed;
            _modelDecimationCurrentHash = string.Empty;
            Interlocked.Exchange(ref _modelSelectionClearPending, 1);
        }
    }

    private async Task<string?> ResolveBatchModelSourcePathAsync(CharacterAnalyzer.FileDataEntry entry, CancellationToken token)
    {
        var fallback = entry.FilePaths.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
        if (entry.FilePaths.Count <= 1)
        {
            return fallback;
        }

        if (entry.GamePaths.Count == 0 || !_ipcManager.Penumbra.APIAvailable)
        {
            return null;
        }

        try
        {
            var modelGamePaths = entry.GamePaths
                .Where(static path => !string.IsNullOrWhiteSpace(path) && path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (modelGamePaths.Length == 0)
            {
                return null;
            }

            var (resolvedPaths, _) = await _ipcManager.Penumbra
                .ResolvePathsAsync(modelGamePaths, Array.Empty<string>())
                .ConfigureAwait(false);

            foreach (var resolvedPath in resolvedPaths)
            {
                token.ThrowIfCancellationRequested();
                if (!TryMatchBatchModelPath(resolvedPath, entry.FilePaths, out var matchedPath))
                {
                    continue;
                }

                return matchedPath;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to resolve active model path for batch decimation {Hash}", entry.Hash);
        }

        return null;
    }

    private static bool TryMatchBatchModelPath(string? resolvedPath, IReadOnlyCollection<string> candidates, out string matchedPath)
    {
        matchedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            return false;
        }

        var normalizedResolvedPath = NormalizeBatchModelPath(resolvedPath);
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            if (!string.Equals(NormalizeBatchModelPath(candidate), normalizedResolvedPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matchedPath = candidate;
            return true;
        }

        return false;
    }

    private static string NormalizeBatchModelPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            path = Path.GetFullPath(path);
        }
        catch
        {
            // ignore invalid paths
        }

        return path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .TrimEnd(Path.DirectorySeparatorChar);
    }

    private ModelDecimationSettings GetBatchDecimationSettings()
    {
        var config = _playerPerformanceConfig.Current;
        var ratio = Math.Clamp(config.BatchModelDecimationTargetRatio, 0.01, 0.99);
        return new ModelDecimationSettings(
            0,
            ratio,
            config.BatchModelDecimationAvoidBodyIntersection);
    }

    private async Task<ModelBatchResultSummary> BuildModelBatchResultSummaryAsync(
        IReadOnlyList<CharacterAnalyzer.FileDataEntry> entries,
        HashSet<string> processedHashes,
        IReadOnlyDictionary<string, ModelBatchEntrySnapshot> snapshots,
        bool wasCancelled,
        bool batchFailed)
    {
        var processedEntries = entries
            .Where(entry => processedHashes.Contains(entry.Hash))
            .ToList();
        var latestEntries = new Dictionary<string, CharacterAnalyzer.FileDataEntry>(processedEntries.Count, StringComparer.OrdinalIgnoreCase);
        if (processedEntries.Count > 0)
        {
            var analysis = await _characterAnalyzer.CaptureFileAnalysisAsync(CancellationToken.None, processedHashes).ConfigureAwait(false);
            foreach (var objectEntries in analysis.Values)
            {
                foreach (var candidate in objectEntries.Values)
                    latestEntries.TryAdd(candidate.Hash, candidate);
            }
        }

        var reducedCount = 0;
        var unchangedCount = 0;
        var failedCount = 0;
        long trianglesBefore = 0;
        long trianglesAfter = 0;
        long sizeBefore = 0;
        long sizeAfter = 0;
        var resultEntries = new List<ModelBatchResultEntry>(processedEntries.Count);

        foreach (var entry in processedEntries)
        {
            if (!snapshots.TryGetValue(entry.Hash, out var snapshot))
            {
                continue;
            }

            var currentEntry = latestEntries.GetValueOrDefault(entry.Hash) ?? entry;
            var currentSize = currentEntry.OriginalSize > 0 ? currentEntry.OriginalSize : currentEntry.CompressedSize;
            trianglesBefore += snapshot.Triangles;
            trianglesAfter += currentEntry.Triangles;
            sizeBefore += snapshot.Size;
            sizeAfter += currentSize;

            var resultState = ModelBatchResultState.Unchanged;

            if (_modelDecimationService.HasFailed(currentEntry.Hash))
            {
                failedCount++;
                resultState = ModelBatchResultState.Failed;
            }
            else if (currentEntry.Triangles < snapshot.Triangles)
            {
                reducedCount++;
                resultState = ModelBatchResultState.Reduced;
            }
            else
            {
                unchangedCount++;
            }

            resultEntries.Add(new ModelBatchResultEntry
            {
                Label = snapshot.Label,
                State = resultState,
                TrianglesBefore = snapshot.Triangles,
                TrianglesAfter = currentEntry.Triangles,
                SizeBefore = snapshot.Size,
                SizeAfter = currentSize,
            });
        }

        return new ModelBatchResultSummary
        {
            RequestedCount = entries.Count,
            ProcessedCount = processedEntries.Count,
            ReducedCount = reducedCount,
            UnchangedCount = unchangedCount,
            FailedCount = failedCount,
            TrianglesBefore = trianglesBefore,
            TrianglesAfter = trianglesAfter,
            SizeBefore = sizeBefore,
            SizeAfter = sizeAfter,
            BatchFailed = batchFailed,
            WasCancelled = wasCancelled,
            Entries = resultEntries,
        };
    }

    private static string GetModelBatchEntryLabel(CharacterAnalyzer.FileDataEntry entry)
    {
        var sourcePath = entry.FilePaths.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
        if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            return Path.GetFileName(sourcePath);
        }

        var gamePath = entry.GamePaths.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
        if (!string.IsNullOrWhiteSpace(gamePath))
        {
            return Path.GetFileName(gamePath);
        }

        return entry.Hash;
    }

    private bool DrawVerticalResizeHandle(
        string id,
        float topY,
        float height,
        ref float leftWidth,
        float minWidth,
        float maxWidth,
        out bool isDragging,
        bool invert = false,
        bool showToggle = false,
        bool isCollapsed = false,
        float? splitterWidthOverride = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var baseWidth = splitterWidthOverride ?? (showToggle
            ? (isCollapsed ? TextureDetailSplitterCollapsedWidth : TextureDetailSplitterWidth)
            : TextureFilterSplitterWidth);
        var splitterWidth = baseWidth * scale;
        ImGui.SameLine();
        var cursor = ImGui.GetCursorPos();
        var contentMin = ImGui.GetWindowContentRegionMin();
        var contentMax = ImGui.GetWindowContentRegionMax();
        var clampedTop = MathF.Max(topY, contentMin.Y);
        var clampedBottom = MathF.Min(topY + height, contentMax.Y);
        var clampedHeight = MathF.Max(0f, clampedBottom - clampedTop);
        var splitterRounding = ImGui.GetStyle().FrameRounding;
        ImGui.SetCursorPos(new Vector2(cursor.X, clampedTop));
        if (clampedHeight <= 0f)
        {
            isDragging = false;
            ImGui.SetCursorPos(new Vector2(cursor.X + splitterWidth + ImGui.GetStyle().ItemSpacing.X, cursor.Y));
            return false;
        }

        ImGui.InvisibleButton(id, new Vector2(splitterWidth, clampedHeight));
        var drawList = ImGui.GetWindowDrawList();
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var windowPos = ImGui.GetWindowPos();
        var clipMin = windowPos + contentMin;
        var clipMax = windowPos + contentMax;
        drawList.PushClipRect(clipMin, clipMax, true);
        var clipInset = 1f * scale;
        var drawMin = new Vector2(
            MathF.Max(rectMin.X, clipMin.X),
            MathF.Max(rectMin.Y, clipMin.Y));
        var drawMax = new Vector2(
            MathF.Min(rectMax.X, clipMax.X - clipInset),
            MathF.Min(rectMax.Y, clipMax.Y));
        var hovered = ImGui.IsItemHovered();
        isDragging = ImGui.IsItemActive();
        var baseColor = UIColors.Get("ButtonDefault");
        var hoverColor = UIColors.Get("LightlessPurple");
        var activeColor = UIColors.Get("LightlessPurpleActive");
        var handleColor = isDragging ? activeColor : hovered ? hoverColor : baseColor;
        drawList.AddRectFilled(drawMin, drawMax, UiSharedService.Color(handleColor), splitterRounding);
        drawList.AddRect(drawMin, drawMax, UiSharedService.Color(new Vector4(1f, 1f, 1f, 0.12f)), splitterRounding);

        bool toggleHovered = false;
        bool toggleClicked = false;
        if (showToggle)
        {
            var icon = !isCollapsed ? FontAwesomeIcon.ChevronRight : FontAwesomeIcon.ChevronLeft;
            Vector2 iconSize;
            using (_uiSharedService.IconFont.Push())
            {
                iconSize = ImGui.CalcTextSize(icon.ToIconString());
            }

            var toggleHeight = MathF.Min(clampedHeight, 64f * scale);
            var toggleMin = new Vector2(
                drawMin.X,
                drawMin.Y + (drawMax.Y - drawMin.Y - toggleHeight) / 2f);
            var toggleMax = new Vector2(
                drawMax.X,
                toggleMin.Y + toggleHeight);
            var toggleColorBase = UIColors.Get("LightlessPurple");
            toggleHovered = ImGui.IsMouseHoveringRect(toggleMin, toggleMax);
            var toggleBg = toggleHovered
                ? new Vector4(toggleColorBase.X, toggleColorBase.Y, toggleColorBase.Z, 0.65f)
                : new Vector4(toggleColorBase.X, toggleColorBase.Y, toggleColorBase.Z, 0.35f);
            if (toggleHovered)
            {
                UiSharedService.AttachToolTip(isCollapsed ? "Show texture details." : "Hide texture details.");
            }

            drawList.AddRectFilled(toggleMin, toggleMax, UiSharedService.Color(toggleBg), splitterRounding);
            drawList.AddRect(toggleMin, toggleMax, UiSharedService.Color(toggleColorBase), splitterRounding);

            var iconPos = new Vector2(
                drawMin.X + (drawMax.X - drawMin.X - iconSize.X) / 2f,
                drawMin.Y + (drawMax.Y - drawMin.Y - iconSize.Y) / 2f);
            using (_uiSharedService.IconFont.Push())
            {
                drawList.AddText(iconPos, ImGui.GetColorU32(ImGuiCol.Text), icon.ToIconString());
            }

            if (toggleHovered && ImGui.IsMouseReleased(ImGuiMouseButton.Left) && !ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            {
                toggleClicked = true;
            }
        }

        if (isDragging && !toggleHovered)
        {
            var delta = ImGui.GetIO().MouseDelta.X / scale;
            leftWidth += invert ? -delta : delta;
            leftWidth = Math.Clamp(leftWidth, minWidth, maxWidth);
        }

        drawList.PopClipRect();

        ImGui.SetCursorPos(new Vector2(cursor.X + splitterWidth + ImGui.GetStyle().ItemSpacing.X, cursor.Y));
        return toggleClicked;
    }

    private (IDalamudTextureWrap? Texture, bool IsLoading, string? Error) GetTexturePreview(TextureRow row)
    {
        if (_texturePreviews.TryGetValue(row.Key, out var existing))
        {
            if (string.Equals(existing.Hash, row.Hash, StringComparison.OrdinalIgnoreCase))
                return existing.State.GetPreview();

            existing.State.Dispose();
        }

        var path = row.PrimaryFilePath;
        var state = new TexturePreviewState(_shutdownWorkTracker, token => BuildPreviewAsync(path, token),
            ex => _logger.LogWarning(ex, "Failed to load preview for {File}", path));
        _texturePreviews[row.Key] = (row.Hash, state);
        return state.GetPreview();
    }

    private async Task<IDalamudTextureWrap?> BuildPreviewAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(path))
            return null;

        await _previewWorker.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return LoadTexturePreview(path, token);
        }
        finally
        {
            _previewWorker.Release();
        }
    }

    private IDalamudTextureWrap LoadTexturePreview(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var source = TexFileHelper.Load(path, topMipOnly: true);
        var format = source.Meta.Format;
        if (format == DXGIFormat.B8G8R8A8UNorm)
            return UploadTexturePreview<Bgra32>(source, format, token);

        using var converted = format == DXGIFormat.R8G8B8A8UNorm
            ? null : TextureDirectColorHelper.ConvertToRgba(source, token);
        return UploadTexturePreview<Rgba32>(converted ?? source, DXGIFormat.R8G8B8A8UNorm, token);
    }

    private IDalamudTextureWrap UploadTexturePreview<TPixel>(ScratchImage source, DXGIFormat format, CancellationToken token)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        const int PreviewMaxDimension = 1024;

        token.ThrowIfCancellationRequested();
        var image = source.GetImage(0, 0, 0);
        int largestDimension = Math.Max(image.Width, image.Height);
        if (largestDimension <= PreviewMaxDimension)
        {
            var raw = new RawImageSpecification(image.Width, image.Height, (int)format, image.RowPitch);
            return _uiSharedService.LoadRawImage(raw, source.Pixels[..image.SlicePitch]);
        }

        var scale = PreviewMaxDimension / (float)largestDimension;
        int width = Math.Max(1, (int)MathF.Round(image.Width * scale));
        int height = Math.Max(1, (int)MathF.Round(image.Height * scale));
        using var preview = ResizeTexturePreview<TPixel>(image, width, height);
        token.ThrowIfCancellationRequested();

        var specification = new RawImageSpecification(width, height, (int)format);
        int byteCount = checked(specification.Pitch * height);
        if (preview.DangerousTryGetSinglePixelMemory(out var contiguous))
            return _uiSharedService.LoadRawImage(specification, MemoryMarshal.AsBytes(contiguous.Span)[..byteCount]);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            var previewPixels = buffer.AsSpan(0, byteCount);
            preview.CopyPixelDataTo(previewPixels);
            return _uiSharedService.LoadRawImage(specification, previewPixels);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S6640", Justification = "The caller owns the source until the synchronous resize completes.")]
    private static unsafe Image<TPixel> ResizeTexturePreview<TPixel>(OtterTex.Image image, int width, int height)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        // ImageSharp 3.1 has no row-stride overload of WrapMemory, so copy the rows (dropping any row padding)
        // into a tightly packed image before resizing.
        var source = new Image<TPixel>(image.Width, image.Height);
        try
        {
            var basePtr = (byte*)image.Pixels;
            source.ProcessPixelRows(accessor =>
            {
                for (var y = 0; y < accessor.Height; y++)
                {
                    var sourceRow = new ReadOnlySpan<TPixel>(basePtr + (long)y * image.RowPitch, image.Width);
                    sourceRow.CopyTo(accessor.GetRowSpan(y));
                }
            });
            source.Mutate(ctx => ctx.Resize(width, height, KnownResamplers.Lanczos3));
            return source;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    private void ResetPreview(string key)
    {
        if (_texturePreviews.Remove(key, out var preview))
        {
            preview.State.Dispose();
        }
    }

    private void SelectTexture(string key)
    {
        if (string.Equals(_selectedTextureKey, key, StringComparison.Ordinal))
            return;

        if (!string.Equals(_selectedTextureKey, _textureHover?.Key, StringComparison.Ordinal))
            ResetPreview(_selectedTextureKey);
        _selectedTextureKey = key;
    }

    private void SetTextureHover(TextureRow? row, double time)
    {
        var previous = _textureHover;
        _textureHover = row;
        if (ReferenceEquals(previous, row) || previous is not null && row is not null
            && string.Equals(previous.Key, row.Key, StringComparison.Ordinal)
            && string.Equals(previous.Hash, row.Hash, StringComparison.OrdinalIgnoreCase))
            return;

        if (previous is not null && !string.Equals(previous.Key, _selectedTextureKey, StringComparison.Ordinal))
            ResetPreview(previous.Key);
        _textureHoverStartTime = time;
    }

    private TextureDownscaleService.TexHeaderInfo? GetTextureResolution(TextureRow row)
    {
        if (_textureResolutionCache.TryGetValue(row.Key, out var cached))
            return cached;

        TextureDownscaleService.TexHeaderInfo? info = TextureDownscaleService.TryReadTexHeader(row.PrimaryFilePath, out var resolved)
            && resolved.Width > 0 && resolved.Height > 0
            ? resolved : null;
        _textureResolutionCache[row.Key] = info;
        return info;
    }

    private static string FormatTextureResolution(TextureDownscaleService.TexHeaderInfo info)
        => info.Depth > 1
            ? $"{info.Width} x {info.Height} x {info.Depth}"
            : $"{info.Width} x {info.Height}";

    private void DrawTextureSlotLabel(string? slot)
    {
        var slotLabel = string.IsNullOrEmpty(slot) ? "Unknown" : slot;
        _ffxivCategoryIconService.DrawCategoryIcon(slotLabel);
        ImGui.SameLine(0f, 4f * ImGuiHelpers.GlobalScale);
        ImGui.TextUnformatted(slotLabel);
    }

    private void DrawTextureMapLabel(TextureMapKind mapKind)
    {
        if (TryGetTextureMapIconId(mapKind, out var iconId))
        {
            if (TryDrawTextureMapMacroIcon(iconId))
            {
                ImGui.SameLine(0f, 4f * ImGuiHelpers.GlobalScale);
                ImGui.TextUnformatted(mapKind.ToString());
                return;
            }
        }

        _ffxivCategoryIconService.DrawCategoryIcon("Unknown");
        ImGui.SameLine(0f, 4f * ImGuiHelpers.GlobalScale);
        ImGui.TextUnformatted(mapKind.ToString());
    }

    private static bool TryGetTextureMapIconId(TextureMapKind mapKind, out uint iconId)
    {
        switch (mapKind)
        {
            case TextureMapKind.Diffuse:
                iconId = 56;
                return true;
            case TextureMapKind.Index:
                iconId = 58;
                return true;
            case TextureMapKind.Mask:
                iconId = 60;
                return true;
            case TextureMapKind.Normal:
                iconId = 61;
                return true;
            default:
                iconId = 0;
                return false;
        }
    }

    private static bool TryDrawTextureMapMacroIcon(uint iconId)
    {
        try
        {
            float lineHeight = ImGui.GetTextLineHeight();
            Vector2 iconSize = SeStringUtils.DrawMacroAt(
                $"<icon({iconId})>",
                ImGui.GetWindowDrawList(),
                ImGui.GetCursorScreenPos(),
                ImGui.GetColorU32(ImGuiCol.Text),
                lineHeight);
            ImGui.Dummy(new Vector2(iconSize.X, lineHeight));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void DrawTextureRow(TextureRow row)
    {
        var key = row.Key;
        using var id = ImRaii.PushId(key).Push(row.Hash);
        bool isSelected = string.Equals(_selectedTextureKey, key, StringComparison.Ordinal);

        ApplyTextureRowBackground(row, isSelected);
        if (ImGui.TableNextColumn())
            DrawTextureMark(row);

        using (ImRaii.PushColor(ImGuiCol.Text, SelectedTextureRowTextColor, isSelected))
        {
            if (ImGui.TableNextColumn())
            {
                if (ImGui.Selectable(row.DisplayName, isSelected))
                    SelectTexture(isSelected ? string.Empty : key);
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem))
                    _hoveredTextureRow = row;
            }

            if (ImGui.TableNextColumn())
                DrawTextureSlotLabel(row.Slot);

            if (ImGui.TableNextColumn())
                DrawTextureMapLabel(row.MapKind);

            if (ImGui.TableNextColumn())
            {
                ImGui.TextUnformatted(row.Format);
                if (!row.IsAlreadyCompressed)
                {
                    ImGui.SameLine(0f, 4f * ImGuiHelpers.GlobalScale);
                    var color = isSelected ? SelectedTextureRowTextColor : UIColors.Get("LightlessYellow");
                    _uiSharedService.IconText(FontAwesomeIcon.ExclamationTriangle, color);
                    UiSharedService.AttachToolTip("Run compression to reduce file size.");
                }
            }

            if (ImGui.TableNextColumn())
            {
                ImGui.TextUnformatted(row.SuggestedTarget?.ToString() ?? "-");
                if (row.SuggestedTarget.HasValue && !string.IsNullOrEmpty(row.SuggestionReason))
                    UiSharedService.AttachToolTip(row.SuggestionReason);
            }
        }

        if (ImGui.TableNextColumn())
            DrawTextureTarget(row);

        using (ImRaii.PushColor(ImGuiCol.Text, SelectedTextureRowTextColor, isSelected))
        {
            if (ImGui.TableNextColumn())
                ImGui.TextUnformatted(UiSharedService.ByteToString(row.OriginalSize));
            if (ImGui.TableNextColumn())
                ImGui.TextUnformatted(UiSharedService.ByteToString(row.CompressedSize));
        }
    }

    private void DrawTextureMark(TextureRow row)
    {
        if (row.IsAlreadyCompressed)
        {
            _uiSharedService.IconText(FontAwesomeIcon.Check, ImGuiColors.DalamudWhite);
            UiSharedService.AttachToolTip("Already stored in a compressed format; additional compression is disabled.");
            return;
        }

        var path = row.PrimaryFilePath;
        bool marked = _markedTexturePaths.Contains(path);
        if (UiSharedService.CheckboxWithBorder("##select", ref marked, UIColors.Get("LightlessPurple"), 1.5f))
        {
            if (marked)
                _markedTexturePaths.Add(path);
            else
                _markedTexturePaths.Remove(path);
        }
        UiSharedService.AttachToolTip("Mark texture for batch compression.");
    }

    private void DrawTextureTarget(TextureRow row)
    {
        if (row.IsAlreadyCompressed)
        {
            ImGui.TextUnformatted(row.CurrentTarget?.ToString() ?? row.Format);
            UiSharedService.AttachToolTip("This texture is already compressed and cannot be processed again.");
            return;
        }

        var current = GetTextureTarget(row);
        ImGui.SetNextItemWidth(-1);
        using var combo = ImRaii.Combo("##target", current.ToString());
        if (!combo)
            return;

        foreach (var target in _textureCompressionService.SelectableTargets)
        {
            bool selected = current == target;
            if (ImGui.Selectable(target.ToString(), selected))
                _textureSelections[row.PrimaryFilePath] = target;
            if (ImGui.IsItemHovered() && TextureMetadataHelper.TryGetRecommendationInfo(target, out var info))
                UiSharedService.DrawLightlessTooltipText($"{info.Title}{UiSharedService.TooltipSeparator}{info.Description}");
            if (selected)
                ImGui.SetItemDefaultFocus();
        }
    }

    private void DrawTextureHoverTooltip()
    {
        var row = _hoveredTextureRow;
        double now = row is null ? 0 : ImGui.GetTime();
        SetTextureHover(row, now);
        if (row is null)
            return;

        double elapsed = now - _textureHoverStartTime;
        UiSharedService.DrawLightlessTooltip(() =>
        {
            ImGui.SetWindowFontScale(1f);
            using (new ImRaiiScope.TextWrapScope(ImGui.GetCursorPosX() + ImGui.GetFontSize() * 35f))
            {
                ImGui.TextUnformatted(row.PrimaryFilePath);
                if (row.GamePaths.Count > 0)
                {
                    ImGui.Separator();
                    ImGui.TextUnformatted(string.Join(Environment.NewLine, row.GamePaths));
                }
            }
            ImGuiHelpers.ScaledDummy(4);

            if (elapsed < TextureHoverPreviewDelaySeconds)
            {
                DrawTextureHoverProgressBar((float)Math.Clamp(elapsed / TextureHoverPreviewDelaySeconds, 0, 1));
                return;
            }

            var previewSize = new Vector2(TextureHoverPreviewSize * ImGuiHelpers.GlobalScale);
            var (previewTexture, previewLoading, previewError) = GetTexturePreview(row);
            if (previewTexture != null)
            {
                ImGui.Image(previewTexture.Handle, previewSize);
            }
            else
            {
                using var placeholder = ImRaii.Child("textureHoverPreview", previewSize, true);
                if (placeholder)
                    UiSharedService.TextWrapped(previewLoading ? "Loading preview..." : previewError ?? "Preview unavailable.");
            }
        });
    }

    private static void DrawTextureHoverProgressBar(float progress)
    {
        var scale = ImGuiHelpers.GlobalScale;
        using (ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, 3f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, Vector2.Zero))
        using (ImRaii.PushColor(ImGuiCol.PlotHistogram, UiSharedService.Color(UIColors.Get("LightlessPurple"))))
        {
            ImGui.ProgressBar(progress, new Vector2(-1f, 4f * scale), string.Empty);
        }
    }

    private static void ApplyTextureRowBackground(TextureRow row, bool isSelected)
    {
        if (isSelected)
        {
            var highlight = UiSharedService.Color(UIColors.Get("LightlessYellow"));
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, highlight);
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, highlight);
        }
        else if (row.IsAlreadyCompressed)
        {
            var compressedColor = UiSharedService.Color(UIColors.Get("LightlessGreenDefault"));
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, compressedColor);
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, compressedColor);
        }
        else if (!row.IsComputed)
        {
            var warning = UiSharedService.Color(UIColors.Get("DimRed"));
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, warning);
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, warning);
        }
    }

    private void DrawTextureDetail(TextureRow? row)
    {
        var scale = ImGuiHelpers.GlobalScale;

        UiSharedService.ColorText("Texture Details", UIColors.Get("LightlessPurple"));
        if (row != null)
        {
            ImGui.SameLine();
            ImGui.TextUnformatted(row.DisplayName);
            UiSharedService.AttachToolTip("Source file: " + row.PrimaryFilePath);
        }
        ImGui.Separator();

        if (row == null)
        {
            UiSharedService.ColorText("Select a texture to view details.", ImGuiColors.DalamudGrey);
            return;
        }

        var (previewTexture, previewLoading, previewError) = GetTexturePreview(row);
        var previewSize = new Vector2(_texturePreviewSize * 0.85f, _texturePreviewSize * 0.85f) * scale;

        if (previewTexture != null)
        {
            ImGui.Image(previewTexture.Handle, previewSize);
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Refresh preview", 180f * ImGuiHelpers.GlobalScale))
            {
                ResetPreview(row.Key);
            }
        }
        else
        {
            using (var placeholder = ImRaii.Child("previewPlaceholder", previewSize, true))
            {
                if (placeholder)
                    UiSharedService.TextWrapped(previewLoading ? "Generating preview..." : previewError ?? "Preview unavailable.");
            }
            if (!previewLoading && _uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Retry preview", 180f * ImGuiHelpers.GlobalScale))
            {
                ResetPreview(row.Key);
            }
        }

        var selectedTarget = GetTextureTarget(row);
        var hasSelectedInfo = TextureMetadataHelper.TryGetRecommendationInfo(selectedTarget, out var selectedInfo);

        using (ImRaii.Child("textureDetailInfo", new Vector2(-1, 0), true, ImGuiWindowFlags.AlwaysVerticalScrollbar))
        {
            using var detailSpacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(6f * scale, 2f * scale));
            DrawMetaOverview();

            ImGuiHelpers.ScaledDummy(4);
            DrawSizeSummary();

            ImGuiHelpers.ScaledDummy(4);
            DrawCompressionInsights();

            ImGuiHelpers.ScaledDummy(6);
            DrawExpandableList("Duplicate Files", row.DuplicateFilePaths, "No duplicate files detected.");
            DrawExpandableList("Game Paths", row.GamePaths, "No game paths recorded.");
        }

        void DrawMetaOverview()
        {
            var labelColor = ImGuiColors.DalamudGrey;
            using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(5f * scale, 2f * scale)))
            {
                var metaFlags = ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.PadOuterX;
                if (ImGui.BeginTable("textureMetaOverview", 2, metaFlags))
                {
                    MetaRow(FontAwesomeIcon.Cube, "Object", row.ObjectKind.ToString());
                    MetaSlotRow("Slot", row.Slot);
                    MetaRow(FontAwesomeIcon.LayerGroup, "Map Type", row.MapKind.ToString());
                    MetaRow(FontAwesomeIcon.Fingerprint, "Hash", row.Hash, UIColors.Get("LightlessBlue"));
                    MetaRow(FontAwesomeIcon.InfoCircle, "Current Format", row.Format);
                    var resolution = GetTextureResolution(row);
                    var resolutionLabel = resolution.HasValue ? FormatTextureResolution(resolution.Value) : "Unknown";
                    MetaRow(FontAwesomeIcon.Images, "Resolution", resolutionLabel);

                    var selectedLabel = hasSelectedInfo ? selectedInfo!.Title : selectedTarget.ToString();
                    var selectionColor = hasSelectedInfo ? UIColors.Get("LightlessYellow") : UIColors.Get("LightlessGreen");
                    MetaRow(FontAwesomeIcon.Bullseye, "Selected Target", selectedLabel, selectionColor);

                    ImGui.EndTable();
                }
            }

            void MetaSlotRow(string label, string value, Vector4? valueColor = null)
            {
                var slotLabel = string.IsNullOrEmpty(value) ? "Unknown" : value;

                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                _ffxivCategoryIconService.DrawCategoryIcon(slotLabel);

                ImGui.SameLine(0f, 4f * scale);
                using (ImRaii.PushColor(ImGuiCol.Text, labelColor))
                {
                    ImGui.TextUnformatted(label);
                }

                ImGui.TableNextColumn();
                if (valueColor.HasValue)
                {
                    using (ImRaii.PushColor(ImGuiCol.Text, valueColor.Value))
                    {
                        ImGui.TextUnformatted(slotLabel);
                    }
                }
                else
                {
                    ImGui.TextUnformatted(slotLabel);
                }
            }

            void MetaRow(FontAwesomeIcon icon, string label, string value, Vector4? valueColor = null)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                _uiSharedService.IconText(icon, labelColor);
                ImGui.SameLine(0f, 4f * scale);
                using (ImRaii.PushColor(ImGuiCol.Text, labelColor))
                {
                    ImGui.TextUnformatted(label);
                }

                ImGui.TableNextColumn();
                if (valueColor.HasValue)
                {
                    using (ImRaii.PushColor(ImGuiCol.Text, valueColor.Value))
                    {
                        ImGui.TextUnformatted(value);
                    }
                }
                else
                {
                    ImGui.TextUnformatted(value);
                }
            }
        }

        void DrawSizeSummary()
        {
            var savedBytes = row.OriginalSize - row.CompressedSize;
            var savedMagnitude = Math.Abs(savedBytes);
            var savedColor = savedBytes > 0 ? UIColors.Get("LightlessGreen") : savedBytes < 0 ? UIColors.Get("DimRed") : ImGuiColors.DalamudGrey;
            var savedLabel = savedBytes > 0 ? "Saved" : savedBytes < 0 ? "Over" : "Delta";
            var savedPercent = row.OriginalSize > 0 && savedMagnitude > 0
                ? $"{savedMagnitude * 100d / row.OriginalSize:0.#}%"
                : null;

            using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(6f * scale, 2f * scale)))
            {
                var statFlags = ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.PadOuterX;
                if (ImGui.BeginTable("textureSizeSummary", 3, statFlags))
                {
                    ImGui.TableNextRow();
                    StatCell(FontAwesomeIcon.Database, ImGuiColors.DalamudGrey, UiSharedService.ByteToString(row.OriginalSize), "Original");
                    StatCell(FontAwesomeIcon.CompressArrowsAlt, UIColors.Get("LightlessYellow2"), UiSharedService.ByteToString(row.CompressedSize), "Compressed");
                    StatCell(FontAwesomeIcon.ChartLine, savedColor, savedMagnitude > 0 ? UiSharedService.ByteToString(savedMagnitude) : "No change", savedLabel, savedPercent, savedColor);
                    ImGui.EndTable();
                }
            }

            void StatCell(FontAwesomeIcon icon, Vector4 iconColor, string mainText, string caption, string? extra = null, Vector4? extraColor = null)
            {
                ImGui.TableNextColumn();
                _uiSharedService.IconText(icon, iconColor);
                ImGui.SameLine(0f, 4f * scale);
                using (ImRaii.PushColor(ImGuiCol.Text, iconColor))
                {
                    ImGui.TextUnformatted(mainText);
                }
                using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
                {
                    ImGui.TextUnformatted(caption);
                }
                if (!string.IsNullOrEmpty(extra))
                {
                    ImGui.SameLine(0f, 4f * scale);
                    using (ImRaii.PushColor(ImGuiCol.Text, extraColor ?? iconColor))
                    {
                        ImGui.TextUnformatted(extra);
                    }
                }
            }
        }

        void DrawCompressionInsights()
        {
            var matchesRecommendation = row.SuggestedTarget.HasValue && row.SuggestedTarget.Value == selectedTarget;
            var columnCount = row.SuggestedTarget.HasValue ? 2 : 1;
            using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(6f * scale, 2f * scale)))
            {
                var cardFlags = ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.PadOuterX;
                if (ImGui.BeginTable("textureCompressionCards", columnCount, cardFlags))
                {
                    ImGui.TableNextRow();
                    var selectedTitleColor = matchesRecommendation ? UIColors.Get("LightlessGreen") : UIColors.Get("LightlessBlue");
                    var selectedDescription = hasSelectedInfo
                        ? selectedInfo!.Description
                        : matchesRecommendation
                            ? "Selected target matches the automatic recommendation."
                            : "Manual selection without additional guidance.";
                    DrawCompressionCard("Selected Target", selectedLabelText(), selectedTitleColor, selectedDescription);

                    if (row.SuggestedTarget.HasValue)
                    {
                        var recommendedTarget = row.SuggestedTarget.Value;
                        var hasRecommendationInfo = TextureMetadataHelper.TryGetRecommendationInfo(recommendedTarget, out var recommendedInfo);
                        var recommendedTitle = hasRecommendationInfo ? recommendedInfo!.Title : recommendedTarget.ToString();
                        var recommendedDescription = hasRecommendationInfo
                            ? recommendedInfo!.Description
                            : string.IsNullOrEmpty(row.SuggestionReason) ? "No additional context provided." : row.SuggestionReason;

                        DrawCompressionCard("Recommended Target", recommendedTitle, UIColors.Get("LightlessYellow"), recommendedDescription);
                    }

                    ImGui.EndTable();
                }
            }

            using (ImRaii.PushIndent(12f * scale))
            {
                if (!row.SuggestedTarget.HasValue)
                {
                    UiSharedService.ColorTextWrapped("No automatic recommendation available.", UIColors.Get("LightlessYellow"));
                }

                if (!matchesRecommendation && row.SuggestedTarget.HasValue)
                {
                    UiSharedService.ColorTextWrapped("Selected compression differs from the recommendation. Review before running batch conversion.", UIColors.Get("DimRed"));
                }
            }

            string selectedLabelText()
            {
                if (hasSelectedInfo)
                {
                    return selectedInfo!.Title;
                }

                return selectedTarget.ToString();
            }

            void DrawCompressionCard(string header, string title, Vector4 titleColor, string body)
            {
                ImGui.TableNextColumn();
                UiSharedService.ColorText(header, UIColors.Get("LightlessPurple"));
                using (ImRaii.PushColor(ImGuiCol.Text, titleColor))
                {
                    ImGui.TextUnformatted(title);
                }
                UiSharedService.TextWrapped(body, 0, ImGuiColors.DalamudGrey);
            }
        }

        void DrawExpandableList(string title, IReadOnlyList<string> entries, string emptyMessage)
        {
            _ = emptyMessage;
            var count = entries.Count;
            using var headerDefault = ImRaii.PushColor(ImGuiCol.Header, UiSharedService.Color(new Vector4(0.15f, 0.15f, 0.18f, 0.95f)));
            using var headerHover = ImRaii.PushColor(ImGuiCol.HeaderHovered, UiSharedService.Color(new Vector4(0.2f, 0.2f, 0.25f, 1f)));
            using var headerActive = ImRaii.PushColor(ImGuiCol.HeaderActive, UiSharedService.Color(new Vector4(0.25f, 0.25f, 0.3f, 1f)));
            var label = $"{title} ({count})";
            if (!ImGui.CollapsingHeader(label, count == 0 ? ImGuiTreeNodeFlags.Leaf : ImGuiTreeNodeFlags.None))
            {
                return;
            }

            if (count == 0)
            {
                return;
            }

            var tableFlags = ImGuiTableFlags.PadOuterX | ImGuiTableFlags.NoHostExtendX | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.BordersOuter;
            if (ImGui.BeginTable($"{title}Table", 2, tableFlags))
            {
                ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, 28f * scale);
                ImGui.TableSetupColumn("Path", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableHeadersRow();

                for (int i = 0; i < entries.Count; i++)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{i + 1}.");

                    ImGui.TableNextColumn();
                    var wrapPos = ImGui.GetCursorPosX() + ImGui.GetColumnWidth();
                    ImGui.PushTextWrapPos(wrapPos);
                    ImGui.TextUnformatted(entries[i]);
                    ImGui.PopTextWrapPos();
                }

                ImGui.EndTable();
            }
        }
    }

    private void DrawTable(CharacterAnalysisView.FileGroup fileGroup)
    {
        bool isModel = fileGroup.IsModel;
        float scale = ImGuiHelpers.GlobalScale;
        using var table = ImRaii.Table("Analysis", isModel ? 6 : 5,
            ImGuiTableFlags.Sortable | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.BordersOuter | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.PadOuterX | ImGuiTableFlags.NoHostExtendX,
            new Vector2(-1f, 0f));
        if (!table)
            return;

        if (isModel)
        {
            ImGui.TableSetupColumn("##select", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort, 32f * scale);
            ImGui.TableSetupColumn("Model", ImGuiTableColumnFlags.WidthFixed, 300f * scale);
            ImGui.TableSetupColumn("Slot", ImGuiTableColumnFlags.WidthFixed, 120f * scale);
            ImGui.TableSetupColumn("Triangles", ImGuiTableColumnFlags.WidthFixed, 120f * scale);
            ImGui.TableSetupColumn("Original", ImGuiTableColumnFlags.WidthFixed, 140f * scale);
            ImGui.TableSetupColumn("Compressed", ImGuiTableColumnFlags.WidthFixed, 140f * scale);
        }
        else
        {
            ImGui.TableSetupColumn("Hash", ImGuiTableColumnFlags.WidthFixed, 320f * scale);
            ImGui.TableSetupColumn("Original", ImGuiTableColumnFlags.WidthFixed, 140f * scale);
            ImGui.TableSetupColumn("Compressed", ImGuiTableColumnFlags.WidthFixed, 140f * scale);
            ImGui.TableSetupColumn("File paths", ImGuiTableColumnFlags.WidthFixed, 90f * scale);
            ImGui.TableSetupColumn("Game paths", ImGuiTableColumnFlags.WidthFixed, 90f * scale);
        }

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableHeadersRow();

        var column = CharacterAnalysisView.Column.Default;
        bool ascending = true;
        var sortSpecs = ImGui.TableGetSortSpecs();
        if (!sortSpecs.IsNull && sortSpecs.SpecsCount > 0)
        {
            var spec = sortSpecs.Specs[0];
            ReadOnlySpan<CharacterAnalysisView.Column> columns = isModel
                ? [CharacterAnalysisView.Column.Default, CharacterAnalysisView.Column.Name, CharacterAnalysisView.Column.Slot,
                    CharacterAnalysisView.Column.Triangles, CharacterAnalysisView.Column.OriginalSize, CharacterAnalysisView.Column.CompressedSize]
                : [CharacterAnalysisView.Column.Name, CharacterAnalysisView.Column.OriginalSize, CharacterAnalysisView.Column.CompressedSize,
                    CharacterAnalysisView.Column.FilePaths, CharacterAnalysisView.Column.GamePaths];
            if ((uint)spec.ColumnIndex < (uint)columns.Length)
                column = columns[spec.ColumnIndex];
            ascending = spec.SortDirection != ImGuiSortDirection.Descending;
            sortSpecs.SpecsDirty = false;
        }

        var rows = fileGroup.GetRows(new CharacterAnalysisView.RowOrder(column, ascending, isModel ? _modelSearch : string.Empty));
        float contentHeight = isModel ? ImGui.GetFrameHeight() : ImGui.GetTextLineHeight();
        UiVirtualList.DrawTableRows(rows, UiVirtualListOptions.TableRows(contentHeight), (row, _) => DrawAnalysisFileRow(row, isModel));
    }

    private void DrawAnalysisFileRow(CharacterAnalysisView.FileRow row, bool isModel)
    {
        var item = row.Entry;
        bool selected = string.Equals(row.Key, _selectedFileKey, StringComparison.Ordinal);
        uint defaultTextColor = ImGui.GetColorU32(ImGuiCol.Text);
        if (selected || !item.IsComputed)
        {
            uint background = UiSharedService.Color(UIColors.Get(selected ? "LightlessYellow" : "DimRed"));
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, background);
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, background);
        }

        ImGui.TableNextColumn();
        if (isModel)
        {
            using var id = ImRaii.PushId(row.Key);
            var marked = _selectedModelKeys.Contains(item.Hash);
            if (UiSharedService.CheckboxWithBorder("##model-select", ref marked, UIColors.Get("LightlessOrange"), 1.5f))
            {
                if (marked)
                    _selectedModelKeys.Add(item.Hash);
                else
                    _selectedModelKeys.Remove(item.Hash);
            }
            UiSharedService.AttachToolTip("Mark model for batch decimation.");
            ImGui.TableNextColumn();
        }

        using var textColor = ImRaii.PushColor(ImGuiCol.Text, new Vector4(0, 0, 0, 1), selected);
        using var missingColor = ImRaii.PushColor(ImGuiCol.Text, new Vector4(1, 1, 1, 1), !item.IsComputed);
        ImGui.TextUnformatted(row.Name);
        if (ImGui.IsItemClicked())
            _selectedFileKey = selected ? string.Empty : row.Key;

        if (isModel)
        {
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                using var tooltipColor = ImRaii.PushColor(ImGuiCol.Text, defaultTextColor);
                UiSharedService.DrawLightlessTooltipText($"Hash: {item.Hash}");
            }

            ImGui.TableNextColumn();
            _ffxivCategoryIconService.DrawCategoryIcon(row.Slot);
            ImGui.SameLine(0f, 4f * ImGuiHelpers.GlobalScale);
            ImGui.TextUnformatted(row.Slot);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.Triangles > 0 ? item.Triangles.ToString("N0", CultureInfo.InvariantCulture) : "Pending");
        }

        long original = item.OriginalSize;
        long compressed = item.CompressedSize;
        if (!isModel && compressed <= 0)
            compressed = original;
        bool showSizes = !isModel || item.IsComputed;
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(showSizes && original > 0 ? UiSharedService.ByteToString(original) : "Pending");
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(showSizes && compressed > 0 ? UiSharedService.ByteToString(compressed) : "Pending");

        if (!isModel)
        {
            DrawPathCount(item.FilePaths);
            DrawPathCount(item.GamePaths);
        }

        static void DrawPathCount(IReadOnlyCollection<string> paths)
        {
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(paths.Count.ToString(CultureInfo.InvariantCulture));
            if (paths.Count > 0 && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                UiSharedService.DrawLightlessTooltipText(string.Join(Environment.NewLine, paths));
        }
    }
}
