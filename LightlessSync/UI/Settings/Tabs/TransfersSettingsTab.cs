using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using System.Numerics;

namespace LightlessSync.UI.Settings.Tabs;

public sealed class TransfersSettingsTab
{
    private readonly SettingsContext _ctx;
    private string? _scrollTarget = null;

    private static readonly string[] SectionOrder =
    [
        "Transfer Settings",
        "Transfer UI",
        "Speed Test",
        "Current Transfers",
        "Blocked Transfers",
    ];

    private static readonly DownloadSpeeds[] DownloadSpeedOptions =
    [
        DownloadSpeeds.Bps,
        DownloadSpeeds.KBps,
        DownloadSpeeds.MBps,
    ];

    private readonly SpeedTestSettingsUi _speedTest;

    internal TransfersSettingsTab(SettingsContext ctx, RuntimeScopeWorkTracker workTracker)
    {
        _ctx = ctx;
        _speedTest = new(ctx, workTracker);
    }

    internal static string GetSearchSectionKeywords(string sectionKey)
        => sectionKey switch
        {
            "Transfer Settings" => "upload download bandwidth limit lightspeed parallel limiter alternative transfer xubc7 texture region automatic preference",
            "Transfer UI" => "download upload transfer window progress ui",
            "Speed Test" => "speed test server download upload catalog refresh",
            "Current Transfers" => "current active uploads downloads transfers queue",
            "Blocked Transfers" => "blocked forbidden transfers hashes",
            _ => string.Empty,
        };

    internal static SettingsSearchTarget[] GetSearchTargets(string sectionKey)
        => sectionKey switch
        {
            "Transfer Settings" =>
            [
                SettingsSearchTarget.Create("Bandwidth limits", "global upload download speed byte kb mb limit throughput"),
                SettingsSearchTarget.Create("Lightspeed downloads", "signed cdn direct downloads legacy queued flow xubc7 texture"),
                SettingsSearchTarget.Create("Download region", "region automatic preference download servers"),
                SettingsSearchTarget.Create("Parallel transfer limits", "maximum parallel uploads downloads processing decompression workers slots recommended"),
                SettingsSearchTarget.Create("Parallel transfer limits", "prioritize direct & preferred pairs"),
                SettingsSearchTarget.Create("Pair download limiter", "pair processing limiter concurrent downloads queue apply"),
                SettingsSearchTarget.Create("Alternative upload method", "alternative upload stream one go transfer"),
            ],
            "Transfer UI" =>
            [
                SettingsSearchTarget.Create("Transfer window", "download progress tracker waiting queued downloading decompressing completed"),
                SettingsSearchTarget.Create("World transfer bars", "transfer bars feet players download uploading text width height"), // feet xdd
            ],
            "Speed Test" =>
            [
                SettingsSearchTarget.Create("File server speed test", "download server list speed test throughput update"),
                SettingsSearchTarget.Create("File server speed test", "server catalog refresh"),
                SettingsSearchTarget.Create("Results", "speed test results server throughput complete"),
            ],
            _ => [],
        };

    public void FocusSection(string label)
    {
        _scrollTarget = label;
    }

    public void OnClose()
    {
        _speedTest.Reset();
    }

    public void Draw(ref string lastTab, string? unifiedSection = null)
    {
        lastTab = "Transfers";

        var section = ResolveSection(unifiedSection);
        var accent = UIColors.Get("LightlessPurple");
        _ctx.DrawSearchHighlightHeader(section, section, accent);
        MarkAnchor(section);
        ImGui.Dummy(new Vector2(0f, 8f * ImGuiHelpers.GlobalScale));

        switch (section)
        {
            case "Transfer Settings":
                DrawTransferSettingsPage();
                break;
            case "Transfer UI":
                DrawTransferUiPage();
                break;
            case "Speed Test":
                DrawSpeedTestPage();
                break;
            case "Current Transfers":
                DrawCurrentTransfersPage();
                break;
            case "Blocked Transfers":
                DrawBlockedTransfersPage();
                break;
        }
    }

