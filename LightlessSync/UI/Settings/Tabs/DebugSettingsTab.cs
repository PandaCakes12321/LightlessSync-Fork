using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Lifestream.Enums;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.UI.Optimization;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace LightlessSync.UI.Settings.Tabs;

public sealed class DebugSettingsTab
{
    private static readonly SettingsCardStyle DebugFilterCardStyle = new()
    {
        TopPadding = 9f,
        BottomPadding = 10f,
        HeaderGap = 8f,
        ContentInsetX = 12f,
        Rounding = 7f,
        BorderAlpha = 0.30f,
    };

    private readonly record struct DebugCardLayout(
        SettingsCardStyle Style,
        Vector2 Min,
        float Width,
        float Scale,
        float ContentStartX,
        float ContentWidth);

    private readonly record struct PairDebugCounts(int Total, int Visible, int Online, int Filtered);

    private readonly SettingsContext _ctx;
    private string? _debugScrollTarget = null;

    private static readonly string[] _sectionOrder =
    [
        "Performance Logging",
        "Tracking Stats",
        "PAP Strip Test",
        "Shard Health",
        "Pair Diagnostics",
    ];

    private string _debugPapInputPath = string.Empty;
    private string _debugPapOutputPath = string.Empty;
    private int _debugPapMaxBoneCount = 100;
    private readonly ValueProgress<string> _debugPapStripProgress = new();
    private Task? _debugPapStripTask;

    private string _pairDebugFilter = string.Empty;
    private bool _pairDebugVisibleOnly = true;
    private bool _pairDiagnosticsEnabled;
    private string? _selectedPairDebugUid;
    private DateTime _nextTrackingUiStatsAt = DateTime.MinValue;
    private ActorObjectService.TrackingStats _trackingUiStats = default;
    private PairUiStats _pairUiStats = default;
    private Task<string?>? _pairClipboardTask;
    private bool IsPairClipboardBusy => _pairClipboardTask is { IsCompleted: false };


    private static readonly JsonSerializerOptions DebugJsonOptions = new() { WriteIndented = true };

    public DebugSettingsTab(SettingsContext ctx)
    {
        _ctx = ctx;
    }

    internal static string GetSearchSectionKeywords(string sectionKey)
        => sectionKey switch
        {
            "Performance Logging" => "debug log logging performance counters stats xllog clipboard modified game files lod",
            "Tracking Stats" => "actor tracking stats pair tracking rendered players companions hooks gpose pending hash",
            "PAP Strip Test" => "pap strip test animation bones decompress recompress havok batch",
            "Shard Health" => "shard health statistics scores failures host blacklist download tuning",
            "Pair Diagnostics" => "pair diagnostics debug information visibility handlers events penumbra collection dump",
            _ => string.Empty,
        };

    internal static SettingsSearchTarget[] GetSearchTargets(string sectionKey)
        => sectionKey switch
        {
            "Performance Logging" =>
            [
                SettingsSearchTarget.ForSection("Performance Logging", "Log Level", "log level trace debug information warning error"),
                SettingsSearchTarget.ForSection("Performance Logging", "Log Performance Counters", "performance counters stats logging"),
                SettingsSearchTarget.ForSection("Performance Logging", "Verbose Diagnostic Logging", "verbose diagnostic logging"),
                SettingsSearchTarget.ForSection("Performance Logging", "Print Performance Stats to /xllog", "print performance stats xllog"),
                SettingsSearchTarget.ForSection("Performance Logging", "Copy Performance Stats to Clipboard", "copy performance stats clipboard"),
                SettingsSearchTarget.ForSection("Performance Logging", "Do not notify for modified game files or enabled LOD", "modified game files lod notification unsupported"),
                SettingsSearchTarget.ForSection("Performance Logging", "Open Performance Graph", "performance graph metrics chart chartline"),
            ],
            "Tracking Stats" =>
            [
                SettingsSearchTarget.ForSection("Tracking Stats", "Actor Tracking", "actor tracking stats players gpose visible hashes rendered players companions hooks"),
                SettingsSearchTarget.ForSection("Tracking Stats", "Pairs / Handlers", "pairs handlers statistics online paused direct visible groups handlers visible deleting applying downloading"),
            ],
            "PAP Strip Test" =>
            [
                SettingsSearchTarget.ForSection("PAP Strip Test", "Run PAP Strip", "pap strip test animation bones decompress recompress havok"),
                SettingsSearchTarget.ForSection("PAP Strip Test", "Max bone count", "max bone count bones skeleton pap strip"),
            ],
            "Shard Health" =>
            [
                SettingsSearchTarget.ForSection("Shard Health", "Shard Health Statistics", "shard health scores failures host blacklist download tuning smoothed b/s"),
            ],
            "Pair Diagnostics" =>
            [
                SettingsSearchTarget.ForSection("Pair Diagnostics", "Enable Pair Diagnostics", "pair diagnostics debug information visibility handlers events penumbra collection dump"),
            ],
            _ => [],
        };

    public void FocusSection(string label)
    {
        _debugScrollTarget = label;
    }

    public void OnClose()
        => _pairClipboardTask = null;

    public void Draw(ref string lastTab, string? unifiedSection = null)
    {
        if (TakePairClipboardResult() is { } clipboard)
            ImGui.SetClipboardText(clipboard);

        lastTab = "Debug";

        var section = ResolveSection(unifiedSection);
        var accent = UIColors.Get("LightlessYellow");
        _ctx.DrawSearchHighlightHeader(section, "Debug", accent);
        MarkDebugAnchor(section);
        ImGuiHelpers.ScaledDummy(10);

        switch (section)
        {
            case "Performance Logging":
                DrawPerformanceLoggingSection();
                break;
            case "Tracking Stats":
                DrawTrackingStatsSection();
                break;
            case "PAP Strip Test":
#if DEBUG
                DrawPapStripSection();
#endif
                break;
            case "Shard Health":
                DrawShardHealthSection();
                break;
            case "Pair Diagnostics":
                DrawPairDiagnosticsSection();
                break;
        }
    }

    private static string ResolveSection(string? unifiedSection)
        => _sectionOrder.Contains(unifiedSection ?? string.Empty, StringComparer.Ordinal)
            ? unifiedSection!
            : _sectionOrder[0];

    private void DrawPerformanceLoggingSection()
    {

#if DEBUG
        DrawDebugOnlySection();
#endif

        _ctx.UiShared.DrawCombo("Log Level", Enum.GetValues<LogLevel>(), (l) => l.ToString(), (l) =>
        {
            _ctx.ConfigService.Current.LogLevel = l;
            _ctx.ConfigService.Save();
        }, _ctx.ConfigService.Current.LogLevel);

        DrawPerformanceCounterCard();
        ImGuiHelpers.ScaledDummy(8f);
        DrawVerboseDiagnosticLoggingCard();
        ImGuiHelpers.ScaledDummy(8f);

        bool stopWhining = _ctx.ConfigService.Current.DebugStopWhining;
        if (UiSharedService.ToggleSwitch("Do not notify for modified game files or enabled LOD", ref stopWhining))
        {
            _ctx.ConfigService.Current.DebugStopWhining = stopWhining;
            _ctx.ConfigService.Save();
        }

        _ctx.UiShared.DrawHelpText(
            "Having modified game files will still mark your logs with UNSUPPORTED and you will not receive support, message shown or not." +
            UiSharedService.TooltipSeparator
            + "Keeping LOD enabled can lead to more crashes. Use at your own risk.");
    }

