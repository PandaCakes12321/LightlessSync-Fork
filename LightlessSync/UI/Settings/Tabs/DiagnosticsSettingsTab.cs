using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.FileCache;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace LightlessSync.UI.Settings.Tabs;

internal sealed class DiagnosticsSettingsTab : IDisposable
{
    private static readonly string[] _sectionOrder =
    [
        "Basic Information",
        "Diagnostics Tools",
        "Storage Operations",
        "Network Operations",
    ];

    private readonly SettingsContext _ctx;
    private readonly ValueProgress<(int, int, FileCacheEntity)> _diagValidationProgress = new();
    private readonly RuntimeScopeWorkTracker _workTracker;

    private CancellationTokenSource? _diagValidationCts;
    private Task<List<FileCacheManager.ValidationFailure>>? _diagValidationTask;
    private bool _diagReadClearCache = false;
    private readonly SpeedTestSettingsUi _speedTest;
    private Task<string?>? _diagnosticsReportTask = null;
    private string? _diagnosticsReportResult = null;
    private Task<string?>? _doctorTask = null;
    private string? _doctorResult = null;
    private readonly ValueProgress<string> _doctorStatus = new();

    private sealed class DoctorStageProgress<T>(ValueProgress<string> status, string stage) : IProgress<(int current, int total, T item)>
    {
        public void Report((int current, int total, T item) value)
            => status.Report($"{stage}: {value.current}/{value.total} files...");
    }

    public DiagnosticsSettingsTab(SettingsContext ctx, RuntimeScopeWorkTracker workTracker)
    {
        _ctx = ctx;
        _workTracker = workTracker;
        _speedTest = new(ctx, workTracker);
    }

    internal static string GetSearchSectionKeywords(string sectionKey)
        => sectionKey switch
        {
            "Basic Information" => "diagnostics basic information version uid service environment connection state oauth auth failure",
            "Diagnostics Tools" => "diagnostics tools report copy export logs troubleshoot",
            "Storage Operations" => "diagnostics storage operations cache validation rebuild",
            "Network Operations" => "diagnostics network operations service connection",
            _ => string.Empty,
        };

    internal static SettingsSearchTarget[] GetSearchTargets(string sectionKey)
        => sectionKey switch
        {
            "Basic Information" =>
            [
                SettingsSearchTarget.ForSection("Basic Information", "Plugin Version", "version stable testing diagnostics"),
                SettingsSearchTarget.ForSection("Basic Information", "Server Connection", "connected disconnected server diagnostics"),
                SettingsSearchTarget.ForSection("Basic Information", "Connection State", "connection state auth oauth diagnostics stuck"),
                SettingsSearchTarget.ForSection("Basic Information", "Last Server Reply", "last server reply auth failure 401 unauthorized diagnostics"),
                SettingsSearchTarget.ForSection("Basic Information", "UID", "uid user id diagnostics"),
                SettingsSearchTarget.ForSection("Basic Information", "Penumbra Mod Directory", "penumbra mod directory path diagnostics"),
                SettingsSearchTarget.ForSection("Basic Information", "Lightless Storage", "cache folder storage path diagnostics"),
                SettingsSearchTarget.ForSection("Basic Information", "Storage Size", "cache size storage diagnostics"),
                SettingsSearchTarget.ForSection("Basic Information", "Total Files", "file count storage diagnostics"),
                SettingsSearchTarget.ForSection("Basic Information", "File Compactor", "compactor compression diagnostics"),
                SettingsSearchTarget.ForSection("Basic Information", "Texture Optimization", "texture optimization diagnostics"),
                SettingsSearchTarget.ForSection("Basic Information", "Model Optimization", "model optimization diagnostics"),
                SettingsSearchTarget.ForSection("Basic Information", "Animation Validation", "animation validation mode diagnostics"),
                SettingsSearchTarget.ForSection("Basic Information", "Initial Validation Skipped", "initial validation skipped support diagnostics"),
            ],
            "Diagnostics Tools" =>
            [
                SettingsSearchTarget.ForSection("Diagnostics Tools", "Diagnostics Report", "diagnostics report zip"),
                SettingsSearchTarget.ForSection("Diagnostics Tools", "Generate Diagnostics Report", "generate export diagnostics report"),
                SettingsSearchTarget.ForSection("Diagnostics Tools", "Open Location", "open report folder location explorer"),
                SettingsSearchTarget.ForSection("Diagnostics Tools", "Doctor Diag", "doctor diagnostics storage validation speed test report"),
                SettingsSearchTarget.ForSection("Diagnostics Tools", "Run Doctor Diag", "run doctor troubleshooting report"),
            ],
            "Storage Operations" =>
            [
                SettingsSearchTarget.ForSection("Storage Operations", "Storage Validation", "validate storage integrity diagnostics"),
                SettingsSearchTarget.ForSection("Storage Operations", "Start Storage Validation", "start validate storage integrity diagnostics"),
                SettingsSearchTarget.ForSection("Storage Operations", "Storage Clearing", "clear storage diagnostics"),
                SettingsSearchTarget.ForSection("Storage Operations", "Clear Local Storage", "delete clear local cache storage diagnostics"),
            ],
            "Network Operations" =>
            [
                SettingsSearchTarget.ForSection("Network Operations", "Speed Test to Servers", "speed test download servers network diagnostics"),
                SettingsSearchTarget.ForSection("Network Operations", "Refresh download servers", "update refresh download server list speed test"),
                SettingsSearchTarget.ForSection("Network Operations", "Start Speed Test", "start speed test network"),
                SettingsSearchTarget.ForSection("Network Operations", "Cancel Speed Test", "cancel speed test network"),
            ],
            _ => [],
        };

    public void FocusSection(string label)
    {
    }


