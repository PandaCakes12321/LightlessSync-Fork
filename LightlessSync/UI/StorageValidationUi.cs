using System.Numerics;
using System.Reflection;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.UI;

internal sealed class StorageValidationUi : WindowMediatorSubscriberBase
{
    private readonly FileCacheManager _fileCacheManager;
    private readonly LightlessConfigService _configService;
    private readonly UiSharedService _uiShared;

    private readonly ValueProgress<(int completed, int total, FileCacheEntity current)> _validationProgress = new();
    private readonly RuntimeScopeWorkTracker _workTracker = new();
    private CancellationTokenSource? _validationCts;
    private Task<List<FileCacheManager.ValidationFailure>>? _validationTask;
    private bool _hasShownCompletion;
    private bool _needsInitialPosition;

    public StorageValidationUi(
        ILogger<StorageValidationUi> logger,
        LightlessMediator mediator,
        FileCacheManager fileCacheManager,
        LightlessConfigService configService, UiSharedService uiShared,
        PerformanceCollectorService performanceCollectorService, ShutdownParticipants shutdownParticipants) : base(logger,
        mediator, "Lightless Sync — Storage Validation (0%)###StorageValidationWindow", performanceCollectorService)
    {
        _fileCacheManager = fileCacheManager;
        _configService = configService;
        _uiShared = uiShared;

        RespectCloseHotkey = false;
        ShowCloseButton = false;

        Flags = ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoDocking;

        PositionCondition = ImGuiCond.Appearing;

        WindowBuilder.For(this)
            .AllowPinning(false)
            .AllowClickthrough(false)
            .SetFixedSize(new Vector2(500, 280))
            .Apply();

        SubscribeUi<StartStorageValidationMessage>(_ => StartValidation());
        shutdownParticipants.Register(ShutdownAsync);
    }

    public override void PreDraw()
    {
        base.PreDraw();

        if (_validationTask == null || !_validationTask.IsCompleted)
        {
            var currentProgress = _validationProgress.Value;
            var percent = currentProgress.total > 0
                ? (int)((float)currentProgress.completed / currentProgress.total * 100)
                : 0;
            WindowName = $"Lightless Sync — Storage Validation ({percent}%)###StorageValidationWindow";
        }
        else
        {
            WindowName = "Lightless Sync — Storage Validation (Complete)###StorageValidationWindow";
        }

        if (_needsInitialPosition)
        {
            _needsInitialPosition = false;
            var viewport = ImGui.GetMainViewport();
            var center = viewport.GetCenter();
            var windowSize = new Vector2(500f * ImGuiHelpers.GlobalScale, 280f * ImGuiHelpers.GlobalScale);
            ImGui.SetNextWindowPos(center - windowSize / 2f, ImGuiCond.Always);
        }

        if (_validationTask != null && _validationTask.IsCompleted && !_hasShownCompletion)
        {
            _hasShownCompletion = true;
            ImGui.SetNextWindowCollapsed(false, ImGuiCond.Always);
        }
    }

    private void StartValidation()
    {
        if (_validationTask is { IsCompleted: false })
        {
            return;
        }

        _validationProgress.Clear();
        _hasShownCompletion = false;
        _needsInitialPosition = true;

        var cancellation = new CancellationTokenSource();
        Interlocked.Exchange(ref _validationCts, cancellation)?.Dispose();
        if (!_workTracker.TryRun(async token =>
            {
                var result = await _fileCacheManager.ValidateLocalIntegrity(_validationProgress, token);
                if (!token.IsCancellationRequested)
                {
                    _configService.Current.LastValidatedVersion =
                        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? string.Empty;
                    _configService.Current.SkippedInitialValidation = false;
                    _configService.Save();
                }

                return result;
            }, cancellation.Token, out _validationTask))
        {
            _validationTask = null;
            return;
        }

        IsOpen = true;
    }

    public Task ShutdownAsync()
    {
        return _workTracker.ShutdownAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            base.Dispose(disposing);
            return;
        }