    private void DrawPerformanceCounterCard()
    {
        const string title = "Log Performance Counters";
        var accent = UIColors.Get("LightlessYellow");
        var layout = BeginDebugCard(title);
        SetDebugCardContentStart(layout.ContentStartX);

        bool enabled = _ctx.ConfigService.Current.LogPerformance;
        if (UiSharedService.ToggleSwitch("##logPerformanceCounters", ref enabled, accent))
        {
            _ctx.ConfigService.Current.LogPerformance = enabled;
            _ctx.ConfigService.Save();
        }

        DrawDebugCardInfoCallout(layout,
            "Enabling this can incur a slight performance impact. Enabling this for extended periods is not recommended.");

        AddDebugCardSpacing(layout.ContentStartX);
        using (ImRaii.Disabled(!enabled))
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.StickyNote, "Print Performance Stats to /xllog"))
            {
                _ctx.PerformanceCollector.PrintPerformanceStats();
            }

            ImGui.SameLine();
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.StickyNote, "Print Performance Stats (last 60s) to /xllog"))
            {
                _ctx.PerformanceCollector.PrintPerformanceStats(60);
            }

            SetDebugCardContentStart(layout.ContentStartX);
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Copy, "Copy Performance Stats to Clipboard"))
            {
                ImGui.SetClipboardText(_ctx.PerformanceCollector.GetPerformanceStatsText());
            }

            ImGui.SameLine();
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Copy, "Copy Performance Stats (last 60s) to Clipboard"))
            {
                ImGui.SetClipboardText(_ctx.PerformanceCollector.GetPerformanceStatsText(60));
            }

            SetDebugCardContentStart(layout.ContentStartX);
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.ChartLine, "Open Performance Graph"))
            {
                _ctx.Mediator.Publish(new UiToggleMessage(typeof(PerformanceGraphUi)));
            }
        }

        EndDebugCard(title, accent, layout);
    }

    private void DrawVerboseDiagnosticLoggingCard()
    {
        const string title = "Verbose Diagnostic Logging";
        var accent = UIColors.Get("LightlessYellow");
        var layout = BeginDebugCard(title);
        SetDebugCardContentStart(layout.ContentStartX);

        bool enabled = _ctx.ConfigService.Current.VerboseDiagnosticLogging;
        if (UiSharedService.ToggleSwitch("##verboseDiagnosticLogging", ref enabled, accent))
        {
            _ctx.ConfigService.Current.VerboseDiagnosticLogging = enabled;
            _ctx.ConfigService.Save();
        }

        DrawDebugCardInfoCallout(layout,
            "Logs more stuff, only enable for syncing issue diagnostics.");

        EndDebugCard(title, accent, layout);
    }

    private void DrawShardHealthSection()
    {
        DrawShardHealthPanel();
    }

    private void DrawPairDiagnosticsSection()
    {
        DrawPairDebugPanel();
    }