    private void MarkAnchor(string label)
    {
        if (string.Equals(_scrollTarget, label, StringComparison.Ordinal))
        {
            ImGui.SetScrollHereY(0f);
            _scrollTarget = null;
        }
    }

    private static string ResolveSection(string? unifiedSection)
    {
        return SectionOrder.Contains(unifiedSection ?? string.Empty, StringComparer.Ordinal)
            ? unifiedSection!
            : SectionOrder[0];
    }

    private void DrawTransferSettingsPage()
    {
        DrawBandwidthLimitsCard();
        DrawLightspeedDownloadsCard();
        DrawDownloadRegionCard();
        DrawRecommendedSettingsCard();
        DrawParallelTransferLimitsCard();
        DrawPairLimiterCard();
        DrawAlternativeUploadMethodCard();
    }

    private void DrawBandwidthLimitsCard()
    {
        const string title = "Bandwidth limits";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var cfg = _ctx.ConfigService.Current;
        var uploadSpeedLimit = cfg.UploadSpeedLimitInBytes;
        var uploadSpeedType = cfg.UploadSpeedType;
        var downloadSpeedLimit = cfg.DownloadSpeedLimitInBytes;
        var downloadSpeedType = cfg.DownloadSpeedType;

        DrawSpeedLimitRow(
            layout.ContentStartX,
            layout.ContentWidth,
            "Global upload speed limit",
            "##transfer-upload-speed-limit",
            "##transfer-upload-speed-type",
            ref uploadSpeedLimit,
            ref uploadSpeedType,
            (limit, speedType) =>
            {
                cfg.UploadSpeedLimitInBytes = limit;
                cfg.UploadSpeedType = speedType;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new DownloadLimitChangedMessage());
            });

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawSpeedLimitRow(
            layout.ContentStartX,
            layout.ContentWidth,
            "Global download speed limit",
            "##transfer-download-speed-limit",
            "##transfer-download-speed-type",
            ref downloadSpeedLimit,
            ref downloadSpeedType,
            (limit, speedType) =>
            {
                cfg.DownloadSpeedLimitInBytes = limit;
                cfg.DownloadSpeedType = speedType;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new DownloadLimitChangedMessage());
            });

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Set either limit to 0 for no limit.",
            "These limits control the global upload and download throughput Lightless is allowed to use.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawLightspeedDownloadsCard()
    {
        const string title = "Lightspeed downloads";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var cfg = _ctx.ConfigService.Current;
        var enableDirectDownloads = cfg.UseDirectDownloads;
        var preferXubc7TextureDownloads = cfg.PreferXubc7TextureDownloads;

        if (UiSharedService.ToggleSwitch("##transfer-enable-direct-downloads", ref enableDirectDownloads))
        {
            cfg.UseDirectDownloads = enableDirectDownloads;
            _ctx.ConfigService.Save();
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            UIColors.Get("LightlessGreen"),
            "Uses signed CDN links when available.",
            "Disable this to force the legacy queued download flow.");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawNestedToggleRow(
            layout.ContentStartX,
            "##transfer-prefer-xubc7-textures",
            "Prefer XUBC7 texture downloads",
            ref preferXubc7TextureDownloads,
            value =>
            {
                cfg.PreferXubc7TextureDownloads = value;
                _ctx.ConfigService.Save();
            });

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Uses server provided optimized texture payloads when available.",
            "Falls back to the normal download path if the server, file, or local runtime does not support it.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawRecommendedSettingsCard()
    {
        const string title = "Recommended transfer settings";
        var cfg = _ctx.ConfigService.Current;
        var layout = BeginSettingsCard(title);
        var accent = UIColors.Get("LightlessPurple");
        var recommendation = TransferConcurrencyLimits.Recommended;
        var physicalCoreCount = TransferConcurrencyLimits.AvailablePhysicalCoreCount;
        var physicalCoreCountKind = TransferConcurrencyLimits.IsPhysicalCoreCountEstimated
            ? "estimated"
            : "detected";
        var physicalCoreLabel = physicalCoreCount == 1 ? "core" : "cores";

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        SetCardContentStart(layout.ContentStartX);
        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.FileImport, "Apply recommended transfer settings##transfer"))
        {
            cfg.ParallelDownloads = recommendation.ParallelDownloads;
            cfg.DownloadDecompressionConcurrency = recommendation.ProcessingWorkers;
            cfg.MaxConcurrentPairApplications = recommendation.ConcurrentPairs;
            _ctx.ConfigService.Save();
            _ctx.Mediator.Publish(new DownloadLimitChangedMessage());
            _ctx.Mediator.Publish(new PairProcessingLimitChangedMessage());
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            $"Based on {physicalCoreCount} {physicalCoreCountKind} physical {physicalCoreLabel}: "
            + $"{recommendation.ParallelDownloads} max parallel downloads, "
            + $"{recommendation.ProcessingWorkers} processing workers, "
            + $"{recommendation.ConcurrentPairs} concurrent pair operations.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawParallelTransferLimitsCard()
    {
        const string title = "Parallel transfer limits";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var cfg = _ctx.ConfigService.Current;
        var maxParallelDownloads = TransferConcurrencyLimits.ClampParallelDownloads(cfg.ParallelDownloads);
        var downloadDecompressionConcurrency = TransferConcurrencyLimits.ClampDownloadDecompressionConcurrency(cfg.DownloadDecompressionConcurrency);
        var maxParallelUploads = cfg.ParallelUploads;
        var prioritizeDirectAndPreferredPairs = cfg.PrioritizeDirectAndPreferredPairDownloads;

        SetCardContentStart(layout.ContentStartX);
        if (UiSharedService.SliderInt(
                "Maximum Parallel Downloads##transfer",
                ref maxParallelDownloads,
                TransferConcurrencyLimits.MinParallelDownloads,
                TransferConcurrencyLimits.MaxParallelDownloads))
        {
            cfg.ParallelDownloads = maxParallelDownloads;
            _ctx.ConfigService.Save();
            _ctx.Mediator.Publish(new DownloadLimitChangedMessage());
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Controls how many download slots can be active at once.");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawNestedToggleRow(
            layout.ContentStartX,
            "##transfer-prioritize-direct-preferred",
            "Prioritize direct & preferred pairs",
            ref prioritizeDirectAndPreferredPairs,
            value =>
            {
                cfg.PrioritizeDirectAndPreferredPairDownloads = value;
                _ctx.ConfigService.Save();
            });

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "When download slots are contended, direct pairs and pairs with preferred permissions get slots first.");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        SetCardContentStart(layout.ContentStartX);
        if (UiSharedService.SliderInt(
                "Download Processing Workers##transfer",
                ref downloadDecompressionConcurrency,
                TransferConcurrencyLimits.MinDownloadDecompressionConcurrency,
                TransferConcurrencyLimits.MaxDownloadDecompressionConcurrency))
        {
            cfg.DownloadDecompressionConcurrency = downloadDecompressionConcurrency;
            _ctx.ConfigService.Save();
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Controls how many downloaded files may decode or transcode at the same time.",
            "Higher values can finish many files sooner, but use more CPU while decompression is active.");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        SetCardContentStart(layout.ContentStartX);
        if (UiSharedService.SliderInt("Maximum Parallel Uploads##transfer", ref maxParallelUploads, 1, 8))
        {
            cfg.ParallelUploads = maxParallelUploads;
            _ctx.ConfigService.Save();
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Controls how many uploads can run at once.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawPairLimiterCard()
    {
        const string title = "Pair download limiter";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var cfg = _ctx.ConfigService.Current;
        var enabled = cfg.EnablePairProcessingLimiter;
        var maxConcurrentPairApplications = TransferConcurrencyLimits.ClampConcurrentPairApplications(
            cfg.MaxConcurrentPairApplications);

        if (UiSharedService.ToggleSwitch("##transfer-enable-pair-limiter", ref enabled))
        {
            cfg.EnablePairProcessingLimiter = enabled;
            _ctx.ConfigService.Save();
            _ctx.Mediator.Publish(new PairProcessingLimitChangedMessage());
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Staggers pair downloads to avoid large network and game lag caused by attempting to download everyone at once.");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        using (ImRaii.Disabled(!enabled))
        {
            SetCardContentStart(layout.ContentStartX);
            if (UiSharedService.SliderInt(
                    "Maximum Concurrent Downloads / Applications##transfer",
                    ref maxConcurrentPairApplications,
                    TransferConcurrencyLimits.MinConcurrentPairApplications,
                    TransferConcurrencyLimits.MaxConcurrentPairApplications))
            {
                cfg.MaxConcurrentPairApplications = maxConcurrentPairApplications;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new PairProcessingLimitChangedMessage());
            }
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Controls how many pair downloads and applications can run simultaneously when the limiter is enabled.");

        var limiterSnapshot = _ctx.PairProcessingLimiter.GetSnapshot();
        AddSettingsCardSectionSpacing(layout.ContentStartX);
        SetCardContentStart(layout.ContentStartX);
        if (limiterSnapshot.IsEnabled)
        {
            var queueColor = limiterSnapshot.Waiting > 0 ? ImGuiColors.DalamudYellow : ImGuiColors.DalamudGrey;
            var queueText = $"Pair queue {limiterSnapshot.InFlight}/{limiterSnapshot.CombinedLimit}";
            queueText += $" (downloads {limiterSnapshot.ActiveDownloads}/{limiterSnapshot.DownloadLimit}, "
                + $"applications {limiterSnapshot.ActiveApplications}/{limiterSnapshot.ApplicationLimit}";
            queueText += limiterSnapshot.Waiting > 0
                ? $", {limiterSnapshot.Waiting} waiting)"
                : ")";
            ImGui.TextColored(queueColor, queueText);
        }
        else
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, "Pair apply limiter is disabled.");
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawAlternativeUploadMethodCard()
    {
        const string title = "Alternative upload method";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var cfg = _ctx.ConfigService.Current;
        var useAlternativeUpload = cfg.UseAlternativeFileUpload;

        if (UiSharedService.ToggleSwitch("##transfer-use-alternative-upload", ref useAlternativeUpload))
        {
            cfg.UseAlternativeFileUpload = useAlternativeUpload;
            _ctx.ConfigService.Save();
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            UIColors.Get("LightlessYellow"),
            "Attempts to upload files in one go instead of as a stream.",
            "Typically not necessary. Use it only if you have upload issues.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawTransferUiPage()
    {
        DrawTransferWindowCard();
        DrawTransferBarsCard();
    }

    private void DrawTransferWindowCard()
    {
        const string title = "Transfer window";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var cfg = _ctx.ConfigService.Current;
        var showTransferWindow = cfg.ShowTransferWindow;
        var editTransferWindowPosition = _ctx.UiShared.EditTrackerPosition;
        var showPlayerLinesTransferWindow = cfg.ShowPlayerLinesTransferWindow;
        var showPlayerSpeedBarsTransferWindow = cfg.ShowPlayerSpeedBarsTransferWindow;

        if (UiSharedService.ToggleSwitch("##transfer-show-window", ref showTransferWindow))
        {
            cfg.ShowTransferWindow = showTransferWindow;
            _ctx.ConfigService.Save();
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Shows a separate transfer window with the current progress of outstanding downloads.",
            "The upper progress bar shows download status. The bottom progress bar shows files ready to apply after processing.");

        using (ImRaii.Disabled(!showTransferWindow))
        {
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##transfer-edit-window-position",
                "Edit transfer window position",
                ref editTransferWindowPosition,
                value => _ctx.UiShared.EditTrackerPosition = value);

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##transfer-show-player-lines",
                "Show player lines in the transfer window",
                ref showPlayerLinesTransferWindow,
                value =>
                {
                    cfg.ShowPlayerLinesTransferWindow = value;
                    if (!value)
                    {
                        cfg.ShowPlayerSpeedBarsTransferWindow = false;
                        showPlayerSpeedBarsTransferWindow = false;
                    }
                    _ctx.ConfigService.Save();
                });

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            using (ImRaii.Disabled(!showPlayerLinesTransferWindow))
            {
                DrawNestedToggleRow(
                    layout.ContentStartX,
                    "##transfer-show-player-speed-bars",
                    "Show download bars in player lines",
                    ref showPlayerSpeedBarsTransferWindow,
                    value =>
                    {
                        cfg.ShowPlayerSpeedBarsTransferWindow = value;
                        _ctx.ConfigService.Save();
                    });
            }
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawTransferBarsCard()
    {
        const string title = "World transfer bars";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var cfg = _ctx.ConfigService.Current;
        var showTransferBars = cfg.ShowTransferBars;
        var transferBarShowText = cfg.TransferBarsShowText;
        var transferBarWidth = cfg.TransferBarsWidth;
        var transferBarHeight = cfg.TransferBarsHeight;
        var showUploading = cfg.ShowUploading;
        var showUploadingBigText = cfg.ShowUploadingBigText;

        if (UiSharedService.ToggleSwitch("##transfer-show-world-bars", ref showTransferBars))
        {
            cfg.ShowTransferBars = showTransferBars;
            _ctx.ConfigService.Save();
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Renders transfer progress bars at the feet of players while their data is downloading.",
            "You can also show uploading state below players that are currently sending data.");

        using (ImRaii.Disabled(!showTransferBars))
        {
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##transfer-bar-show-text",
                "Show download text",
                ref transferBarShowText,
                value =>
                {
                    cfg.TransferBarsShowText = value;
                    _ctx.ConfigService.Save();
                });

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            SetCardContentStart(layout.ContentStartX);
            if (UiSharedService.SliderInt("Transfer Bar Width##transfer", ref transferBarWidth, 10, 500))
            {
                cfg.TransferBarsWidth = transferBarWidth;
                _ctx.ConfigService.Save();
            }

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            SetCardContentStart(layout.ContentStartX);
            if (UiSharedService.SliderInt("Transfer Bar Height##transfer", ref transferBarHeight, 2, 50))
            {
                cfg.TransferBarsHeight = transferBarHeight;
                _ctx.ConfigService.Save();
            }

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##transfer-show-uploading",
                "Show 'Uploading' text below players that are currently uploading",
                ref showUploading,
                value =>
                {
                    cfg.ShowUploading = value;
                    _ctx.ConfigService.Save();
                });

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            using (ImRaii.Disabled(!showUploading))
            {
                DrawNestedToggleRow(
                    layout.ContentStartX,
                    "##transfer-show-uploading-big-text",
                    "Large font for 'Uploading' text",
                    ref showUploadingBigText,
                    value =>
                    {
                        cfg.ShowUploadingBigText = value;
                        _ctx.ConfigService.Save();
                    });
            }
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Width controls how wide the transfer bars can render.",
            "Height controls the bar thickness. The text option shows downloaded MiB in the bar itself.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawSpeedTestPage()
    {
        const string title = "File server speed test";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        SetCardContentStart(layout.ContentStartX);
        FileTransferCatalogSnapshot catalog = SettingsHelper.DrawDownloadServerCatalog(_ctx, layout.ContentWidth);
        AddSettingsCardSectionSpacing(layout.ContentStartX);
        SetCardContentStart(layout.ContentStartX);
        IReadOnlyList<string>? results = _speedTest.DrawControls(catalog);
        EndSettingsCard(title, accent, layout);
        if (results is not null)
            DrawSpeedTestResultsCard(results);
    }

    private void DrawSpeedTestResultsCard(IReadOnlyList<string> results)
    {
        const string title = "Results";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        if (results.Count > 0)
        {
            foreach (string result in results)
            {
                SetCardContentStart(layout.ContentStartX);
                UiSharedService.TextWrapped(result);
            }
        }
        else
        {
            SetCardContentStart(layout.ContentStartX);
            ImGui.TextUnformatted("Speed test completed with no results.");
        }
        EndSettingsCard(title, accent, layout);
    }

    private void DrawCurrentTransfersPage()
    {
        PruneInvalidDownloads();

        var uploadsSnapshot = _ctx.FileTransferManager.GetCurrentUploadsSnapshot();
        var hasDownloads = _ctx.CurrentDownloads.Any(kvp => kvp.Value.Statuses.Count > 0);
        if (uploadsSnapshot.Count == 0 && !hasDownloads)
        {
            DrawConnectionRequiredCard(
                "Transfer queues",
                "There are no active uploads or downloads right now.");
            return;
        }

        DrawUploadsCard(uploadsSnapshot);
        DrawDownloadsCard();
    }

    private void DrawUploadsCard(IReadOnlyList<FileTransfer> uploadsSnapshot)
    {
        const string title = "Uploads";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var activeUploads = uploadsSnapshot.Count(static transfer => !transfer.IsTransferred);
        var uploadSlotLimit = Math.Clamp(_ctx.ConfigService.Current.ParallelUploads, 1, 8);

        SetCardContentStart(layout.ContentStartX);
        ImGui.TextColored(UIColors.Get("LightlessBlue"), $"Slots {activeUploads}/{uploadSlotLimit} active");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        if (uploadsSnapshot.Count == 0)
        {
            SetCardContentStart(layout.ContentStartX);
            ImGui.TextColored(ImGuiColors.DalamudGrey, "No active uploads.");
        }
        else
        {
            DrawTransferTable(3, "UploadsTable", () =>
            {
                ImGui.TableSetupColumn("File", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Uploaded", ImGuiTableColumnFlags.WidthFixed, 120f * ImGuiHelpers.GlobalScale);
                ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthFixed, 120f * ImGuiHelpers.GlobalScale);
                ImGui.TableHeadersRow();

                foreach (var transfer in uploadsSnapshot)
                {
                    var color = UiSharedService.UploadColor((transfer.Transferred, transfer.Total));
                    using var textColor = ImRaii.PushColor(ImGuiCol.Text, color);
                    ImGui.TableNextRow();
                    ImGui.TableSetColumnIndex(0);
                    if (transfer is UploadFileTransfer uploadTransfer)
                    {
                        ImGui.TextUnformatted(uploadTransfer.LocalFile);
                    }
                    else
                    {
                        ImGui.TextUnformatted(transfer.Hash);
                    }

                    ImGui.TableSetColumnIndex(1);
                    ImGui.TextUnformatted(UiSharedService.ByteToString(transfer.Transferred));
                    ImGui.TableSetColumnIndex(2);
                    ImGui.TextUnformatted(UiSharedService.ByteToString(transfer.Total));
                }
            });
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawDownloadsCard()
    {
        const string title = "Downloads";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var hasDownloads = _ctx.CurrentDownloads.Any(kvp => kvp.Value.Statuses.Count > 0);

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        if (!hasDownloads)
        {
            SetCardContentStart(layout.ContentStartX);
            ImGui.TextColored(ImGuiColors.DalamudGrey, "No active downloads.");
        }
        else
        {
            DrawTransferTable(4, "DownloadsTable", () =>
            {
                ImGui.TableSetupColumn("User", ImGuiTableColumnFlags.WidthFixed, 180f * ImGuiHelpers.GlobalScale);
                ImGui.TableSetupColumn("Server", ImGuiTableColumnFlags.WidthFixed, 160f * ImGuiHelpers.GlobalScale);
                ImGui.TableSetupColumn("Files", ImGuiTableColumnFlags.WidthFixed, 90f * ImGuiHelpers.GlobalScale);
                ImGui.TableSetupColumn("Download", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableHeadersRow();

                foreach (var transfer in _ctx.CurrentDownloads.ToArray())
                {
                    var userName = transfer.Value.Name;
                    foreach (var entry in transfer.Value.Statuses)
                    {
                        var color = UiSharedService.UploadColor((entry.Value.TransferredBytes, entry.Value.TotalBytes));
                        using var textColor = ImRaii.PushColor(ImGuiCol.Text, color);

                        ImGui.TableNextRow();
                        ImGui.TableSetColumnIndex(0);
                        ImGui.TextUnformatted(userName);
                        ImGui.TableSetColumnIndex(1);
                        ImGui.TextUnformatted(entry.Key);
                        ImGui.TableSetColumnIndex(2);
                        ImGui.TextUnformatted($"{entry.Value.TransferredFiles}/{entry.Value.TotalFiles}");
                        ImGui.TableSetColumnIndex(3);
                        ImGui.TextUnformatted(
                            $"{UiSharedService.ByteToString(entry.Value.TransferredBytes)}/{UiSharedService.ByteToString(entry.Value.TotalBytes)}");
                    }
                }
            });
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawBlockedTransfersPage()
    {
        const string title = "Blocked transfers";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var blockedTransfers = _ctx.FileTransferOrchestrator.GetForbiddenTransfersSnapshot();

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Files that cannot be transferred through Lightless appear here.",
            "Local file paths mean uploads were blocked. Hashes mean downloads were blocked. Acquire the mod through other means or reduce files that exceed the upload limit.");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        if (blockedTransfers.Count == 0)
        {
            SetCardContentStart(layout.ContentStartX);
            ImGui.TextColored(ImGuiColors.DalamudGrey, "No forbidden transfers are currently tracked.");
        }
        else
        {
            DrawTransferTable(2, "BlockedTransfersTable", () =>
            {
                ImGui.TableSetupColumn("Hash/Filename", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Reason", ImGuiTableColumnFlags.WidthFixed, 220f * ImGuiHelpers.GlobalScale);
                ImGui.TableHeadersRow();

                foreach (var item in blockedTransfers)
                {
                    ImGui.TableNextRow();
                    ImGui.TableSetColumnIndex(0);
                    if (item is UploadFileTransfer transfer)
                    {
                        ImGui.TextUnformatted(transfer.LocalFile);
                    }
                    else
                    {
                        ImGui.TextUnformatted(item.Hash);
                    }

                    ImGui.TableSetColumnIndex(1);
                    ImGui.TextUnformatted(item.ForbiddenBy);
                }
            });
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawTransferTable(int columnCount, string id, Action drawRows)
    {
        var scale = ImGuiHelpers.GlobalScale;
        using var tableStyle = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(8f * scale, 6f * scale));
        using var table = ImRaii.Table(id, columnCount, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
        if (table)
        {
            drawRows();
        }
    }

    private void DrawConnectionRequiredCard(string title, params string[] sections)
    {
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, sections);
        EndSettingsCard(title, accent, layout);
    }

    private void DrawSpeedLimitRow(
        float contentStartX,
        float contentWidth,
        string label,
        string inputId,
        string comboId,
        ref int limitValue,
        ref DownloadSpeeds speedType,
        Action<int, DownloadSpeeds> onChanged)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var comboWidth = 100f * scale;
        var inputWidth = 110f * scale;
        var labelWidth = MathF.Max(180f * scale, contentWidth - inputWidth - comboWidth - (18f * scale));

        SetCardContentStart(contentStartX);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);

        ImGui.SameLine(contentStartX + labelWidth);
        ImGui.SetNextItemWidth(inputWidth);
        using (SettingsInput.PushStyle())
        {
            if (ImGui.InputInt(inputId, ref limitValue))
            {
                onChanged(limitValue, speedType);
            }
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(comboWidth);
        using var combo = UiSharedService.BeginCombo(comboId, GetDownloadSpeedLabel(speedType));
        if (combo)
        {
            foreach (var option in DownloadSpeedOptions)
            {
                var isSelected = option == speedType;
                if (ImGui.Selectable(GetDownloadSpeedLabel(option), isSelected))
                {
                    speedType = option;
                    onChanged(limitValue, speedType);
                }

                if (isSelected)
                {
                    ImGui.SetItemDefaultFocus();
                }
            }
        }
    }

    private static string GetDownloadSpeedLabel(DownloadSpeeds speed)
    {
        return speed switch
        {
            DownloadSpeeds.Bps => "Byte/s",
            DownloadSpeeds.KBps => "KB/s",
            DownloadSpeeds.MBps => "MB/s",
            _ => throw new NotSupportedException(),
        };
    }

    private static void DrawNestedToggleRow(float contentStartX, string id, string label, ref bool value, Action<bool> onChanged)
        => SettingsToggleRow.Draw(contentStartX, id, label, ref value, onChanged);

    private readonly record struct SettingsCardLayout(
        SettingsCardStyle Style,
        Vector2 Min,
        float Width,
        float Scale,
        float ContentStartX,
        float ContentWidth);

    private static SettingsCardLayout BeginSettingsCard(string title)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var style = new SettingsCardStyle();
        var min = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var contentInsetX = style.ContentInsetX * scale;
        var contentWidth = MathF.Max(1f, width - (contentInsetX * 2f));
        var contentStartX = ImGui.GetCursorPosX() + contentInsetX;

        ImGui.Dummy(new Vector2(0f, SettingsCard.CalcHeaderReserve(title, style)));
        SetCardContentStart(contentStartX);
        return new SettingsCardLayout(style, min, width, scale, contentStartX, contentWidth);
    }

    private void EndSettingsCard(string title, Vector4 accent, in SettingsCardLayout layout)
    {
        ImGui.Dummy(new Vector2(0f, layout.Style.BottomPadding * layout.Scale));
        var cardMax = new Vector2(layout.Min.X + layout.Width, ImGui.GetItemRectMax().Y);
        _ctx.RegisterSearchHighlight(title, accent, layout.Min, cardMax);
        SettingsCardScope.DrawBackgroundCard(title, accent, layout.Min, cardMax, layout.Style);
    }

    private static void AddSettingsCardSectionSpacing(float contentStartX)
    {
        ImGui.Dummy(new Vector2(0f, ImGui.GetStyle().ItemSpacing.Y));
        SetCardContentStart(contentStartX);
    }

    private static void SetCardContentStart(float contentStartX)
    {
        ImGui.SetCursorPosX(contentStartX);
    }

    private static void DrawSettingsCardInfoCallout(float contentStartX, float contentWidth, params string[] sections)
        => DrawSettingsCardInfoCallout(contentStartX, contentWidth, UIColors.Get("LightlessPurpleActive"), sections);

    private static void DrawSettingsCardInfoCallout(float contentStartX, float contentWidth, Vector4 accent, params string[] sections)
    {
        AddSettingsCardSectionSpacing(contentStartX);
        InfoCallout.Draw(sections, accent, contentWidth, InfoCalloutStyle.InsideCard);
    }

    private void PruneInvalidDownloads()
    {
        foreach (var download in _ctx.CurrentDownloads.ToArray())
        {
            if (download.Value.Statuses.Count > 0)
            {
                continue;
            }

            _ctx.CurrentDownloads.TryRemove(download.Key, out _);
        }
    }

    private void DrawDownloadRegionCard()
    {
        const string title = "Download region";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        SetCardContentStart(layout.ContentStartX);
        RoutingSettingsUi.DrawRegion(_ctx, layout.ContentWidth);
        EndSettingsCard(title, accent, layout);
    }
}