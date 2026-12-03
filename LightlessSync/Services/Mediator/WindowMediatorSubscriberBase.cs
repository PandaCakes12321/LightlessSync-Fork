using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.UI.Style;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Numerics;

namespace LightlessSync.Services.Mediator;

public abstract class WindowMediatorSubscriberBase : Window, IMediatorSubscriber, IDisposable
{
    protected readonly ILogger _logger;
    protected readonly PerformanceCollectorService _performanceCollectorService;
    private readonly Action _drawAction;
    private readonly string _drawPerformanceCounterName;
    private ConcurrentQueue<(Action Action, IMediatorExecutionGuard? Guard)>? _pendingUiActions;
    private int _disposed;
    private LayoutResetState _layoutResetState;
    private LayoutOverrides _layoutBeforeReset;

    private static readonly Vector2 _defaultWindowOffset = new(60f, 60f);

    private enum LayoutResetState
    {
        None,
        Pending,
        Applied,
    }

    private readonly record struct LayoutOverrides(
        Vector2? Position, ImGuiCond PositionCondition,
        Vector2? Size, ImGuiCond SizeCondition,
        bool? Collapsed, ImGuiCond CollapsedCondition);

    protected WindowMediatorSubscriberBase(ILogger logger, LightlessMediator mediator, string name,
        PerformanceCollectorService performanceCollectorService, bool subscribeToUiToggle = true) : base(name)
    {
        _logger = logger;
        Mediator = mediator;
        _performanceCollectorService = performanceCollectorService;
        _drawAction = DrawInternal;
        _drawPerformanceCounterName = PerformanceCollectorService.BuildCounterName(this, "Draw");
        _logger.LogTrace("Creating {type}", GetType());
        AllowBackgroundBlur = false;

        SubscribeUi<ResetUiLayoutMessage>(_ =>
        {
            RestoreLayoutAfterReset();
            _layoutResetState = LayoutResetState.Pending;
            OnLayoutResetRequested();
        });

        if (subscribeToUiToggle)
        {
            SubscribeUi<UiToggleMessage>((msg) =>
            {
                if (msg.UiType == GetType())
                {
                    Toggle();
                }
            });
        }
    }

    public LightlessMediator Mediator { get; }
    internal bool IsTemporarilyHidden { get; set; }

    /// <summary> Subscribes a visual state handler that runs in the window host's draw pass. </summary>
    protected void SubscribeUi<T>(Action<T> handler) where T : MessageBase
    {
        Mediator.Subscribe<T>(this, message => QueueUiAction(() => handler(message)));
    }

    /// <summary> Queues visual state changes without accessing the window from a worker. </summary>
    protected void QueueUiAction(Action action)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var queue = LazyInitializer.EnsureInitialized(ref _pendingUiActions);
        queue.Enqueue((action, MediatorExecutionScope.Capture()));
        // Disposal may have cleared the queue while this producer was enqueuing.
        if (Volatile.Read(ref _disposed) != 0)
            queue.Clear();
    }

    /// <summary> Called by the host before drawing, including for closed windows. </summary>
    internal void ProcessUiActions()
    {
        var queue = Volatile.Read(ref _pendingUiActions);
        if (queue is null)
            return;

        while (queue.TryDequeue(out var pending))
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            try
            {
                if (pending.Guard is null)
                    pending.Action();
                else
                    pending.Guard.TryRun(pending.Action);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to update {WindowType}", GetType().Name);
            }
        }
    }

    /// <summary>
    /// Hook that lets a subclass execute code after `/light resetui`. Used by CompactUi to open itself
    /// after reset, since that seems like good UX.
    /// </summary>
    protected virtual void OnLayoutResetRequested()
    {
    }

    /// <summary>
    /// Used to reset window position via `/light resetui`.
    /// </summary>
    public override void PreDraw()
    {
        base.PreDraw();
        RestoreLayoutAfterReset();
        ApplyPendingLayoutReset();
    }

    private void ApplyPendingLayoutReset()
    {
        if (_layoutResetState != LayoutResetState.Pending)
            return;

        _layoutBeforeReset = new(Position, PositionCondition, Size, SizeCondition, Collapsed, CollapsedCondition);

        Position ??= ForceMainWindow
            ? _defaultWindowOffset
            : ImGui.GetMainViewport().Pos + _defaultWindowOffset;
        PositionCondition = ImGuiCond.Always;
        Size ??= Vector2.Zero;
        SizeCondition = ImGuiCond.Always;
        Collapsed = false;
        CollapsedCondition = ImGuiCond.Always;

        IsPinned = false;
        IsClickthrough = false;

        _layoutResetState = LayoutResetState.Applied;
    }

    private void RestoreLayoutAfterReset()
    {
        if (_layoutResetState != LayoutResetState.Applied)
            return;

        Position = _layoutBeforeReset.Position;
        PositionCondition = _layoutBeforeReset.PositionCondition;
        Size = _layoutBeforeReset.Size;
        SizeCondition = _layoutBeforeReset.SizeCondition;
        Collapsed = _layoutBeforeReset.Collapsed;
        CollapsedCondition = _layoutBeforeReset.CollapsedCondition;
        _layoutResetState = LayoutResetState.None;
    }

    public override bool DrawConditions()
        => !IsTemporarilyHidden && base.DrawConditions();

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    public override void Draw()
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.UIWindowDraw);
        var useLightlessBackdrop = MainStyle.ShouldUseTheme;
        AllowBackgroundBlur = !useLightlessBackdrop;
        if (useLightlessBackdrop)
            WindowBackdropRenderer.Draw(Flags, BgAlpha);

        _performanceCollectorService.LogPerformance(_drawPerformanceCounterName, _drawAction);
    }

    protected abstract void DrawInternal();

    public virtual Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    protected virtual void Dispose(bool disposing)
    {
        Interlocked.Exchange(ref _disposed, 1);
        Volatile.Read(ref _pendingUiActions)?.Clear();
        _logger.LogTrace("Disposing {type}", GetType());

        Mediator.UnsubscribeAll(this);
    }
}