#if DEBUG
    private void DrawDebugOnlySection()
    {
        using (var tree = ImRaii.TreeNode("Current character data snapshot"))
        {
            if (tree)
            {
                ImGui.TextUnformatted(_ctx.CharacterDataSnapshotProvider.CurrentSnapshotJson
                    ?? "No character data snapshot available.");
            }
        }

        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Copy, "[DEBUG] Copy current Character Data snapshot to clipboard"))
        {
            ImGui.SetClipboardText(_ctx.CharacterDataSnapshotProvider.CurrentSnapshotJson
                ?? "ERROR: No character data snapshot available, cannot copy.");
        }

        UiSharedService.AttachToolTip("Use this when reporting mods being rejected from the server.");

        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.WeightHanging, "[DEBUG] Test size limit rejection notification"))
        {
            _ = _ctx.FileTransferManager.TestSizeLimitNotification();
        }

        UiSharedService.AttachToolTip("Fires the upload size limit notification for a random Penumbra cache file.");

        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Ban, "[DEBUG] Test forbidden upload notification"))
        {
            _ = _ctx.FileTransferManager.TestForbiddenUploadNotification();
        }

        UiSharedService.AttachToolTip("Fires the server rejected upload notification for a random Penumbra cache file.");

        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Home, "Teleport to Limsa [LIFESTREAM TEST]") && _ctx.IpcManager.Lifestream.APIAvailable)
        {
            _ctx.IpcManager.Lifestream.ExecuteLifestreamCommand("limsa");
        }

        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Home, "Teleport to JoyHouse [LIFESTREAM TEST]") && _ctx.IpcManager.Lifestream.APIAvailable)
        {
            var twintania = _ctx.DalamudUtilService.WorldData.Value
               .FirstOrDefault(kvp => kvp.Value.Equals("Twintania", StringComparison.OrdinalIgnoreCase));

            int ward = 29;
            int plot = 7;

            AddressBookEntryTuple addressEntry = (
                Name: "",
                World: (int)twintania.Key,
                City: (int)ResidentialAetheryteKind.Kugane,
                Ward: ward,
                PropertyType: 0,
                Plot: plot,
                Apartment: 1,
                ApartmentSubdivision: false,
                AliasEnabled: false,
                Alias: ""
            );

            _ctx.Logger.LogInformation("going to: {address}", addressEntry);

            _ctx.IpcManager.Lifestream.GoToHousingAddress(addressEntry);
        }

        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Running, "Open Animation Validation Explorer"))
        {
            _ctx.Mediator.Publish(new UiToggleMessage(typeof(AnimationValidationExplorerWindow)));
        }
    }

    private void DrawPapStripSection()
    {
        ImGui.TextUnformatted("PAP Track Strip Test");
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(5);

        ImGuiHelpers.ScaledDummy(10);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(5);
        ImGui.TextUnformatted("");
        ImGui.TextDisabled("Decompress -> strip tracks above max bone index -> recompress -> write output PAP");
        ImGui.TextDisabled("Input can be a single .pap file or a directory (recursively finds all .pap files)");

        ImGui.SetNextItemWidth(300);
        ImGui.InputText("##papinput", ref _debugPapInputPath, 512);
        ImGui.SameLine();
        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.FolderOpen, "Browse Input"))
        {
            _ctx.UiShared.FileDialogManager.OpenFileDialog(
                "Select input PAP", ".pap",
                (success, paths) =>
                {
                    if (success && paths.FirstOrDefault() is string path && !string.IsNullOrWhiteSpace(path))
                    {
                        _debugPapInputPath = path;
                        if (string.IsNullOrWhiteSpace(_debugPapOutputPath))
                            _debugPapOutputPath = Path.Combine(Path.GetDirectoryName(path) ?? "", "stripped_" + Path.GetFileName(path));
                    }
                },
                1, Path.GetDirectoryName(_debugPapInputPath));
        }

        ImGui.SetNextItemWidth(300);
        ImGui.InputText("##papoutput", ref _debugPapOutputPath, 512);
        ImGui.SameLine();
        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Save, "Browse Output"))
        {
            _ctx.UiShared.FileDialogManager.SaveFileDialog(
                "Select output PAP", ".pap", "stripped.pap", ".pap",
                (success, path) =>
                {
                    if (success && !string.IsNullOrWhiteSpace(path))
                        _debugPapOutputPath = path;
                },
                Path.GetDirectoryName(_debugPapOutputPath));
        }

        ImGui.SetNextItemWidth(200);
        ImGui.InputInt("Max bone count", ref _debugPapMaxBoneCount);
        if (_debugPapMaxBoneCount < 1) _debugPapMaxBoneCount = 1;

        using (ImRaii.Disabled(_debugPapStripTask is { IsCompleted: false }
            || string.IsNullOrWhiteSpace(_debugPapInputPath)
            || string.IsNullOrWhiteSpace(_debugPapOutputPath)))
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Cut, "Run PAP Strip"))
            {
                _debugPapStripProgress.Clear();
                var input = _debugPapInputPath;
                var output = _debugPapOutputPath;
                var maxBones = _debugPapMaxBoneCount;
                _debugPapStripTask = Task.Run(async () =>
                {
                    try
                    {
                        var stripFunc = LightlessSync.Services.Animation.PapHavokRuntimeService.DebugStripPapFunc;
                        if (stripFunc == null)
                        {
                            _debugPapStripProgress.Report("PapHavokRuntimeService not initialized");
                            return;
                        }

                        if (Directory.Exists(input))
                        {
                            var papFiles = Directory.GetFiles(input, "*.pap", SearchOption.AllDirectories);
                            if (papFiles.Length == 0)
                            {
                                _debugPapStripProgress.Report($"No .pap files found in {input}");
                                return;
                            }

                            var ok = 0;
                            var failed = 0;
                            var skipped = 0;
                            var errors = new List<string>();

                            foreach (var papFile in papFiles)
                            {
                                var relativePath = Path.GetRelativePath(input, papFile);
                                var outputFile = Path.Combine(output, relativePath);
                                var outputDir = Path.GetDirectoryName(outputFile);
                                if (!string.IsNullOrEmpty(outputDir))
                                    Directory.CreateDirectory(outputDir);

                                _debugPapStripProgress.Report($"Processing {ok + failed + skipped + 1}/{papFiles.Length}: {relativePath}...");

                                var result = await stripFunc(papFile, outputFile, maxBones, CancellationToken.None).ConfigureAwait(false);
                                if (result.StartsWith("OK:", StringComparison.Ordinal))
                                {
                                    if (result.Contains("0 track(s) stripped", StringComparison.Ordinal))
                                        skipped++;
                                    else
                                        ok++;
                                }
                                else
                                {
                                    failed++;
                                    if (errors.Count < 10)
                                        errors.Add($"{relativePath}: {result}");
                                }
                            }

                            var summary = $"Batch: {papFiles.Length} files, {ok} stripped, {skipped} unchanged, {failed} failed";
                            if (errors.Count > 0)
                                summary += "\n" + string.Join('\n', errors);
                            _debugPapStripProgress.Report(summary);
                        }
                        else
                        {
                            _debugPapStripProgress.Report(await stripFunc(input, output, maxBones, CancellationToken.None).ConfigureAwait(false));
                        }
                    }
                    catch (Exception ex)
                    {
                        _debugPapStripProgress.Report($"Exception: {ex.GetType().Name}: {ex.Message}");
                    }
                });
            }
        }

        if (_debugPapStripTask is { IsCompleted: false })
        {
            ImGui.SameLine();
            ImGui.TextUnformatted("Running...");
        }

        if (_debugPapStripProgress.Value is { } stripResult)
        {
            var isOk = stripResult.StartsWith("OK:", StringComparison.Ordinal);
            ImGui.TextColored(isOk ? UIColors.Get("LightlessGreen") : UIColors.Get("DimRed"), stripResult);
        }
    }