        try
        {
            _workTracker.Dispose();
        }
        finally
        {
            Interlocked.Exchange(ref _validationCts, null)?.Dispose();
            base.Dispose(disposing);
        }
    }

    private void CancelValidation()
    {
        _validationCts?.Cancel();

        _configService.Current.LastValidatedVersion =
            Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? string.Empty;
        _configService.Current.SkippedInitialValidation = true;
        _configService.Save();
    }

    protected override void DrawInternal()
    {
        ImGuiHelpers.ScaledDummy(5);

        if (_validationTask == null || !_validationTask.IsCompleted)
        {
            Flags &= ~ImGuiWindowFlags.NoCollapse;
            UiSharedService.TextWrapped("Version change detected, we will validate your Lightless storage to ensure the integrity of cached files. This may take a while depending on your storage size...");
            ImGuiHelpers.ScaledDummy(5);
            UiSharedService.TextWrapped("This window can be moved around, and minimized with the arrow on the top right. The window will expand when validation is completed.");
            ImGuiHelpers.ScaledDummy(5);
            var currentProgress = _validationProgress.Value;
            var progress = currentProgress.total > 0 ? (float)currentProgress.completed / currentProgress.total : 0f;
            var percent = (int)(progress * 100);

            ImGui.ProgressBar(progress, new Vector2(-1, 24), $"{percent}% ({currentProgress.completed} / {currentProgress.total})");

            if (currentProgress.current != null)
            {
                var filename = Path.GetFileName(currentProgress.current.ResolvedFilepath ?? "");
                if (filename.Length > 50)
                    filename = filename[..47] + "...";
                ImGui.TextColored(new Vector4(0.7f, 0.7f, 0.7f, 1f), $"Current: {filename}");
            }

            ImGuiHelpers.ScaledDummy(3);

            ImGui.TextColored(UIColors.Get("DimRed"), "⚠ Skipping validation may result in refusal of support.");
            ImGuiHelpers.ScaledDummy(3);
            ImGui.TextColored(UIColors.Get("DimRed"), "If you would like to validate at another time, Go to Settings > Diagnostics.");
            ImGuiHelpers.ScaledDummy(3);
            if (_uiShared.IconTextButton(FontAwesomeIcon.Times, "Skip Validation"))
            {
                CancelValidation();
            }
            UiSharedService.AttachToolTip("Warning: If you skip validation, support may not be provided for issues that could have been detected by validation.");
        }
        else if (_validationTask.IsCanceled)
        {
            using (ImRaii.PushFont(UiBuilder.IconFont))
            {
                ImGui.TextColored(UIColors.Get("LightlessYellow"), FontAwesomeIcon.Ban.ToIconString());
            }
            ImGui.SameLine();
            ImGui.TextColored(UIColors.Get("LightlessYellow"), "Validation Skipped");
            ImGuiHelpers.ScaledDummy(5);
            UiSharedService.TextWrapped("Storage validation was skipped. You can run it manually from Settings > Diagnostics.");
            UiSharedService.ColorTextWrapped("Note: Support may be limited for issues that could have been detected by validation.", UIColors.Get("DimRed"));

            ImGuiHelpers.ScaledDummy(10);
            if (_uiShared.IconTextButton(FontAwesomeIcon.Check, "Close"))
            {
                IsOpen = false;
            }
        }
        else
        {
            if (_validationTask.IsCompletedSuccessfully)
            {
                var failures = _validationTask.Result;
                if (failures.Count == 0)
                {
                    using (ImRaii.PushFont(UiBuilder.IconFont))
                    {
                        ImGui.TextColored(UIColors.Get("LightlessGreen"), FontAwesomeIcon.CheckCircle.ToIconString());
                    }
                    ImGui.SameLine();
                    ImGui.TextColored(UIColors.Get("LightlessGreen"), "Validation Complete");
                    ImGuiHelpers.ScaledDummy(5);
                    UiSharedService.TextWrapped("All files in your storage are valid. No issues were found.");
                }
                else
                {
                    using (ImRaii.PushFont(UiBuilder.IconFont))
                    {
                        ImGui.TextColored(UIColors.Get("LightlessYellow"), FontAwesomeIcon.ExclamationTriangle.ToIconString());
                    }
                    ImGui.SameLine();
                    ImGui.TextColored(UIColors.Get("LightlessYellow"), "Validation Complete with Issues");
                    ImGuiHelpers.ScaledDummy(5);

                    var missing = failures.Count(f => f.FailureReason == FileCacheManager.ValidationFailure.Reason.Missing);
                    var mismatch = failures.Count(f => f.FailureReason == FileCacheManager.ValidationFailure.Reason.HashMismatch);
                    var errors = failures.Count(f => f.FailureReason == FileCacheManager.ValidationFailure.Reason.Error);

                    UiSharedService.TextWrapped($"Found issues with {failures.Count} cache entries");
                    using (ImRaii.PushIndent(10f))
                    {
                        if (missing > 0) ImGui.TextUnformatted($"• Missing: {missing}");
                        if (mismatch > 0) ImGui.TextUnformatted($"• Hash mismatch: {mismatch}");
                        if (errors > 0) ImGui.TextUnformatted($"• Errors: {errors}");
                    }
                }
            }
            else if (_validationTask.IsFaulted)
            {
                using (ImRaii.PushFont(UiBuilder.IconFont))
                {
                    ImGui.TextColored(UIColors.Get("DimRed"), FontAwesomeIcon.TimesCircle.ToIconString());
                }
                ImGui.SameLine();
                ImGui.TextColored(UIColors.Get("DimRed"), "Validation Failed");
                ImGuiHelpers.ScaledDummy(5);
                UiSharedService.TextWrapped("An error occurred during validation. Check the logs for details.");
            }

            ImGuiHelpers.ScaledDummy(10);
            if (_uiShared.IconTextButton(FontAwesomeIcon.Check, "Close"))
            {
                IsOpen = false;
            }
        }
    }
}

public record StartStorageValidationMessage : MessageBase;