    public void OnClose()
    {
        _speedTest.Reset();
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _diagValidationCts, null)?.Dispose();
        _speedTest.Reset();
    }

    public void Draw(ref string lastTab, string? unifiedSection = null)
    {
        lastTab = "Diagnostics";

        var section = ResolveSection(unifiedSection);
        var accent = GetSectionColor(section);
        _ctx.DrawSearchHighlightHeader(section, section, accent);
        ImGui.Dummy(new Vector2(0f, 8f * ImGuiHelpers.GlobalScale));

        UiSharedService.TextWrapped("This tab provides diagnostic information and tools to help troubleshoot issues.");
        ImGuiHelpers.ScaledDummy(10);

        switch (section)
        {
            case "Basic Information":
                DrawBasicInformationSection();
                break;
            case "Diagnostics Tools":
                DrawDiagnosticsToolsSection();
                break;
            case "Storage Operations":
                DrawStorageOperationsSection();
                break;
            case "Network Operations":
                DrawNetworkOperationsSection();
                break;
        }
    }

    private static string ResolveSection(string? unifiedSection)
        => _sectionOrder.Contains(unifiedSection ?? string.Empty, StringComparer.Ordinal)
            ? unifiedSection!
            : _sectionOrder[0];

    private static Vector4 GetSectionColor(string section)
        => section switch
        {
            "Basic Information" => UIColors.Get("LightlessBlue"),
            "Diagnostics Tools" => UIColors.Get("LightlessPurple"),
            "Storage Operations" => UIColors.Get("LightlessYellow"),
            "Network Operations" => UIColors.Get("LightlessGreen"),
            _ => UIColors.Get("LightlessPurple")
        };

    private void DrawBasicInformationSection()
    {
        const string title = "Basic Information";
        var accent = UIColors.Get("LightlessBlue");
        var layout = BeginSettingsCard(title);

        SetCardContentStart(layout.ContentStartX);
        DrawDiagnosticsBasicInfo();

        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth,
            "General technical information about your plugin installation, connection, and data state.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawDiagnosticsToolsSection()
    {
        var accent = UIColors.Get("LightlessPurple");

        var reportLayout = BeginSettingsCard("Diagnostics Report");
        DrawDiagnosticsReport(reportLayout.ContentStartX, reportLayout.ContentWidth);
        EndSettingsCard("Diagnostics Report", accent, reportLayout);

        var doctorLayout = BeginSettingsCard("Doctor Diag");
        SetCardContentStart(doctorLayout.ContentStartX);
        DrawDoctorDiag(doctorLayout.ContentStartX, doctorLayout.ContentWidth);
        EndSettingsCard("Doctor Diag", accent, doctorLayout);
    }

    private void DrawStorageOperationsSection()
    {
        var validationTitle = "Storage Validation";
        var validationAccent = UIColors.Get("LightlessYellow");
        var validationStyle = new SettingsCardStyle
        {
            BackgroundColor = new Vector4(0.12f, 0.11f, 0.06f, 0.97f),
            BorderColor = new Vector4(0.92f, 0.85f, 0.35f, 1.0f),
            BodyThemeBlend = 0f,
        };
        var vLayout = BeginSettingsCard(validationTitle, validationStyle);
        SetCardContentStart(vLayout.ContentStartX);
        DrawDiagnosticsStorageValidation(vLayout.ContentStartX);
        EndSettingsCard(validationTitle, validationAccent, vLayout);

        var clearingTitle = "Storage Clearing";
        var clearingAccent = UIColors.Get("DimRed");
        var clearingStyle = new SettingsCardStyle
        {
            BackgroundColor = new Vector4(0.13f, 0.07f, 0.08f, 0.97f),
            BorderColor = new Vector4(0.92f, 0.31f, 0.34f, 1.0f),
            BodyThemeBlend = 0f,
            BorderAlpha = 0.52f,
        };
        var cLayout = BeginSettingsCard(clearingTitle, clearingStyle);
        SetCardContentStart(cLayout.ContentStartX);
        DrawDiagnosticsStorageClearing(cLayout.ContentStartX);
        EndSettingsCard(clearingTitle, clearingAccent, cLayout);
    }

    private void DrawNetworkOperationsSection()
    {
        const string title = "Network Operations";
        var accent = UIColors.Get("LightlessGreen");
        var style = new SettingsCardStyle
        {
            BackgroundColor = new Vector4(0.07f, 0.13f, 0.08f, 0.97f),
            BorderColor = new Vector4(0.35f, 0.92f, 0.45f, 1.0f),
            BodyThemeBlend = 0f,
        };
        var layout = BeginSettingsCard(title, style);

        SetCardContentStart(layout.ContentStartX);
        DrawDiagnosticsSpeedTest(layout.ContentStartX);

        EndSettingsCard(title, accent, layout);
    }

    private void DrawDiagnosticsBasicInfo()
    {
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version!;
        var isTesting = version.Revision > 0;
        var versionString = isTesting
            ? $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}"
            : $"{version.Major}.{version.Minor}.{version.Build}";
        var versionLabel = isTesting ? "Testing" : "Stable";

        if (ImGui.BeginTable("##DiagnosticsBasicInfoTable", 2, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("Property", ImGuiTableColumnFlags.WidthFixed, 220f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();

            DrawTableRow("Plugin Version", $"{versionString} ({versionLabel})");
            DrawTableRow("Server Connection", _ctx.ApiController.IsConnected ? "Connected" : "Disconnected");
            if (_ctx.ApiController.IsConnected)
            {
                DrawTableRow("Server", _ctx.ServerConfigurationManager.CurrentServer?.ServerName ?? "Unknown");
                DrawTableRow("UID", _ctx.ApiController.UID ?? "Unknown");
            }

            var snapshot = _ctx.ApiController.GetAuthDiagnosticSnapshot();
            DrawTableRow("Connection State", $"{snapshot.ServerState} (for {FormatDuration(snapshot.TimeInServerState)})");
            if (snapshot.LastFailureStatus is not null || !string.IsNullOrEmpty(snapshot.LastFailureReason))
            {
                var statusText = snapshot.LastFailureStatus is { } status ? $"{(int)status} {status}" : "Network error";
                var reason = string.IsNullOrEmpty(snapshot.LastFailureReason) ? string.Empty : $" -- {snapshot.LastFailureReason}";
                var age = snapshot.TimeSinceLastFailure is { } since ? FormatDuration(since) + " ago" : "moments ago";
                DrawTableRow("Last Server Reply", $"{statusText}{reason} · {age}");
            }

            DrawTableRow("Penumbra Mod Directory", _ctx.IpcManager.Penumbra.ModDirectory ?? "Not available");
            DrawTableRow("Lightless Storage", _ctx.ConfigService.Current.CacheFolder);
            DrawTableRow("Storage Size", _ctx.CacheMonitor.FileCacheSize >= 0
                ? UiSharedService.ByteToString(_ctx.CacheMonitor.FileCacheSize)
                : "Calculating...");
            DrawTableRow("Total Files", _ctx.CacheMonitor.TotalFilesStorage.ToString());
            DrawTableRow("Penumbra Monitor", _ctx.CacheMonitor.PenumbraWatcher?.Path ?? "Not monitoring");
            DrawTableRow("Lightless Monitor", _ctx.CacheMonitor.LightlessWatcher?.Path ?? "Not monitoring");
            DrawTableRow("File Compactor", _ctx.ConfigService.Current.UseCompactor ? "Enabled" : "Disabled");
            DrawTableRow("NTFS Storage", _ctx.CacheMonitor.StorageIsNTFS ? "Yes" : "No");

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted("Texture Optimization");
            ImGui.TableNextColumn();
            DrawEnabledDisabledText(_ctx.PlayerPerformanceConfigService.Current.EnableUncompressedTextureCompression ||
                                    _ctx.PlayerPerformanceConfigService.Current.EnableTextureDownscale);

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted("Model Optimization");
            ImGui.TableNextColumn();
            DrawEnabledDisabledText(_ctx.PlayerPerformanceConfigService.Current.EnableModelDecimation);

            DrawTableRow("Animation Validation", _ctx.ConfigService.Current.AnimationValidationModeV2.ToString());

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted("Initial Validation Skipped");
            ImGui.TableNextColumn();
            if (_ctx.ConfigService.Current.SkippedInitialValidation)
            {
                ImGui.TextColored(UIColors.Get("DimRed"), "Yes (Support may be limited)");
            }
            else
            {
                ImGui.TextColored(UIColors.Get("LightlessGreen"), "No");
            }

            ImGui.EndTable();
        }
    }

    private static void DrawTableRow(string label, string value)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(label);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(value);
    }

    private static string FormatDuration(TimeSpan t)
    {
        if (t.TotalSeconds < 1) return "just now";
        if (t.TotalSeconds < 60) return $"{(int)t.TotalSeconds}s";
        if (t.TotalMinutes < 60) return $"{(int)t.TotalMinutes}m";
        if (t.TotalHours < 24) return $"{(int)t.TotalHours}h";
        return $"{(int)t.TotalDays}d";
    }

    private static void DrawEnabledDisabledText(bool enabled)
    {
        if (enabled)
        {
            ImGui.TextColored(UIColors.Get("LightlessGreen"), "Enabled");
        }
        else
        {
            ImGui.TextColored(UIColors.Get("DimRed"), "Disabled");
        }
    }

    private void DrawDiagnosticsStorageValidation(float contentStartX)
    {
        SetCardContentStart(contentStartX);
        UiSharedService.TextWrapped(
            "Validates all files in your local Lightless Storage to ensure they are valid. " +
            "Run this before clearing storage. This operation can be CPU and drive intensive.");
        ImGuiHelpers.ScaledDummy(5);

        using (ImRaii.Disabled(_diagValidationTask != null && !_diagValidationTask.IsCompleted))
        {
            SetCardContentStart(contentStartX);
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Check, "Start File Storage Validation"))
            {
                _diagValidationCts = _diagValidationCts.CancelRecreate();
                var validationToken = _diagValidationCts.Token;
                if (!_workTracker.TryRun(
                        token => _ctx.FileCacheManager.ValidateLocalIntegrity(_diagValidationProgress, token),
                        validationToken, out _diagValidationTask))
                {
                    _diagValidationTask = null;
                }
            }
        }

        if (_diagValidationTask != null && !_diagValidationTask.IsCompleted)
        {
            ImGuiHelpers.ScaledDummy(5);
            SetCardContentStart(contentStartX);
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Times, "Cancel validation"))
            {
                _diagValidationCts?.Cancel();
            }
        }

        if (_diagValidationTask != null)
        {
            using (ImRaii.PushIndent(20f))
            {
                if (_diagValidationTask.IsCompletedSuccessfully)
                {
                    UiSharedService.TextWrapped(_diagValidationTask.Result.Count > 0
                        ? $"Validation found {_diagValidationTask.Result.Count} issues ({SettingsHelper.FormatValidationResults(_diagValidationTask.Result)})."
                        : "Validation complete. No issues found.");
                }
                else if (_diagValidationTask.IsCanceled)
                {
                    UiSharedService.ColorTextWrapped("Validation canceled.", ImGuiColors.DalamudYellow);
                }
                else if (_diagValidationTask.IsFaulted)
                {
                    UiSharedService.ColorTextWrapped($"Validation failed: {_diagValidationTask.Exception?.InnerException?.Message}",
                        ImGuiColors.DalamudRed);
                }
                else
                {
                    var progress = _diagValidationProgress.Value;
                    UiSharedService.ColorTextWrapped(
                        $"Validating storage: {progress.Item1}/{progress.Item2} files...",
                        UIColors.Get("LightlessYellow"));
                    if (progress.Item3 != null)
                    {
                        UiSharedService.TextWrapped($"Current: {progress.Item3.ResolvedFilepath}");
                    }
                }
            }
        }
    }

    private void DrawDiagnosticsStorageClearing(float contentStartX)
    {
        SetCardContentStart(contentStartX);
        ImGui.TextUnformatted("To clear the local storage, accept the following disclaimer:");
        ImGui.Indent();
        SetCardContentStart(contentStartX + 10f * ImGuiHelpers.GlobalScale); // Adjust for indent
        UiSharedService.ToggleSwitch("##diagReadClearCache", ref _diagReadClearCache);
        ImGui.SameLine();
        ImGui.TextUnformatted("I understand and want to proceed");
        ImGui.Unindent();

        if (_diagReadClearCache)
        {
            ImGuiHelpers.ScaledDummy(5);
            SetCardContentStart(contentStartX);
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Trash, "Clear local storage") && UiSharedService.CtrlPressed())
            {
                _workTracker.TryRun(token =>
                {
                    foreach (var file in Directory.GetFiles(_ctx.ConfigService.Current.CacheFolder))
                    {
                        token.ThrowIfCancellationRequested();
                        try { File.Delete(file); }
                        catch (IOException) { }
                    }

                    foreach (var directory in Directory.GetDirectories(_ctx.ConfigService.Current.CacheFolder))
                    {
                        token.ThrowIfCancellationRequested();
                        try { Directory.Delete(directory, true); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }

                    return Task.CompletedTask;
                }, out _);
            }
        }

        UiSharedService.AttachToolTip(
            "WARNING: This will remove all downloaded data and require re-downloading everything." +
            Environment.NewLine + "Hold CTRL while clicking to confirm.");
        ImGui.Unindent();
    }

    private void DrawDiagnosticsSpeedTest(float contentStartX)
    {
        SetCardContentStart(contentStartX);
        FileTransferCatalogSnapshot catalog = SettingsHelper.DrawDownloadServerCatalog(_ctx, ImGui.GetContentRegionAvail().X);
        SetCardContentStart(contentStartX);
        if (_speedTest.DrawControls(catalog) is { } results)
        {
            foreach (string result in results)
                UiSharedService.TextWrapped(result);
            if (results.Count == 0)
                ImGui.TextUnformatted("Speed test completed with no results.");
        }
    }

    private void DrawDiagnosticsReport(float contentStartX, float contentWidth)
    {
        var wrapPos = contentStartX + contentWidth;
        SetCardContentStart(contentStartX);
        UiSharedService.TextWrapped(
            "Generates a comprehensive diagnostics report including plugin settings, configuration, " +
            "performance metrics, and trace logs from today. The report is saved as a zip file.", wrapPos);
        ImGuiHelpers.ScaledDummy(5);

        using (ImRaii.Disabled(_diagnosticsReportTask != null && !_diagnosticsReportTask.IsCompleted))
        {
            SetCardContentStart(contentStartX);
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.FileArchive, "Generate Diagnostics Report"))
            {
                _diagnosticsReportResult = null;
                _workTracker.TryRun(_ => GenerateDiagnosticsReportAsync(), out _diagnosticsReportTask);
            }
        }

        if (_diagnosticsReportTask != null && !_diagnosticsReportTask.IsCompleted)
        {
            ImGuiHelpers.ScaledDummy(5);
            SetCardContentStart(contentStartX);
            UiSharedService.ColorTextWrapped("Generating report...", UIColors.Get("LightlessYellow"), wrapPos);
        }

        if (_diagnosticsReportTask != null && _diagnosticsReportTask.IsCompleted)
        {
            _diagnosticsReportResult ??= GetCompletedDiagnosticResult(_diagnosticsReportTask);
            if (_diagnosticsReportResult != null)
            {
                SetCardContentStart(contentStartX);
                if (_diagnosticsReportResult.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
                {
                    UiSharedService.ColorTextWrapped(_diagnosticsReportResult, UIColors.Get("DimRed"), wrapPos);
                }
                else
                {
                    UiSharedService.ColorTextWrapped(_diagnosticsReportResult, UIColors.Get("LightlessGreen"), wrapPos);
                    SetCardContentStart(contentStartX);
                    if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.FolderOpen, "Open Location"))
                    {
                        try
                        {
                            var dir = Path.GetDirectoryName(_diagnosticsReportResult.Replace("Report saved to: ", ""));
                            if (!string.IsNullOrEmpty(dir))
                                Process.Start("explorer.exe", dir);
                        }
                        catch {}
                    }
                }
            }
        }
    }

    private void DrawDoctorDiag(float contentStartX, float contentWidth)
    {
        var wrapPos = contentStartX + contentWidth;
        SetCardContentStart(contentStartX);
        UiSharedService.TextWrapped(
            "Runs storage validation and speed test automatically, then generates a full diagnostics report " +
            "with the results included.", wrapPos);
        ImGuiHelpers.ScaledDummy(5);

        ImGuiHelpers.ScaledDummy(5);

        using (ImRaii.Disabled(_doctorTask != null && !_doctorTask.IsCompleted))
        {
            SetCardContentStart(contentStartX);
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.UserMd, "Run Doctor Diag"))
            {
                _doctorResult = null;
                _doctorStatus.Clear();
                _workTracker.TryRun(RunDoctorAsync, out _doctorTask);
            }
        }

        if (_doctorTask != null && !_doctorTask.IsCompleted)
        {
            ImGuiHelpers.ScaledDummy(5);
            SetCardContentStart(contentStartX);
            UiSharedService.ColorTextWrapped(_doctorStatus.Value ?? "Starting doctor...", UIColors.Get("LightlessYellow"), wrapPos);
        }

        if (_doctorTask != null && _doctorTask.IsCompleted)
        {
            _doctorResult ??= GetCompletedDiagnosticResult(_doctorTask);
            if (_doctorResult != null)
            {
                SetCardContentStart(contentStartX);
                if (_doctorResult.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
                {
                    UiSharedService.ColorTextWrapped(_doctorResult, UIColors.Get("DimRed"), wrapPos);
                }
                else
                {
                    UiSharedService.ColorTextWrapped(_doctorResult, UIColors.Get("LightlessGreen"), wrapPos);
                    SetCardContentStart(contentStartX);
                    if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.FolderOpen, "Open Location##doctor"))
                    {
                        try
                        {
                            var dir = Path.GetDirectoryName(_doctorResult.Replace("Doctor completed. Report saved to: ", ""));
                            if (!string.IsNullOrEmpty(dir))
                                Process.Start("explorer.exe", dir);
                        }
                        catch {}
                    }
                }
            }
        }
    }

    private static string? GetCompletedDiagnosticResult(Task<string?> task)
    {
        return task.Status switch
        {
            TaskStatus.RanToCompletion => task.Result,
            TaskStatus.Canceled => "Error: Operation canceled.",
            TaskStatus.Faulted => $"Error: {task.Exception!.GetBaseException().Message}",
            _ => null,
        };
    }

    private async Task<string?> GenerateDiagnosticsReportAsync(string? doctorResultsPath = null)
    {
        try
        {
            var configDir = Path.GetDirectoryName(_ctx.ConfigService.ConfigurationPath) ?? Environment.CurrentDirectory;
            var timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
            var reportFileName = $"lightless_diagnostics_{timestamp}.json";
            var reportPath = Path.Combine(configDir, reportFileName);
            var zipFileName = $"lightless_diagnostics_{timestamp}.zip";
            var zipPath = Path.Combine(configDir, zipFileName);

            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version!;
            var isTesting = version.Revision > 0;
            var versionString = isTesting
                ? $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}"
                : $"{version.Major}.{version.Minor}.{version.Build}";

            var wasPerformanceLoggingEnabled = _ctx.ConfigService.Current.LogPerformance;
            if (!wasPerformanceLoggingEnabled)
            {
                _ctx.ConfigService.Current.LogPerformance = true;
                _ctx.ConfigService.Save();
                await Task.Delay(1000).ConfigureAwait(false);
            }

            var performanceMetrics = _ctx.PerformanceCollector.GetPerformanceStatsText(60);

            if (!wasPerformanceLoggingEnabled)
            {
                _ctx.ConfigService.Current.LogPerformance = false;
                _ctx.ConfigService.Save();
            }

            var isWine = _ctx.DalamudUtilService.IsWine;
            var selfPlayerAddress = await _ctx.DalamudUtilService.RunOnFrameworkThread(
                _ctx.DalamudUtilService.GetPlayerPtr).ConfigureAwait(false);

            var report = new Dictionary<string, object?>
            {
                ["generatedAt"] = DateTime.Now.ToString("O", CultureInfo.InvariantCulture),
                ["uid"] = _ctx.ApiController.IsConnected ? _ctx.ApiController.UID : "Not connected",
                ["pluginVersion"] = versionString,
                ["pluginVersionType"] = isTesting ? "Testing" : "Stable",
                ["activeDalamudPlugins"] = GetActiveDalamudPlugins(),
                ["textureOptimizationSettings"] = new Dictionary<string, object>
                {
                    ["enableUncompressedTextureCompression"] = _ctx.PlayerPerformanceConfigService.Current.EnableUncompressedTextureCompression,
                    ["enableTextureDownscale"] = _ctx.PlayerPerformanceConfigService.Current.EnableTextureDownscale,
                    ["textureDownscaleMaxDimension"] = _ctx.PlayerPerformanceConfigService.Current.TextureDownscaleMaxDimension,
                    ["onlyDownscaleUncompressedTextures"] = _ctx.PlayerPerformanceConfigService.Current.OnlyDownscaleUncompressedTextures,
                    ["skipUncompressedTextureCompressionMipMaps"] = _ctx.PlayerPerformanceConfigService.Current.SkipUncompressedTextureCompressionMipMaps,
                    ["keepOriginalTextureFiles"] = _ctx.PlayerPerformanceConfigService.Current.KeepOriginalTextureFiles,
                    ["skipTextureDownscaleForPreferredPairs"] = _ctx.PlayerPerformanceConfigService.Current.SkipTextureDownscaleForPreferredPairs
                },
                ["modelOptimizationSettings"] = new Dictionary<string, object>
                {
                    ["enableModelDecimation"] = _ctx.PlayerPerformanceConfigService.Current.EnableModelDecimation,
                    ["modelDecimationTriangleThreshold"] = _ctx.PlayerPerformanceConfigService.Current.ModelDecimationTriangleThreshold,
                    ["modelDecimationTargetRatio"] = _ctx.PlayerPerformanceConfigService.Current.ModelDecimationTargetRatio,
                    ["modelDecimationAvoidBodyIntersection"] = _ctx.PlayerPerformanceConfigService.Current.ModelDecimationAvoidBodyIntersection,
                    ["keepOriginalModelFiles"] = _ctx.PlayerPerformanceConfigService.Current.KeepOriginalModelFiles,
                    ["skipModelDecimationForPreferredPairs"] = _ctx.PlayerPerformanceConfigService.Current.SkipModelDecimationForPreferredPairs
                },
                ["heightPolicySettings"] = new Dictionary<string, object>
                {
                    ["warnOnExceedingHeightThresholds"] = _ctx.PlayerPerformanceConfigService.Current.WarnOnExceedingHeightThresholds,
                    ["warnOnPreferredPermissionsExceedingHeightThresholds"] = _ctx.PlayerPerformanceConfigService.Current.WarnOnPreferredPermissionsExceedingHeightThresholds,
                    ["autoPausePlayersExceedingHeightThresholds"] = _ctx.PlayerPerformanceConfigService.Current.AutoPausePlayersExceedingHeightThresholds,
                    ["autoPausePlayersWithPreferredPermissionsExceedingHeightThresholds"] = _ctx.PlayerPerformanceConfigService.Current.AutoPausePlayersWithPreferredPermissionsExceedingHeightThresholds,
                    ["useFixedHeightThreshold"] = _ctx.PlayerPerformanceConfigService.Current.HeightAutoPauseUseFixedHeightThreshold,
                    ["thresholdPercent"] = _ctx.PlayerPerformanceConfigService.Current.HeightAutoPauseThresholdPercentV2,
                    ["fixedHeightCentimeters"] = _ctx.PlayerPerformanceConfigService.Current.HeightAutoPauseFixedHeightCentimetersV2,
                    ["fixedHeightUnit"] = _ctx.PlayerPerformanceConfigService.Current.HeightAutoPauseFixedHeightUnit.ToString(),
                    ["ignoredUids"] = (_ctx.PlayerPerformanceConfigService.Current.HeightAutoPauseIgnoredUIDs?.Snapshot ?? []).ToArray(),
                },
                ["storageSettings"] = new Dictionary<string, object>
                {
                    ["location"] = _ctx.ConfigService.Current.CacheFolder,
                    ["maxLocalCacheInGiB"] = _ctx.ConfigService.Current.MaxLocalCacheInGiB,
                    ["useCompactor"] = _ctx.ConfigService.Current.UseCompactor,
                    ["storageIsNTFS"] = _ctx.CacheMonitor.StorageIsNTFS,
                    ["storageIsBtrfs"] = _ctx.CacheMonitor.StorageIsBtrfs,
                    ["skippedInitialValidation"] = _ctx.ConfigService.Current.SkippedInitialValidation,
                    ["lastValidatedVersion"] = _ctx.ConfigService.Current.LastValidatedVersion,
                },
                ["storageState"] = new Dictionary<string, object?>
                {
                    ["cacheSizeBytes"] = _ctx.CacheMonitor.FileCacheSize,
                    ["cacheSize"] = UiSharedService.ByteToString(_ctx.CacheMonitor.FileCacheSize),
                    ["totalFiles"] = _ctx.CacheMonitor.TotalFilesStorage,
                    ["cacheEntryCount"] = _ctx.FileCacheManager.FileCacheEntryCount,
                    ["driveFreeBytes"] = _ctx.CacheMonitor.FileCacheDriveFree,
                    ["capacityState"] = _ctx.CacheMonitor.StorageCapacity.State.ToString(),
                    ["capacitySafetyReserveBytes"] = _ctx.CacheMonitor.StorageCapacity.SafetyReserveBytes,
                    ["capacityReservedBytes"] = _ctx.CacheMonitor.StorageCapacity.ReservedBytes,
                    ["capacityBlockedRequestBytes"] = _ctx.CacheMonitor.StorageCapacity.BlockedRequestBytes,
                    ["capacityRequiredFreeBytes"] = _ctx.CacheMonitor.StorageCapacity.RequiredFreeBytes,
                    ["isScanRunning"] = _ctx.CacheMonitor.IsScanRunning,
                    ["haltScanLocks"] = _ctx.CacheMonitor.HaltScanLocks
                        .Where(kvp => kvp.Value > 0)
                        .ToDictionary(kvp => kvp.Key, kvp => (object)kvp.Value),
                },
                ["animationSettings"] = new Dictionary<string, object>
                {
                    ["animationValidationMode"] = _ctx.ConfigService.Current.AnimationValidationModeV2.ToString(),
                },
                ["pairListSettings"] = new Dictionary<string, object>
                {
                    ["showVisiblePairsGreenEye"] = _ctx.ConfigService.Current.ShowVisiblePairsGreenEye,
                    ["showVisibleUsersSeparately"] = _ctx.ConfigService.Current.ShowVisibleUsersSeparately,
                    ["showOfflineUsersSeparately"] = _ctx.ConfigService.Current.ShowOfflineUsersSeparately,
                    ["preferNotesOverNamesForVisible"] = _ctx.ConfigService.Current.PreferNotesOverNamesForVisible,
                    ["showSyncshellUsersInVisible"] = _ctx.ConfigService.Current.ShowSyncshellUsersInVisible,
                    ["groupUpSyncshells"] = _ctx.ConfigService.Current.GroupUpSyncshells
                },
                ["lightfinderSettings"] = new Dictionary<string, object>
                {
                    ["lightfinderAutoEnableOnConnect"] = _ctx.ConfigService.Current.LightfinderAutoEnableOnConnect,
                    ["lightfinderLabelRenderer"] = _ctx.ConfigService.Current.LightfinderLabelRenderer.ToString(),
                    ["lightfinderLabelShowOwn"] = _ctx.ConfigService.Current.LightfinderLabelShowOwn,
                    ["lightfinderLabelShowPaired"] = _ctx.ConfigService.Current.LightfinderLabelShowPaired,
                    ["lightfinderLabelShowHidden"] = _ctx.ConfigService.Current.LightfinderLabelShowHidden,
                    ["syncshellFinderEnabled"] = _ctx.ConfigService.Current.SyncshellFinderEnabled
                },
                ["selfPlayerAddress"] = $"0x{selfPlayerAddress:X}",
                ["isWine"] = isWine,
                ["ptrGuard"] = Utils.PtrGuard.GetDiagnosticInfo(isWine),
                ["connectionState"] = _ctx.ApiController.GetDiagnosticInfo(),
                ["blacklistedUids"] = _ctx.BlacklistService.GetAll(),
                ["shardHealth"] = _ctx.ShardHealthTracker.GetDiagnosticInfo(),
                ["downloadSessionStats"] = _ctx.DownloadSessionStats.GetDiagnosticInfo(),
                ["downloadState"] = _ctx.FileTransferOrchestrator.GetDiagnosticInfo(),
                ["downloadProcessingState"] = _ctx.FileDownloadManager.GetDiagnosticInfo(),
                ["ipcState"] = _ctx.IpcManager.GetDiagnosticInfo(),
                ["cacheMonitorState"] = _ctx.CacheMonitor.GetDiagnosticInfo(),
                ["performanceMetrics"] = performanceMetrics,
            };

            if (!string.IsNullOrEmpty(doctorResultsPath) && File.Exists(doctorResultsPath))
            {
                report["doctorResults"] = await File.ReadAllTextAsync(doctorResultsPath).ConfigureAwait(false);
            }

            var jsonOptions = new JsonSerializerOptions { WriteIndented = true };
            var reportJson = JsonSerializer.Serialize(report, jsonOptions);
            await File.WriteAllTextAsync(reportPath, reportJson).ConfigureAwait(false);

            var traceDir = Path.Combine(configDir, "tracelog");
            var today = DateTime.Now.Date;

            await using (var zipStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write))
            {
                using var archive = new System.IO.Compression.ZipArchive(zipStream, System.IO.Compression.ZipArchiveMode.Create);

                var reportEntry = archive.CreateEntry(reportFileName);
                await using (var entryStream = reportEntry.Open())
                {
                    var reportBytes = Encoding.UTF8.GetBytes(reportJson);
                    await entryStream.WriteAsync(reportBytes).ConfigureAwait(false);
                }

                if (!string.IsNullOrEmpty(doctorResultsPath) && File.Exists(doctorResultsPath))
                {
                    var doctorEntry = archive.CreateEntry(Path.GetFileName(doctorResultsPath));
                    await using (var entryStream = doctorEntry.Open())
                    {
                        var doctorBytes = await File.ReadAllBytesAsync(doctorResultsPath).ConfigureAwait(false);
                        await entryStream.WriteAsync(doctorBytes).ConfigureAwait(false);
                    }
                }

                if (Directory.Exists(traceDir))
                {
                    foreach (var fileInfo in new DirectoryInfo(traceDir).GetFiles("*.log"))
                    {
                        var logFile = fileInfo.FullName;
                        if (fileInfo.LastWriteTime.Date == today)
                        {
                            try
                            {
                                var entry = archive.CreateEntry($"tracelog/{fileInfo.Name}");
                                await using var entryStream = entry.Open();
                                await using var fileStream = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                                await fileStream.CopyToAsync(entryStream).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                _ctx.Logger.LogWarning(ex, "Could not include log file {File} in diagnostics", logFile);
                            }
                        }
                    }
                }

                var eventLogDir = _ctx.EventAggregator.EventLogFolder;
                if (Directory.Exists(eventLogDir))
                {
                    foreach (var fileInfo in new DirectoryInfo(eventLogDir).GetFiles("*.log"))
                    {
                        var logFile = fileInfo.FullName;
                        if (fileInfo.LastWriteTime.Date == today)
                        {
                            try
                            {
                                var entry = archive.CreateEntry($"eventlog/{fileInfo.Name}");
                                await using var entryStream = entry.Open();
                                await using var fileStream = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                                await fileStream.CopyToAsync(entryStream).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                _ctx.Logger.LogWarning(ex, "Could not include event log file {File} in diagnostics", logFile);
                            }
                        }
                    }
                }

                try
                {
                    var pairSnapshot = _ctx.PairUiService.GetSnapshot();
                    foreach (var (uid, pair) in pairSnapshot.PairsByUid)
                    {
                        try
                        {
                            var debugInfo = pair.GetDebugInfo();
                            var penumbraDump = await SettingsHelper.BuildPenumbraCollectionDumpAsync(
                                pair, debugInfo, _ctx.IpcManager, _ctx.Logger).ConfigureAwait(false);
                            var pairText = SettingsHelper.BuildPairDiagnosticsText(
                                pair, pairSnapshot, _ctx.EventAggregator, penumbraDump);
                            var pairDir = pair.IsVisible ? "pairs/visible" : "pairs/not-visible";
                            {
                                var pairEntry = archive.CreateEntry($"{pairDir}/{uid}.txt");
                                await using var pairEntryStream = pairEntry.Open();
                                await pairEntryStream.WriteAsync(Encoding.UTF8.GetBytes(pairText)).ConfigureAwait(false);
                            }

                            if (pair.LastReceivedCharacterData is { } pairCharData)
                            {
                                var pairDataJson = JsonSerializer.Serialize(pairCharData, new JsonSerializerOptions { WriteIndented = true });
                                var pairDataEntry = archive.CreateEntry($"{pairDir}/{uid}_data.json");
                                await using var pairDataStream = pairDataEntry.Open();
                                await pairDataStream.WriteAsync(Encoding.UTF8.GetBytes(pairDataJson)).ConfigureAwait(false);
                            }
                        }
                        catch (Exception ex)
                        {
                            _ctx.Logger.LogWarning(ex, "Could not include pair diagnostics for {Uid}", uid);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _ctx.Logger.LogWarning(ex, "Could not generate pair diagnostics for report");
                }

                if (_ctx.CharacterDataSnapshotProvider.CurrentSnapshot is { } lastCharData)
                {
                    try
                    {
                        var lastDataJson = JsonSerializer.Serialize(lastCharData, new JsonSerializerOptions { WriteIndented = true });
                        var lastEntry = archive.CreateEntry("last_character_data.json");
                        await using var lastEntryStream = lastEntry.Open();
                        await lastEntryStream.WriteAsync(Encoding.UTF8.GetBytes(lastDataJson)).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _ctx.Logger.LogWarning(ex, "Could not include last character data in diagnostics");
                    }
                }
            }

            try { File.Delete(reportPath); } catch {}

            return $"Report saved to: {zipPath}";
        }
        catch (Exception ex)
        {
            _ctx.Logger.LogError(ex, "Failed to generate diagnostics report");
            return $"Error generating report: {ex.Message}";
        }
    }

    private List<string> GetActiveDalamudPlugins()
    {
        try
        {
            return _ctx.PluginInterface.InstalledPlugins
                .Where(p => p.IsLoaded)
                .Select(p => $"{p.Name} ({p.Version})")
                .OrderBy(p => p)
                .ToList();
        }
        catch (Exception ex)
        {
            _ctx.Logger.LogWarning(ex, "Failed to get installed plugins list");
            return ["Unable to retrieve plugin list"];
        }
    }

    private async Task<string?> RunDoctorAsync(CancellationToken cancellationToken)
    {
        try
        {
            var configDir = Path.GetDirectoryName(_ctx.ConfigService.ConfigurationPath) ?? Environment.CurrentDirectory;
            var timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
            var doctorResultsPath = Path.Combine(configDir, $"lls_doctor_results_{timestamp}.txt");
            var sb = new StringBuilder();

            sb.AppendLine("========================================");
            sb.AppendLine("LIGHTLESS - DOCTOR DIAG");
            sb.AppendLine($"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine("========================================");
            sb.AppendLine();

            _doctorStatus.Report("[1/4] Running storage validation...");
            sb.AppendLine("=== STORAGE VALIDATION ===");
            try
            {
                var validationProgress = new DoctorStageProgress<FileCacheEntity>(_doctorStatus, "[1/4] Validating storage");
                var validationResult = await Task.Run(() =>
                        _ctx.FileCacheManager.ValidateLocalIntegrity(validationProgress, cancellationToken))
                    .ConfigureAwait(false);

                if (validationResult.Count > 0)
                {
                    sb.AppendLine($"Validation issues found: {validationResult.Count}");
                    sb.AppendLine($"Details: {SettingsHelper.FormatValidationResults(validationResult)}");
                }
                else
                {
                    sb.AppendLine("Result: No issues found");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"Result: Error - {ex.Message}");
            }
            sb.AppendLine();

            _doctorStatus.Report("[2/4] Rebuilding file cache index...");
            cancellationToken.ThrowIfCancellationRequested();
            sb.AppendLine("=== FILE CACHE INDEX REBUILD ===");
            try
            {
                var rebuildProgress = new DoctorStageProgress<string?>(_doctorStatus, "[2/4] Rebuilding cache index");

                var rebuildResult = await _ctx.FileCacheManager.RebuildFromCacheFolderAsync(rebuildProgress).ConfigureAwait(false);

                sb.AppendLine("--- Before Deletion ---");
                sb.AppendLine($"FileCache.db Size: {UiSharedService.ByteToString(rebuildResult.OldFileSize)} ({rebuildResult.OldFileSize} bytes)");
                sb.AppendLine($"FileCache.db Entries: {rebuildResult.OldEntryCount}");
                sb.AppendLine();

                if (rebuildResult.Success)
                {
                    sb.AppendLine($"Result: Rebuild successful");
                }
                else
                {
                    sb.AppendLine($"Result: Rebuild failed - {rebuildResult.Error}");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"Result: Error - {ex.Message}");
            }
            sb.AppendLine();

            _doctorStatus.Report("[3/4] Running speed test...");
            sb.AppendLine("=== SPEED TEST ===");
            try
            {
                if (_ctx.ApiController.IsConnected)
                {
                    _doctorStatus.Report("[3/4] Fetching server list...");
                    var servers = await _ctx.FileTransferOrchestrator.GetDownloadServersAsync(cancellationToken).ConfigureAwait(false);
                    if (servers is { Servers.Count: > 0 })
                    {
                        _doctorStatus.Report($"[3/4] Running speed test on {servers.Servers.Count} servers...");
                        using var speedTestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        speedTestCts.CancelAfter(TimeSpan.FromMinutes(5));
                        var speedResults = await SettingsHelper.RunSpeedTestAsync(_ctx.FileTransferOrchestrator, servers, speedTestCts.Token).ConfigureAwait(false);
                        if (speedResults.Count > 0)
                        {
                            foreach (var result in speedResults)
                            {
                                sb.AppendLine(result);
                            }
                        }
                        else
                        {
                            sb.AppendLine("Result: No speed test results");
                        }
                    }
                    else
                    {
                        sb.AppendLine("Result: No download servers found");
                    }
                }
                else
                {
                    sb.AppendLine("Result: Skipped - not connected to service");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"Result: Error - {ex.Message}");
            }
            sb.AppendLine();

            sb.AppendLine("========================================");
            sb.AppendLine("END OF DOCTOR RESULTS");
            sb.AppendLine("========================================");

            _doctorStatus.Report("[4/4] Generating diagnostics report...");
            cancellationToken.ThrowIfCancellationRequested();
            await File.WriteAllTextAsync(doctorResultsPath, sb.ToString()).ConfigureAwait(false);

            _doctorStatus.Report("[4/4] Packaging report with logs...");
            var reportResult = await GenerateDiagnosticsReportAsync(doctorResultsPath).ConfigureAwait(false);

            try { File.Delete(doctorResultsPath); } catch {}

            _doctorStatus.Clear();
            return reportResult?.Replace("Report saved to:", "Doctor completed. Report saved to:");
        }
        catch (Exception ex)
        {
            _ctx.Logger.LogError(ex, "Failed to run all-in-one doctor");
            return $"Error running doctor: {ex.Message}";
        }
    }
    // ─── Card Layout Helpers ─────────────────────────────────────────

    private readonly record struct SettingsCardLayout(
        SettingsCardStyle Style,
        Vector2 Min,
        float Width,
        float Scale,
        float ContentStartX,
        float ContentWidth);

    private static SettingsCardLayout BeginSettingsCard(string title, SettingsCardStyle? styleOverride = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var style = styleOverride ?? new SettingsCardStyle();
        var min = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var contentInsetX = style.ContentInsetX * scale;
        var contentWidth = MathF.Max(1f, width - (contentInsetX * 2f));
        var contentStartX = ImGui.GetCursorPosX() + contentInsetX;

        ImGui.Dummy(new Vector2(0f, SettingsCard.CalcHeaderReserve(title, style)));
        ImGui.SetCursorPosX(contentStartX);
        return new SettingsCardLayout(style, min, width, scale, contentStartX, contentWidth);
    }

    private void EndSettingsCard(string title, Vector4 accent, in SettingsCardLayout layout)
    {
        ImGui.Dummy(new Vector2(0f, layout.Style.BottomPadding * layout.Scale));
        var cardMax = new Vector2(layout.Min.X + layout.Width, ImGui.GetItemRectMax().Y);
        _ctx.RegisterSearchHighlight(title, accent, layout.Min, cardMax);
        SettingsCardScope.DrawBackgroundCard(title, accent, layout.Min, cardMax, layout.Style);
        ImGui.Dummy(new Vector2(0f, 10f * layout.Scale));
    }

    private static void AddSettingsCardSectionSpacing(float contentStartX)
    {
        ImGui.Dummy(new Vector2(0f, ImGui.GetStyle().ItemSpacing.Y));
        ImGui.SetCursorPosX(contentStartX);
    }

    private static void SetCardContentStart(float contentStartX)
    {
        ImGui.SetCursorPosX(contentStartX);
    }

    private static void DrawSettingsCardInfoCallout(float contentStartX, float contentWidth, params string[] sections)
    {
        AddSettingsCardSectionSpacing(contentStartX);
        InfoCallout.Draw(sections, UIColors.Get("LightlessPurpleActive"), contentWidth, InfoCalloutStyle.InsideCard);
    }
}