#endif

    private void DrawTrackingStatsSection()
    {
        ImGui.TextUnformatted("Tracking Stats");
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(5);

        RefreshTrackingUiStatsIfNeeded();

        if (ImGui.BeginTable("##trackingStats", 2, ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            DrawActorTrackingStats();

            ImGui.TableNextColumn();
            DrawPairTrackingStats();

            ImGui.EndTable();
        }

        ImGuiHelpers.ScaledDummy(6f);
    }

    private void DrawActorTrackingStats()
    {
        ImGui.TextUnformatted("Actor Tracking");
        ImGui.Separator();

        var stats = _trackingUiStats;
        ImGui.TextUnformatted($"Active: {stats.Active}");
        ImGui.TextUnformatted($"Players: {stats.Players}");
        ImGui.TextUnformatted($"GPose: {stats.Gpose}");
        ImGui.TextUnformatted($"Visible: {stats.Visible}");
        ImGui.TextUnformatted($"Hashes: {stats.Hashes}");
        ImGui.TextUnformatted($"Pending Hash: {stats.PendingHash}");
        ImGui.TextUnformatted($"Rendered Players: {stats.RenderedPlayers}");
        ImGui.TextUnformatted($"Rendered Companions: {stats.RenderedCompanions}");
        ImGui.TextUnformatted($"Hooks: {(stats.HooksActive ? "On" : "Off")}");
        ImGui.TextUnformatted($"In GPose: {(stats.IsGpose ? "Yes" : "No")}");
    }

    private void DrawPairTrackingStats()
    {
        ImGui.TextUnformatted("Pairs / Handlers");
        ImGui.Separator();

        var stats = _pairUiStats;
        ImGui.TextUnformatted($"Pairs: {stats.Total}");
        ImGui.TextUnformatted($"Online: {stats.Online}");
        ImGui.TextUnformatted($"Paused: {stats.Paused}");
        ImGui.TextUnformatted($"Direct: {stats.Direct}");
        ImGui.TextUnformatted($"Visible: {stats.Visible}");
        ImGui.TextUnformatted($"Groups: {stats.Groups}");
        ImGui.TextUnformatted($"Handlers: {stats.Handlers}");
        ImGui.TextUnformatted($"Handlers Visible: {stats.VisibleHandlers}");
        ImGui.TextUnformatted($"Handlers Deleting: {stats.DeletingHandlers}");
        ImGui.TextUnformatted($"Handlers Applying: {stats.ApplyingHandlers}");
        ImGui.TextUnformatted($"Handlers Downloading: {stats.DownloadingHandlers}");
    }

    private void RefreshTrackingUiStatsIfNeeded()
    {
        var now = DateTime.UtcNow;
        if (now < _nextTrackingUiStatsAt)
        {
            return;
        }

        _nextTrackingUiStatsAt = now + TimeSpan.FromSeconds(1);
        _trackingUiStats = _ctx.ActorObjectService.GetTrackingStatsSnapshot();
        _pairUiStats = BuildPairUiStats();
    }

    private PairUiStats BuildPairUiStats()
    {
        var snapshot = _ctx.PairUiService.GetSnapshot();
        var total = snapshot.PairsByUid.Count;
        var groups = snapshot.Groups.Count;
        var online = 0;
        var paused = 0;
        var direct = 0;
        var visible = 0;

        var handlers = new HashSet<string>(StringComparer.Ordinal);
        var visibleHandlers = new HashSet<string>(StringComparer.Ordinal);
        var deletingHandlers = new HashSet<string>(StringComparer.Ordinal);
        var applyingHandlers = new HashSet<string>(StringComparer.Ordinal);
        var downloadingHandlers = new HashSet<string>(StringComparer.Ordinal);

        foreach (var pair in snapshot.PairsByUid.Values)
        {
            if (pair.IsOnline)
            {
                online++;
            }

            if (pair.IsPaused)
            {
                paused++;
            }

            if (pair.IsDirectlyPaired)
            {
                direct++;
            }

            if (pair.IsVisible)
            {
                visible++;
            }

            var debug = pair.GetDebugInfo();
            if (!debug.HasHandler)
            {
                continue;
            }

            var ident = pair.Ident;
            if (string.IsNullOrEmpty(ident))
            {
                continue;
            }

            handlers.Add(ident);

            if (debug.HandlerVisible)
            {
                visibleHandlers.Add(ident);
            }

            if (debug.HandlerScheduledForDeletion)
            {
                deletingHandlers.Add(ident);
            }

            if (debug.IsApplying)
            {
                applyingHandlers.Add(ident);
            }

            if (debug.IsDownloading)
            {
                downloadingHandlers.Add(ident);
            }
        }

        return new PairUiStats(
            total,
            online,
            paused,
            direct,
            visible,
            groups,
            handlers.Count,
            visibleHandlers.Count,
            deletingHandlers.Count,
            applyingHandlers.Count,
            downloadingHandlers.Count);
    }

    private readonly record struct PairUiStats(
        int Total,
        int Online,
        int Paused,
        int Direct,
        int Visible,
        int Groups,
        int Handlers,
        int VisibleHandlers,
        int DeletingHandlers,
        int ApplyingHandlers,
        int DownloadingHandlers);

    private void DrawShardHealthPanel()
    {
        ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("LightlessYellow"));
        ImGui.TextUnformatted("Shard Health");
        ImGui.PopStyleColor();
        ImGuiHelpers.ScaledDummy(3f);

        var snapshot = _ctx.ShardHealthTracker.GetSnapshot()
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.Host, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (snapshot.Count == 0)
        {
            UiSharedService.ColorTextWrapped("No shard health data collected yet.", UIColors.Get("LightlessYellow"));
            return;
        }

        ImGui.TextUnformatted($"Entries: {snapshot.Count}");
        ImGui.TextUnformatted($"Blacklist window: {ShardHealthTracker.HostBlacklistDuration.TotalMinutes:0} min");
        ImGui.TextUnformatted($"Body read timeout: {FileHttpResponseReader.NoProgressTimeout.TotalSeconds:0}s");
        ImGui.TextUnformatted(
            $"Seeding: {FileDownloadManager.MinPullThroughSeedPercent}-{FileDownloadManager.MaxPullThroughSeedPercent}% based on pull/(has+pull)");

        if (ImGui.BeginTable("##shardHealthTable", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY))
        {
            ImGui.TableSetupColumn("Host");
            ImGui.TableSetupColumn("Score");
            ImGui.TableSetupColumn("Smoothed B/s");
            ImGui.TableSetupColumn("Failures");
            ImGui.TableSetupColumn("Last Failure");
            ImGui.TableSetupColumn("Blacklisted");
            ImGui.TableHeadersRow();

            foreach (var entry in snapshot)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(entry.Host);

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(FormatBytesPerSecond(entry.Score));

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(FormatBytesPerSecond(entry.SmoothedBytesPerSecond));

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(entry.FailureCount.ToString(CultureInfo.InvariantCulture));

                ImGui.TableNextColumn();
                if (entry.LastFailureUtc == default)
                {
                    ImGui.TextUnformatted("never");
                }
                else
                {
                    var age = DateTime.UtcNow - entry.LastFailureUtc;
                    ImGui.TextUnformatted($"{age.TotalSeconds:0}s ago");
                }
                if (!string.IsNullOrWhiteSpace(entry.LastFailureReason) && ImGui.IsItemHovered())
                {
                    UiSharedService.DrawLightlessTooltipText(entry.LastFailureReason);
                }

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(entry.IsBlacklisted ? "yes" : "no");
            }

            ImGui.EndTable();
        }
    }

    private void DrawPairDebugPanel()
    {
        MarkDebugAnchor("Pair Diagnostics");
        var snapshot = _ctx.PairUiService.GetSnapshot();
        var pairs = snapshot.PairsByUid.Values;
        var counts = CountPairDebugRows(pairs);
        DrawPairDebugFilterCard(
            counts.Visible,
            counts.Online,
            counts.Total,
            counts.Filtered,
            _pairDiagnosticsEnabled,
            counts.Total == 0,
            counts.Filtered == 0);

        if (!_pairDiagnosticsEnabled)
        {
            return;
        }

        if (snapshot.PairsByUid.Count == 0)
        {
            return;
        }

        var filteredPairs = UiFilteredRows.Build(pairs, snapshot.PairsByUid.Count, PairPassesDebugFilters, ComparePairDebugRows);
        if (filteredPairs.Count == 0)
        {
            _selectedPairDebugUid = null;
            return;
        }

        if (_selectedPairDebugUid is null || !filteredPairs.Any(p => string.Equals(p.UserData.UID, _selectedPairDebugUid, StringComparison.Ordinal)))
        {
            _selectedPairDebugUid = filteredPairs[0].UserData.UID;
        }

        if (_selectedPairDebugUid is null || !snapshot.PairsByUid.TryGetValue(_selectedPairDebugUid, out var selectedPair))
        {
            selectedPair = filteredPairs[0];
        }

        var mainChildHeight = MathF.Max(ImGui.GetTextLineHeightWithSpacing() * 12f, ImGui.GetContentRegionAvail().Y * 0.95f) * 2f;
        using var panel = ImRaii.Child("##pairDebugPanel", new Vector2(-1, mainChildHeight), true, ImGuiWindowFlags.HorizontalScrollbar);
        if (panel)
        {
            var childAvail = ImGui.GetContentRegionAvail();
            var leftWidth = MathF.Max(220f * ImGuiHelpers.GlobalScale, childAvail.X * 0.35f);
            leftWidth = MathF.Min(leftWidth, childAvail.X * 0.6f);
            using (var list = ImRaii.Child("##pairDebugList", new Vector2(leftWidth, 0), true, ImGuiWindowFlags.HorizontalScrollbar))
            {
                if (list)
                {
                    using var table = ImRaii.Table("##pairDebugTable", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY | ImGuiTableFlags.ScrollX);
                    if (table)
                    {
                        ImGui.TableSetupScrollFreeze(0, 1);
                        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 20f * ImGuiHelpers.GlobalScale);
                        ImGui.TableSetupColumn("Pair");
                        ImGui.TableSetupColumn("State", ImGuiTableColumnFlags.WidthFixed, 90f * ImGuiHelpers.GlobalScale);
                        ImGui.TableHeadersRow();

                        UiVirtualList.DrawTableRows(
                            filteredPairs,
                            UiVirtualListOptions.Rows(ImGui.GetTextLineHeightWithSpacing()),
                            DrawPairDebugColumns);
                    }
                }
            }

            ImGui.SameLine();

            using var details = ImRaii.Child("##pairDebugDetails", new Vector2(0, 0), true, ImGuiWindowFlags.HorizontalScrollbar);
            if (details)
            {
                DrawPairDebugDetails(selectedPair, snapshot);
            }
        }
    }

    private void MarkDebugAnchor(string label)
    {
        if (string.Equals(_debugScrollTarget, label, StringComparison.Ordinal))
        {
            ImGui.SetScrollHereY(0f);
            _debugScrollTarget = null;
        }
    }

    private PairDebugCounts CountPairDebugRows(IEnumerable<Pair> pairs)
    {
        var total = 0;
        var visible = 0;
        var online = 0;
        var filtered = 0;
        foreach (var pair in pairs)
        {
            total++;
            if (pair.IsVisible)
            {
                visible++;
            }

            if (pair.IsOnline)
            {
                online++;
            }

            if (PairPassesDebugFilters(pair))
            {
                filtered++;
            }
        }

        return new PairDebugCounts(total, visible, online, filtered);
    }

    private bool PairPassesDebugFilters(Pair pair)
        => (!_pairDebugVisibleOnly || pair.IsVisible) && PairMatchesFilter(pair, _pairDebugFilter);

    private static int ComparePairDebugRows(Pair left, Pair right)
    {
        var visibleCompare = right.IsVisible.CompareTo(left.IsVisible);
        if (visibleCompare != 0)
        {
            return visibleCompare;
        }

        var onlineCompare = right.IsOnline.CompareTo(left.IsOnline);
        return onlineCompare != 0
            ? onlineCompare
            : string.Compare(left.UserData.AliasOrUID, right.UserData.AliasOrUID, StringComparison.OrdinalIgnoreCase);
    }

    private void DrawPairDebugColumns(Pair entry, int _)
    {
        var uid = entry.UserData.UID;
        var isSelected = string.Equals(uid, _selectedPairDebugUid, StringComparison.Ordinal);
        ImGui.TableNextColumn();
        DrawPairStateIndicator(entry);

        ImGui.TableNextColumn();
        if (ImGui.Selectable($"{entry.UserData.AliasOrUID}##pairDebugSelect_{uid}", isSelected, ImGuiSelectableFlags.SpanAllColumns))
        {
            _selectedPairDebugUid = uid;
        }

        if (ImGui.IsItemHovered())
        {
            UiSharedService.DrawLightlessTooltipText($"UID: {uid}\nVisible: {entry.IsVisible}\nOnline: {entry.IsOnline}\nDirect pair: {entry.IsDirectlyPaired}");
        }

        ImGui.TableNextColumn();
        ImGui.TextUnformatted(entry.IsVisible ? "Visible" : entry.IsOnline ? "Online" : "Offline");
    }

    private static bool PairMatchesFilter(Pair pair, string filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return true;
        }

        return pair.UserData.UID.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || pair.UserData.AliasOrUID.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || (!string.IsNullOrEmpty(pair.PlayerName) && pair.PlayerName.Contains(filter, StringComparison.OrdinalIgnoreCase))
               || (!string.IsNullOrEmpty(pair.Ident) && pair.Ident.Contains(filter, StringComparison.OrdinalIgnoreCase));
    }

    private static void DrawPairStateIndicator(Pair pair)
    {
        var color = pair.IsVisible
            ? UIColors.Get("LightlessGreen")
            : pair.IsOnline ? UIColors.Get("LightlessYellow")
            : UIColors.Get("DimRed");

        var drawList = ImGui.GetWindowDrawList();
        var cursor = ImGui.GetCursorScreenPos();
        var radius = ImGui.GetTextLineHeight() * 0.35f;
        var center = cursor + new Vector2(radius, radius);
        drawList.AddCircleFilled(center, radius, ImGui.ColorConvertFloat4ToU32(color));
        ImGui.Dummy(new Vector2(radius * 2f, radius * 2f));
    }

    private void DrawPairDebugFilterCard(int visibleCount, int onlineCount, int totalCount, int filteredCount, bool enabled, bool noPairsTracked, bool noMatches)
    {
        var accent = UIColors.Get("LightlessYellow");
        var layout = BeginDebugCard("Pair Diagnostics");
        SetDebugCardContentStart(layout.ContentStartX);

        UiSharedService.ToggleSwitch("##enablePairDiagnostics", ref _pairDiagnosticsEnabled, accent);
        UiSharedService.AttachToolTip("When disabled the UI stops querying pair handlers and no diagnostics are processed.");
        ImGui.SameLine(0f, 10f * layout.Scale);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Enable Pair Diagnostics");

        if (!enabled)
        {
            AddDebugCardSpacing(layout.ContentStartX);
            UiSharedService.ColorTextWrapped("Diagnostics are disabled. Enable the toggle above to inspect.", accent);
            EndDebugCard("Pair Diagnostics", accent, layout);
            ImGuiHelpers.ScaledDummy(8f);
            return;
        }

        AddDebugCardSpacing(layout.ContentStartX);
        ImGui.SetNextItemWidth(layout.ContentWidth);
        ImGui.InputTextWithHint("##pairDebugFilter", "Search by UID, alias, or player name...", ref _pairDebugFilter, 96);
        UiSharedService.AttachToolTip("Filters the list by UID, aliases, or currently cached player name.");

        AddDebugCardSpacing(layout.ContentStartX);
        UiSharedService.ToggleSwitch("##pairDebugVisibleOnly", ref _pairDebugVisibleOnly, accent);
        UiSharedService.AttachToolTip("When enabled only currently visible pairs remain in the list.");
        ImGui.SameLine(0f, 10f * layout.Scale);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Visible pairs only");

        AddDebugCardSpacing(layout.ContentStartX);
        UiSharedService.ColorTextWrapped(
            $"Visible: {visibleCount} / {totalCount}; Online: {onlineCount}; Matches: {filteredCount}",
            UIColors.Get("LightlessGrey"));

        if (noPairsTracked)
        {
            AddDebugCardSpacing(layout.ContentStartX);
            UiSharedService.ColorTextWrapped("No pairs are currently tracked.", accent);
        }
        else if (noMatches)
        {
            AddDebugCardSpacing(layout.ContentStartX);
            UiSharedService.ColorTextWrapped("No pairs match the current filters.", accent);
        }

        EndDebugCard("Pair Diagnostics", accent, layout);
        ImGuiHelpers.ScaledDummy(8f);
    }

    private void DrawPairDebugDetails(Pair pair, PairCollectionView snapshot)
    {
        var debugInfo = pair.GetDebugInfo();
        var statusColor = pair.IsVisible
            ? UIColors.Get("LightlessGreen")
            : pair.IsOnline ? UIColors.Get("LightlessYellow")
            : UIColors.Get("DimRed");

        ImGui.TextColored(statusColor, pair.UserData.AliasOrUID);
        ImGui.SameLine();
        ImGui.TextColored(statusColor, $"[{(pair.IsVisible ? "Visible" : pair.IsOnline ? "Online" : "Offline")}]");

        if (IsPairClipboardBusy)
        {
            ImGui.BeginDisabled();
            _ctx.UiShared.IconTextButton(FontAwesomeIcon.Copy, "Copying...##pairDebugCopy");
            ImGui.EndDisabled();
        }
        else if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Copy, "Copy Pair Diagnostics##pairDebugCopy"))
        {
            _pairClipboardTask = PreparePairClipboardAsync(pair, debugInfo, snapshot);
        }

        UiSharedService.AttachToolTip("Copies the current pair diagnostics (including Penumbra collection dump) to the clipboard.");

        ImGui.SameLine();
        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Copy, "Copy Last Data JSON##pairDebugCopyLastData"))
        {
            var lastDataForClipboard = pair.LastReceivedCharacterData;
            ImGui.SetClipboardText(lastDataForClipboard is null
                ? "ERROR: No character data has been received for this pair."
                : JsonSerializer.Serialize(lastDataForClipboard, DebugJsonOptions));
        }

        UiSharedService.AttachToolTip("Copies the last received character data JSON to the clipboard.");

        ImGui.SameLine();
        if (!pair.IsVisible)
        {
            ImGui.BeginDisabled();
            _ctx.UiShared.IconTextButton(FontAwesomeIcon.Search, "Copy Penumbra Collection##pairDumpCollection");
            ImGui.EndDisabled();
            UiSharedService.AttachToolTip("Pair is not currently visible.");
        }
        else if (IsPairClipboardBusy)
        {
            ImGui.BeginDisabled();
            _ctx.UiShared.IconTextButton(FontAwesomeIcon.Search, "Copying...##pairDumpCollection");
            ImGui.EndDisabled();
        }
        else if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Search, "Copy Penumbra Collection##pairDumpCollection"))
        {
            _pairClipboardTask = PreparePairClipboardAsync(pair, debugInfo);
        }

        UiSharedService.AttachToolTip("Queries Penumbra for the effective collection and resolved resource paths, then copies to clipboard.");

        if (ImGui.BeginTable("##pairDebugProperties", 2, ImGuiTableFlags.SizingStretchProp))
        {
            DrawPairPropertyRow("UID", pair.UserData.UID);
            DrawPairPropertyRow("Alias", string.IsNullOrEmpty(pair.UserData.Alias) ? "(none)" : pair.UserData.Alias!);
            DrawPairPropertyRow("Player Name", pair.PlayerName ?? "(not cached)");
            DrawPairPropertyRow("Handler Ident", string.IsNullOrEmpty(pair.Ident) ? "(not bound)" : pair.Ident);
            DrawPairPropertyRow("Character Id", FormatCharacterId(pair.PlayerCharacterId));
            DrawPairPropertyRow("Direct Pair", FormatBool(pair.IsDirectlyPaired));
            DrawPairPropertyRow("Individual Status", pair.IndividualPairStatus.ToString());
            DrawPairPropertyRow("Any Connection", FormatBool(pair.HasAnyConnection()));
            DrawPairPropertyRow("Paused", FormatBool(pair.IsPaused));
            DrawPairPropertyRow("Visible", FormatBool(pair.IsVisible), statusColor);
            DrawPairPropertyRow("Online", FormatBool(pair.IsOnline));
            DrawPairPropertyRow("Has Handler", FormatBool(debugInfo.HasHandler));
            DrawPairPropertyRow("Handler Initialized", FormatBool(debugInfo.HandlerInitialized));
            DrawPairPropertyRow("Handler Visible", FormatBool(debugInfo.HandlerVisible));
            DrawPairPropertyRow("Handler Scheduled For Deletion", FormatBool(debugInfo.HandlerScheduledForDeletion));
            DrawPairPropertyRow("Penumbra Collection", debugInfo.PenumbraCollectionId == Guid.Empty ? "(none)" : debugInfo.PenumbraCollectionId.ToString());
            DrawPairPropertyRow("Object Index", debugInfo.LastKnownObjectIndex == ushort.MaxValue ? "(unknown)" : debugInfo.LastKnownObjectIndex.ToString(CultureInfo.InvariantCulture));

            DrawPairPropertyRow("Note", pair.GetNote() ?? "(none)");
            DrawPairPropertyRow("Capabilities", pair.Capabilities?.ToString() ?? "none reported");
            ImGui.EndTable();
        }

        ImGui.Separator();
        ImGui.TextUnformatted("Applied Data");
        if (ImGui.BeginTable("##pairDebugDataStats", 2, ImGuiTableFlags.SizingStretchProp))
        {
            DrawPairPropertyRow("Last Data Size", FormatBytes(pair.LastAppliedDataBytes));
            var vram = pair.LastAppliedVram;
            DrawPairPropertyRow("Approx. VRAM", UiPerformanceText.FormatVramBytes(vram.ApproximateVramBytes, vram.IsOriginalVramPartial));
            DrawPairPropertyRow("Effective VRAM", FormatBytes(vram.ApproximateEffectiveVramBytes));
            PairTriangleMetrics? triangles = pair.Triangles;
            DrawPairPropertyRow("Active Triangles", triangles?.Active.ToString(CultureInfo.InvariantCulture) ?? "n/a");
            DrawPairPropertyRow("Before Decimation", triangles?.BeforeDecimation?.ToString(CultureInfo.InvariantCulture) ?? "n/a");
            DrawPairPropertyRow("Decimation Saved", triangles?.Saved?.ToString(CultureInfo.InvariantCulture) ?? "n/a");
            ImGui.EndTable();
        }

        var lastData = pair.LastReceivedCharacterData;
        if (lastData is null)
        {
            ImGui.TextDisabled("No character data has been received for this pair.");
        }
        else
        {
            var fileReplacementCount = lastData.FileReplacements.Values.Sum(list => list?.Count ?? 0);
            var totalGamePaths = lastData.FileReplacements.Values.Sum(list => list?.Sum(replacement => replacement.GamePaths.Length) ?? 0);
            ImGui.BulletText($"File replacements: {fileReplacementCount} entries across {totalGamePaths} game paths.");
            ImGui.BulletText($"Customize+: {lastData.CustomizePlusData.Count}, Glamourer entries: {lastData.GlamourerData.Count}");
            ImGui.BulletText($"Manipulation length: {lastData.ManipulationData.Length}, Heels set: {FormatBool(!string.IsNullOrEmpty(lastData.HeelsData))}");

            if (ImGui.TreeNode("Last Received Character Data (JSON)"))
            {
                DrawJsonBlob(lastData);
                ImGui.TreePop();
            }
        }

        ImGui.Separator();
        ImGui.TextUnformatted("Application Timeline");
        if (ImGui.BeginTable("##pairDebugTimeline", 2, ImGuiTableFlags.SizingStretchProp))
        {
            DrawPairPropertyRow("Last Data Received", FormatTimestamp(debugInfo.LastDataReceivedAt));
            DrawPairPropertyRow("Last Apply Attempt", FormatTimestamp(debugInfo.LastApplyAttemptAt));
            DrawPairPropertyRow("Last Successful Apply", FormatTimestamp(debugInfo.LastSuccessfulApplyAt));
            DrawPairPropertyRow("Last Download Cancel", FormatTimestamp(debugInfo.LastDownloadCancelAt));
            if (!string.IsNullOrEmpty(debugInfo.LastDownloadCancelReason))
            {
                DrawPairPropertyRow("Cancel Reason", debugInfo.LastDownloadCancelReason);
            }
            ImGui.EndTable();
        }

        ImGui.Separator();
        ImGui.TextUnformatted("Visibility Debug");
        if (ImGui.BeginTable("##pairDebugVisibility", 2, ImGuiTableFlags.SizingStretchProp))
        {
            var visibility = debugInfo.Visibility;
            DrawPairPropertyRow("Hooks Active", FormatBool(visibility.HooksActive));
            DrawPairPropertyRow("Handler Address", FormatAddress(visibility.HandlerAddress));
            DrawPairPropertyRow("Current Tracked Address", FormatAddress(visibility.CurrentTrackedAddress));
            DrawPairPropertyRow("Last Known Address", FormatAddress(visibility.LastKnownAddress));
            DrawPairPropertyRow("Last Known Name", string.IsNullOrEmpty(visibility.LastKnownName) ? "(none)" : visibility.LastKnownName);
            DrawPairPropertyRow("Actor Tracked", FormatBool(visibility.IsTracked));
            DrawPairPropertyRow("Tracked Address (by Hash)", FormatAddress(visibility.TrackedAddressByHash));
            DrawPairPropertyRow("Resolved Hash", string.IsNullOrEmpty(visibility.ResolvedHash) ? "(none)" : visibility.ResolvedHash);
            DrawPairPropertyRow("Last Visibility Loss", FormatTimestamp(visibility.LastVisibilityLossAt));
            if (!string.IsNullOrEmpty(visibility.LastVisibilityLossReason))
            {
                DrawPairPropertyRow("Visibility Loss Reason", visibility.LastVisibilityLossReason);
            }
            ImGui.EndTable();
        }

        if (!string.IsNullOrEmpty(debugInfo.LastFailureReason))
        {
            UiSharedService.ColorTextWrapped($"Last failure: {debugInfo.LastFailureReason}", UIColors.Get("DimRed"));
            if (debugInfo.BlockingConditions.Count > 0)
            {
                ImGui.TextUnformatted("Blocking conditions:");
                foreach (var condition in debugInfo.BlockingConditions)
                {
                    ImGui.BulletText(condition);
                }
            }
        }

        ImGui.Separator();
        ImGui.TextUnformatted("Application & Download State");
        if (ImGui.BeginTable("##pairDebugProcessing", 2, ImGuiTableFlags.SizingStretchProp))
        {
            DrawPairPropertyRow("Applying Data", FormatBool(debugInfo.IsApplying));
            DrawPairPropertyRow("Downloading", FormatBool(debugInfo.IsDownloading));
            DrawPairPropertyRow("Pending Downloads", debugInfo.PendingDownloadCount.ToString(CultureInfo.InvariantCulture));
            DrawPairPropertyRow("Forbidden Downloads", debugInfo.ForbiddenDownloadCount.ToString(CultureInfo.InvariantCulture));
            DrawPairPropertyRow("Missing Critical Mods", debugInfo.MissingCriticalMods.ToString(CultureInfo.InvariantCulture));
            DrawPairPropertyRow("Missing Non-Critical Mods", debugInfo.MissingNonCriticalMods.ToString(CultureInfo.InvariantCulture));
            DrawPairPropertyRow("Missing Forbidden Mods", debugInfo.MissingForbiddenMods.ToString(CultureInfo.InvariantCulture));
            DrawPairPropertyRow("Missing Invalid Mods", debugInfo.MissingInvalidMods.ToString(CultureInfo.InvariantCulture));
            ImGui.EndTable();
        }

        ImGui.Separator();
        DrawPairApplyMetrics(debugInfo.ApplyMetrics);

        ImGui.Separator();
        ImGui.TextUnformatted("Syncshell Memberships");
        if (snapshot.PairsWithGroups.TryGetValue(pair, out var groups) && groups.Count > 0)
        {
            foreach (var group in groups.OrderBy(g => g.Group.AliasOrGID, StringComparer.OrdinalIgnoreCase))
            {
                var flags = group.GroupPairUserInfos.TryGetValue(pair.UserData.UID, out var info) ? info : GroupPairUserInfo.None;
                var flagLabel = flags switch
                {
                    GroupPairUserInfo.None => string.Empty,
                    _ => $" ({string.Join(", ", SettingsHelper.GetGroupInfoFlags(flags))})"
                };
                ImGui.BulletText($"{group.Group.AliasOrGID} [{group.Group.GID}]{flagLabel}");
            }
        }
        else
        {
            ImGui.TextDisabled("Not a member of any syncshells.");
        }

        if (pair.UserPair is null)
        {
            ImGui.TextDisabled("Pair DTO snapshot unavailable.");
        }
        else if (ImGui.TreeNode("Pair DTO Snapshot"))
        {
            DrawJsonBlob(pair.UserPair);
            ImGui.TreePop();
        }

        ImGui.Separator();
        DrawPairEventLog(pair);
    }

    private Task<string?> PreparePairClipboardAsync(Pair pair, PairDebugInfo debugInfo, PairCollectionView? snapshot = null)
        => Task.Run(async () => snapshot is null
            ? await SettingsHelper.BuildPenumbraCollectionDumpAsync(pair, debugInfo, _ctx.IpcManager, _ctx.Logger).ConfigureAwait(false)
            : await SettingsHelper.BuildPairDiagnosticsTextAsync(_ctx, pair, snapshot).ConfigureAwait(false));

    private string? TakePairClipboardResult()
    {
        if (_pairClipboardTask is not { IsCompleted: true } completed)
            return null;

        _pairClipboardTask = null;
        try
        {
            return completed.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _ctx.Logger.LogWarning(ex, "Could not prepare pair diagnostics for the clipboard");
            return null;
        }
    }

    private void DrawPairApplyMetrics(PairApplyMetricsInfo metrics)
    {
        ImGui.TextUnformatted("Apply Metrics");
        if (!metrics.HasData)
        {
            ImGui.TextDisabled("No apply metrics available.");
            return;
        }

        if (ImGui.BeginTable("##pairDebugMetricsTable", 2, ImGuiTableFlags.SizingStretchProp))
        {
            DrawPairPropertyRow("Dispatch Count", metrics.DispatchCount.ToString(CultureInfo.InvariantCulture));
            DrawPairPropertyRow("Drop Count", metrics.DropCount.ToString(CultureInfo.InvariantCulture));
            DrawPairPropertyRow("Cancel Count", metrics.CancelCount.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(metrics.LastDropReason))
            {
                DrawPairPropertyRow("Last Drop Reason", metrics.LastDropReason);
            }

            if (!string.IsNullOrEmpty(metrics.LastCancelReason))
            {
                DrawPairPropertyRow("Last Cancel Reason", metrics.LastCancelReason);
            }

            ImGui.EndTable();
        }

        if (metrics.StageDurations.Count > 0)
        {
            ImGui.TextUnformatted("Stage Totals");
            foreach (var stage in metrics.StageDurations)
            {
                ImGui.BulletText($"{stage.Stage}: {stage.TotalDurationMs.ToString(CultureInfo.InvariantCulture)} ms");
            }
        }
        else
        {
            ImGui.TextDisabled("No stage timings recorded.");
        }
    }

    private void DrawPairEventLog(Pair pair)
    {
        ImGui.TextUnformatted("Recent Events");
        var relevantEvents = SettingsHelper.GetRelevantPairEvents(_ctx.EventAggregator, pair, 40);

        if (relevantEvents.Count == 0)
        {
            ImGui.TextDisabled("No recent events were logged for this pair.");
            return;
        }

        var baseTableHeight = 300f * ImGuiHelpers.GlobalScale;
        var tableHeight = MathF.Max(baseTableHeight, ImGui.GetContentRegionAvail().Y);
        if (ImGui.BeginTable("##pairDebugEvents", 3,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY,
                new Vector2(0f, tableHeight)))
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, 110f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 60f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("Details");
            ImGui.TableHeadersRow();

            foreach (var ev in relevantEvents)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(ev.EventTime.ToString("T", CultureInfo.CurrentCulture));

                ImGui.TableNextColumn();
                var (icon, color) = ev.EventSeverity switch
                {
                    EventSeverity.Informational => (FontAwesomeIcon.InfoCircle, UIColors.Get("LightlessGreen")),
                    EventSeverity.Warning => (FontAwesomeIcon.ExclamationTriangle, UIColors.Get("LightlessYellow")),
                    EventSeverity.Error => (FontAwesomeIcon.ExclamationCircle, UIColors.Get("DimRed")),
                    _ => (FontAwesomeIcon.QuestionCircle, UIColors.Get("LightlessGrey"))
                };
                _ctx.UiShared.IconText(icon, color);
                UiSharedService.AttachToolTip(ev.EventSeverity.ToString());

                ImGui.TableNextColumn();
                ImGui.TextWrapped($"[{ev.EventSource}] {ev.Message}");
            }

            ImGui.EndTable();
        }
    }

    private static void DrawJsonBlob(object? value)
    {
        if (value is null)
        {
            ImGui.TextDisabled("(null)");
            return;
        }

        try
        {
            var json = JsonSerializer.Serialize(value, DebugJsonOptions);
            ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("LightlessGrey"));
            foreach (var line in json.Split('\n'))
            {
                ImGui.TextUnformatted(line);
            }
            ImGui.PopStyleColor();
        }
        catch (Exception ex)
        {
            UiSharedService.ColorTextWrapped($"Failed to serialize data: {ex.Message}", UIColors.Get("DimRed"));
        }
    }

    private static void DrawPairPropertyRow(string label, string value, Vector4? colorOverride = null)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(label);
        ImGui.TableNextColumn();
        if (colorOverride is { } color)
        {
            ImGui.TextColored(color, value);
        }
        else
        {
            ImGui.TextUnformatted(value);
        }
    }

    private static string FormatTimestamp(DateTime? value)
    {
        return value is null ? "n/a" : value.Value.ToLocalTime().ToString("G", CultureInfo.CurrentCulture);
    }

    private static string FormatBytes(long value) => value < 0 ? "n/a" : UiSharedService.ByteToString(value);

    private static string FormatBytesPerSecond(double value)
    {
        if (value <= 0)
            return "0 B/s";

        return $"{UiSharedService.ByteToString((long)Math.Round(value))}/s";
    }

    private static string FormatCharacterId(uint id) => id == uint.MaxValue ? "n/a" : $"{id} (0x{id:X8})";

    private static string FormatAddress(nint address) => address == nint.Zero ? "0" : $"0x{address:X}";

    private static string FormatBool(bool value) => value ? "Yes" : "No";

    private static DebugCardLayout BeginDebugCard(string title)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var style = DebugFilterCardStyle;
        var min = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var contentInsetX = style.ContentInsetX * scale;
        var contentWidth = MathF.Max(1f, width - (contentInsetX * 2f));
        var contentStartX = ImGui.GetCursorPosX() + contentInsetX;

        ImGui.Dummy(new Vector2(0f, SettingsCard.CalcHeaderReserve(title, style)));
        ImGui.SetCursorPosX(contentStartX);
        return new DebugCardLayout(style, min, width, scale, contentStartX, contentWidth);
    }

    private void EndDebugCard(string title, Vector4 accent, in DebugCardLayout layout)
    {
        ImGui.Dummy(new Vector2(0f, layout.Style.BottomPadding * layout.Scale));
        var cardMax = new Vector2(layout.Min.X + layout.Width, ImGui.GetItemRectMax().Y);
        _ctx.RegisterSearchHighlight(title, accent, layout.Min, cardMax);
        SettingsCardScope.DrawBackgroundCard(title, accent, layout.Min, cardMax, layout.Style);
    }

    private static void AddDebugCardSpacing(float contentStartX)
    {
        ImGui.Dummy(new Vector2(0f, ImGui.GetStyle().ItemSpacing.Y));
        ImGui.SetCursorPosX(contentStartX);
    }

    private static void DrawDebugCardInfoCallout(in DebugCardLayout layout, params string[] sections)
    {
        AddDebugCardSpacing(layout.ContentStartX);
        InfoCallout.Draw(sections, UIColors.Get("LightlessPurpleActive"), layout.ContentWidth, InfoCalloutStyle.InsideCard);
    }

    private static void SetDebugCardContentStart(float contentStartX)
        => ImGui.SetCursorPosX(contentStartX);
}