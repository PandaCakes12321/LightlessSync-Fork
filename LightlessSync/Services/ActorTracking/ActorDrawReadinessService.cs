using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using LightlessSync.Interop;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.Services.ActorTracking;

/// <summary> coordinates actor draw state waits and global draw-block checks </summary>
public sealed class ActorDrawReadinessService(
    IFramework framework,
    IClientState clientState,
    ActorObjectService actorObjectService,
    DrawObjectTrackingService drawObjectTracking,
    BlockedCharacterHandler blockedCharacterHandler,
    PerformanceCollectorService performanceCollector,
    LightlessMediator mediator) : IHostedService, IMediatorSubscriber
{
    internal const int DefaultPollIntervalMs = 250;
    internal const int ActiveRedrawPollIntervalMs = 125;
    private const int DefaultGlobalBlockRetryDelayMs = 750;
    private const int MaxRedrawProbesPerFrame = 4;

    private readonly GlobalDrawBlockTracker _globalDrawBlock = new(DefaultPollIntervalMs);
    private readonly ActorRuntimeStateCache _runtimeStates = new(address =>
        actorObjectService.TryGetObjectRuntimeStateOnFrameworkThread(address, out var state) ? state : null);
    private readonly ConcurrentDictionary<nint, PendingActorRedraw> _redraws = new();
    private readonly ConcurrentDictionary<nint, PendingRedrawReadinessCheck> _beforeRedraw = new();
    private readonly List<(PendingActorRedraw? Requested, PendingRedrawReadinessCheck? Admission)> _frameProbes = [];
    private int _nextFrameProbe;
    private int _pendingRedrawCount;
    private volatile bool _trackingRedraws;

    private bool IsGlobalDrawBlocked => _globalDrawBlock.IsActive;
    internal bool HasPendingRedraws => Volatile.Read(ref _pendingRedrawCount) != 0;
    LightlessMediator IMediatorSubscriber.Mediator => mediator;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        mediator.Subscribe<PenumbraRedrawMessage>(this, ObserveRedrawShow);
        mediator.Subscribe<DrawObjectLinkedMessage>(this, ObserveRedrawLink);
        mediator.Subscribe<DrawObjectUnlinkedMessage>(this, ObserveRedrawUnlink);
        _trackingRedraws = true;
        framework.Update += OnFrameworkUpdate;
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _trackingRedraws = false;
        framework.Update -= OnFrameworkUpdate;
        mediator.UnsubscribeAll(this);
        foreach (var (_, redraw) in _redraws)
            StopTrackingRedraw(redraw);
        List<Task>? runningAdmissions = null;
        foreach (var (address, check) in _beforeRedraw)
        {
            check.Interrupt();
            UnregisterProbe(_beforeRedraw, address, check);
            if (!check.Completion.Task.IsCompleted)
                (runningAdmissions ??= []).Add(check.Completion.Task);
        }
        _globalDrawBlock.Clear();
        if (runningAdmissions is not null)
        {
            await Task.WhenAll(runningAdmissions).WaitAsync(cancellationToken)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    internal PendingActorRedraw? TryTrackRedraw(GameObjectHandler? handler, GameObjectHandler.ObjectIdentity readyTarget,
        CancellationToken token, Func<ActorDrawQuery>? readOwnedDraw = null)
    {
        token.ThrowIfCancellationRequested();
        if (!_trackingRedraws || readyTarget.DrawObjectAddress == nint.Zero)
            return null;

        var redraw = new PendingActorRedraw(handler, readyTarget, token, Environment.TickCount64, readOwnedDraw);
        return TryRegisterProbe(_redraws, readyTarget.Address, redraw) ? redraw : null;
    }

    internal async Task<bool> WaitForOwnedCleanupRedrawAsync(ActorObjectService.ActorDescriptor target,
        Func<ushort, bool> request, CancellationToken token)
    {
        var identity = new GameObjectHandler.ObjectIdentity(target.Address, nint.Zero, target.GameObjectId, 0,
            target.ObjectIndex, 0);
        PendingActorRedraw? trackedRedraw = null;
        bool actorGone = false;

        try
        {
            var initial = await FrameworkThreadUtility.RunAsync(framework, AdmitOnFrameworkThread, token).ConfigureAwait(false);
            if (initial.IsDrawing && !initial.TargetChanged)
                await WaitForPreRedrawReadinessAsync(identity, AdmitOnFrameworkThread, token).ConfigureAwait(false);

            return actorGone || (trackedRedraw is { } tracked
                && await tracked.WaitForCompletionAsync(Timeout.InfiniteTimeSpan).ConfigureAwait(false));
        }
        finally
        {
            if (trackedRedraw is { } tracked)
                StopTrackingRedraw(tracked);
        }

        ActorDrawQuery AdmitOnFrameworkThread()
        {
            token.ThrowIfCancellationRequested();
            if (!_trackingRedraws || FrameworkUnloadUtility.IsUnloadActive(framework))
                return ActorDrawQuery.Empty with { TargetChanged = true };

            var query = ReadFresh();
            actorGone = query.TargetChanged;
            if (query.IsDrawing || actorGone)
                return query;

            var pending = TryTrackRedraw(null, identity with { DrawObjectAddress = query.DrawObjectAddress }, token, ReadFresh);
            if (pending is null)
                return query;

            try
            {
                if (actorObjectService.CanRequestOwnedCleanupRedraw(target))
                {
                    token.ThrowIfCancellationRequested();
                    if (!request(target.ObjectIndex))
                        return query;
                }

                trackedRedraw = pending;
                return query;
            }
            finally
            {
                if (trackedRedraw is null)
                    StopTrackingRedraw(pending);
            }
        }

        ActorDrawQuery ReadFresh()
        {
            if (!actorObjectService.TryReadRedrawRuntimeState(target, out var state))
                return new ActorDrawQuery(target.Address, NativeObjectDrawCondition.ObjectZero, IsDrawing: true);

            return state is { } current
                ? new ActorDrawQuery(current.Address, current.DrawCondition, !current.IsReady) { DrawObjectAddress = current.DrawObjectAddress }
                : ActorDrawQuery.Empty with { TargetChanged = true };
        }
    }

    private bool TryRegisterProbe<T>(ConcurrentDictionary<nint, T> probes, nint address, T probe) where T : class
    {
        if (!_trackingRedraws)
            return false;

        Interlocked.Increment(ref _pendingRedrawCount);
        if (!probes.TryAdd(address, probe))
        {
            Interlocked.Decrement(ref _pendingRedrawCount);
            return false;
        }

        if (_trackingRedraws)
            return true;

        UnregisterProbe(probes, address, probe);
        return false;
    }

    internal void StopTrackingRedraw(PendingActorRedraw redraw)
    {
        redraw.Complete(false);
        UnregisterProbe(_redraws, redraw.Target.Address, redraw);
    }

    private void UnregisterProbe<T>(ConcurrentDictionary<nint, T> probes, nint address, T probe) where T : class
    {
        if (probes.TryRemove(new KeyValuePair<nint, T>(address, probe)))
            Interlocked.Decrement(ref _pendingRedrawCount);
    }

    private void ObserveRedrawShow(PenumbraRedrawMessage message)
    {
        if (_redraws.TryGetValue(message.Address, out var redraw) && redraw.Target.ObjectIndex == message.ObjTblIdx)
            redraw.ObserveShow(framework.LastUpdateUTC, Environment.TickCount64);
        WakeBeforeRedraw(message.Address, message.ObjTblIdx);
    }

    private void ObserveRedrawLink(DrawObjectLinkedMessage message)
    {
        if (_redraws.TryGetValue(message.GameObject, out var redraw) && redraw.Target.ObjectIndex == message.ObjectIndex)
            redraw.ObserveLink(message.DrawObject, framework.LastUpdateUTC);
        WakeBeforeRedraw(message.GameObject, message.ObjectIndex);
    }

    private void ObserveRedrawUnlink(DrawObjectUnlinkedMessage message)
    {
        if (_redraws.TryGetValue(message.GameObject, out var redraw))
            redraw.ObserveUnlink(message.DrawObject);
    }

    private void WakeBeforeRedraw(nint address, int index)
    {
        if (_beforeRedraw.TryGetValue(address, out var check) && check.ObjectIndex == index)
            check.Wake(framework.LastUpdateUTC);
    }

    internal NativeWakeTarget FindNativeWakeTarget(nint actor, ushort index)
    {
        _redraws.TryGetValue(actor, out var requested);
        _beforeRedraw.TryGetValue(actor, out var admission);
        return new NativeWakeTarget(
            requested?.Target.ObjectIndex == index ? requested : null,
            admission?.ObjectIndex == index ? admission : null);
    }

    internal readonly record struct NativeWakeTarget(PendingActorRedraw? Requested, PendingRedrawReadinessCheck? Admission)
    {
        public bool IsPending => Requested is not null || Admission is not null;

        public void Signal()
        {
            Requested?.WakeFromNative();
            Admission?.WakeFromNative();
        }
    }

    private void ProbePendingRedraws(DateTime frame)
    {
        if (!_trackingRedraws || !HasPendingRedraws || FrameworkUnloadUtility.IsUnloadActive(framework))
            return;

        var now = Environment.TickCount64;
        foreach (var (_, redraw) in _redraws)
            _frameProbes.Add((redraw, null));
        foreach (var (_, check) in _beforeRedraw)
            _frameProbes.Add((null, check));

        var pending = _frameProbes.Count;
        if (pending == 0)
            return;

        try
        {
            _nextFrameProbe %= pending;
            int probesRemaining = MaxRedrawProbesPerFrame;
            for (var visited = 0; visited < pending && probesRemaining > 0; visited++)
            {
                var (redraw, admission) = _frameProbes[_nextFrameProbe];
                _nextFrameProbe = (_nextFrameProbe + 1) % pending;
                var probed = redraw is not null
                    ? TryProbeRequestedRedraw(redraw, frame, now)
                    : admission!.TryProbe(frame, now);
                if (probed)
                    probesRemaining--;
            }
        }
        finally
        {
            _frameProbes.Clear();
        }
    }

    private bool TryProbeRequestedRedraw(PendingActorRedraw redraw, DateTime frame, long now)
    {
        if (redraw.IsCompleted || redraw.Token.IsCancellationRequested
            || !redraw.TryBeginProbe(frame, now))
            return false;

        try
        {
            var readOwnedDraw = redraw.ReadOwnedDraw;
            GameObjectHandler.ObjectIdentity? target = redraw.Target;
            var query = readOwnedDraw is not null ? readOwnedDraw() :
                QueryOnFrameworkThread(redraw.Handler!, ref target, false, null, redraw.Token, requireFresh: true);
            if (query.TargetChanged || query.Address == nint.Zero)
                redraw.Complete(readOwnedDraw is not null && query.TargetChanged);
            else if (redraw.ObservesCompletedDraw(query))
                redraw.Complete(true);
        }
        catch (OperationCanceledException) when (redraw.Token.IsCancellationRequested)
        {
            redraw.Cancel();
        }
        catch (Exception ex)
        {
            redraw.Fail(ex);
        }

        return true;
    }

    private async Task<ActorDrawQuery?> WaitForPreRedrawReadinessAsync(GameObjectHandler.ObjectIdentity target,
        Func<ActorDrawQuery> poll, CancellationToken token)
    {
        var check = new PendingRedrawReadinessCheck(target.ObjectIndex, PollIfActive, framework.LastUpdateUTC,
            Environment.TickCount64, token);
        if (!TryRegisterProbe(_beforeRedraw, target.Address, check))
            return null;

        try
        {
            using var interruption = token.UnsafeRegister(static state => ((PendingRedrawReadinessCheck)state!).Interrupt(), check);
            return await check.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            UnregisterProbe(_beforeRedraw, target.Address, check);
        }

        ActorDrawQuery PollIfActive()
            => _trackingRedraws && !FrameworkUnloadUtility.IsUnloadActive(framework)
                ? poll()
                : ActorDrawQuery.Empty with { TargetChanged = true };
    }

    internal Task<bool> InvokeOnFrameworkWhenNotDrawingAsync(
        ILogger callerLogger,
        GameObjectHandler handler,
        Action<ICharacter, GameObjectHandler.ObjectIdentity> action,
        int timeoutMs,
        CancellationToken token,
        bool accelerateRedraw = false)
    {
        return WaitForReadinessAsync(callerLogger, handler, ActorDrawWaitOptions.TargetOnly(timeoutMs),
            action, token, accelerateRedraw);
    }

    public Task<bool> WaitUntilNotDrawingAsync(
        ILogger callerLogger,
        GameObjectHandler handler,
        ActorDrawWaitOptions options,
        CancellationToken token = default)
    {
        return WaitForReadinessAsync(callerLogger, handler, options, null, token);
    }

    private async Task<bool> WaitForReadinessAsync(ILogger callerLogger, GameObjectHandler handler,
        ActorDrawWaitOptions options, Action<ICharacter, GameObjectHandler.ObjectIdentity>? action,
        CancellationToken token, bool accelerateRedraw = false)
    {
        bool loggedIn = false;
        GameObjectHandler.ObjectIdentity? target = null;
        using var globalDrawBlockWait = options.IncludeGlobalDrawBlock
            ? _globalDrawBlock.BeginWait(options.PollIntervalMs)
            : default;
        var profile = OperationTimingProfile.Current;
        using var drawWaitProfile = profile?.Measure("draw.wait") ?? default;
        bool logDebug = callerLogger.IsEnabled(LogLevel.Debug);

        var maxAttempts = Math.Max(1, options.GlobalBlockRetryLimit + 1);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using CancellationTokenSource waitCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            waitCts.CancelAfter(Math.Max(0, options.TimeoutMs));
            CancellationToken waitToken = waitCts.Token;
            ValueStopwatch elapsed = ValueStopwatch.StartNew();
            ActorDrawQuery lastQuery = ActorDrawQuery.Empty;
            string stage = "actor identity";

            void CheckDeadline()
            {
                if (elapsed.ElapsedMilliseconds >= options.TimeoutMs)
                    waitCts.Cancel();
                waitToken.ThrowIfCancellationRequested();
            }

            ActorDrawQuery? CaptureAndPollOnFrameworkThread()
            {
                CheckDeadline();
                loggedIn = clientState.IsLoggedIn;
                if (!loggedIn)
                    return null;

                var identity = handler.CaptureIdentity();
                target = identity.IsPresent ? identity : null;
                if (options.InitialDelayMs > 0)
                    return null;

                using var timing = profile?.Measure("draw.poll") ?? default;
                return PollOnFrameworkThread();
            }

            void InvokeAction(ICharacter character, GameObjectHandler.ObjectIdentity readyTarget)
            {
                CheckDeadline();
                action!(character, readyTarget);
            }

            Action<ICharacter, GameObjectHandler.ObjectIdentity>? checkedAction = action is null ? null : InvokeAction;
            ActorDrawQuery PollOnFrameworkThread()
            {
                CheckDeadline();
                return QueryOnFrameworkThread(handler, ref target, options.IncludeGlobalDrawBlock,
                    checkedAction, waitToken);
            }

            try
            {
                ActorDrawQuery? firstQuery = null;
                if (attempt == 1)
                {
                    firstQuery = await FrameworkThreadUtility.RunAsync(framework, CaptureAndPollOnFrameworkThread, waitToken)
                        .ConfigureAwait(false);
                    if (!loggedIn)
                        return action is null;

                    if (firstQuery is null or { IsDrawing: true, TargetChanged: false, DrawObjectAddress: 0 })
                    {
                        stage = "draw object link";
                        using (profile?.Measure("draw.link_wait") ?? default)
                        {
                            if (await WaitForDrawObjectLinkAsync(handler, options, waitToken).ConfigureAwait(false))
                                firstQuery = null;
                        }
                    }
                }

                stage = "initial delay";
                await DelayAsync(options.InitialDelayMs, waitToken).ConfigureAwait(false);

                while (true)
                {
                    if (firstQuery is not { } query)
                    {
                        CheckDeadline();
                        stage = "framework poll";
                        using var timing = profile?.Measure("draw.poll") ?? default;
                        query = await FrameworkThreadUtility.RunAsync(framework, PollOnFrameworkThread, waitToken)
                            .ConfigureAwait(false);
                    }
                    firstQuery = null;
                    lastQuery = query;

                    if (accelerateRedraw && query.IsDrawing && !query.TargetChanged && query.Address != nint.Zero
                        && query.DrawCondition != NativeObjectDrawCondition.ObjectZero && target is { } redrawTarget)
                    {
                        accelerateRedraw = false;
                        stage = "scheduled redraw check";
                        var observed = await WaitForPreRedrawReadinessAsync(redrawTarget, PollOnFrameworkThread, waitToken)
                            .ConfigureAwait(false);
                        if (observed is { } scheduled)
                            lastQuery = query = scheduled;
                    }

                    // An admitted action can finish after the deadline. Its caller still needs to observe completion.
                    if (checkedAction is null || query.IsDrawing)
                        CheckDeadline();
                    if (query.TargetChanged || ShouldStopForUnavailableTarget(options, query.Address))
                        return false;

                    if (!query.IsDrawing)
                    {
                        if (logDebug)
                        {
                            long elapsedMs = elapsed.ElapsedMilliseconds;
                            if (elapsedMs >= Math.Min(options.TimeoutMs, 1000))
                                callerLogger.LogDebug("Draw wait completed after {elapsedMs}ms for {handler} (address=0x{address:X})",
                                    elapsedMs, handler, (long)query.Address);
                        }
                        return true;
                    }

                    stage = "poll delay";
                    await DelayAsync(options.PollIntervalMs, waitToken).ConfigureAwait(false);
                }
            }
            catch (AccessViolationException ex)
            {
                callerLogger.LogWarning(ex, "Error accessing {handler}, object does not exist anymore?", handler);
                return false;
            }
            catch (OperationCanceledException)
            {
                if (token.IsCancellationRequested || !waitCts.IsCancellationRequested)
                {
                    if (callerLogger.IsEnabled(LogLevel.Trace))
                        callerLogger.LogTrace("Draw wait canceled for {handler} at {stage}", handler, stage);
                    return false;
                }

                if (logDebug)
                    callerLogger.LogDebug("Draw wait timed out for {handler} after {elapsedMs}ms (stage={stage}, condition={condition}, address=0x{address:X}, globalBlock={globalBlock}, attempt={attempt}/{maxAttempts})",
                        handler, elapsed.ElapsedMilliseconds, stage, lastQuery.DrawCondition, (long)lastQuery.Address,
                        options.IncludeGlobalDrawBlock && IsGlobalDrawBlocked, attempt, maxAttempts);
            }

            if (!options.IncludeGlobalDrawBlock || !IsGlobalDrawBlocked || attempt >= maxAttempts)
                return false;

            try
            {
                await DelayAsync(options.GlobalBlockRetryDelayMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return false;
            }
        }

        return false;
    }

    private ActorDrawQuery QueryOnFrameworkThread(GameObjectHandler handler,
        ref GameObjectHandler.ObjectIdentity? target, bool includeGlobalDrawBlock,
        Action<ICharacter, GameObjectHandler.ObjectIdentity>? action, CancellationToken token, bool requireFresh = false)
    {
        token.ThrowIfCancellationRequested();
        var current = handler.CaptureIdentity();
        if (!current.IsPresent)
            return ActorDrawQuery.Empty with { TargetChanged = target.HasValue };

        target ??= current;
        if (!target.Value.IsSameActor(current) || GetCurrentCharacter(handler, current) is not { } character)
        {
            return ActorDrawQuery.Empty with { TargetChanged = true };
        }

        var globalDrawing = includeGlobalDrawBlock && IsGlobalDrawBlocked;
        if (action is null)
        {
            var state = requireFresh
                ? _runtimeStates.ReadFresh(current)
                : _runtimeStates.ReadForPolling(current, framework.LastUpdateUTC);
            return EvaluateReadiness(target.Value, current, state, globalDrawing, null, token);
        }

        var expected = target.Value;
        return _runtimeStates.WithFreshState(current, state => EvaluateReadiness(expected, current, state, globalDrawing,
            () => action(character, current with { DrawObjectAddress = state.GetValueOrDefault().DrawObjectAddress }), token));
    }

    private static ICharacter? GetCurrentCharacter(GameObjectHandler handler, GameObjectHandler.ObjectIdentity current)
        => handler.GetGameObject() is ICharacter character && character.Address == current.Address
            && character.ObjectIndex == current.ObjectIndex && character.GameObjectId == current.GameObjectId
            && character.EntityId == current.EntityId ? character : null;

    internal static ActorDrawQuery EvaluateReadiness(GameObjectHandler.ObjectIdentity target,
        GameObjectHandler.ObjectIdentity current, ActorObjectService.ObjectRuntimeState? state, bool globalDrawing,
        Action? action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!target.IsPresent || !target.IsSameActor(current))
            return ActorDrawQuery.Empty with { TargetChanged = true };

        if (state is not { } runtimeState)
            return new ActorDrawQuery(current.Address, NativeObjectDrawCondition.ObjectZero, IsDrawing: true);

        if (runtimeState.Address != current.Address || runtimeState.ObjectIndex != current.ObjectIndex)
            return ActorDrawQuery.Empty with { TargetChanged = true };

        var drawing = !runtimeState.IsReady || globalDrawing;
        if (!drawing)
        {
            action?.Invoke();
        }

        return new ActorDrawQuery(
            runtimeState.Address,
            runtimeState.DrawCondition,
            drawing) { DrawObjectAddress = runtimeState.DrawObjectAddress };
    }

    private async Task<bool> WaitForDrawObjectLinkAsync(GameObjectHandler handler, ActorDrawWaitOptions options, CancellationToken token)
    {
        var address = handler.Address;
        if (!options.WaitForDrawObjectLink
            || !drawObjectTracking.HooksActive
            || address == nint.Zero
            || drawObjectTracking.HasDrawObjectLinked(address))
        {
            return false;
        }

        var minLinkTimeout = Math.Min(options.PollIntervalMs, 3000);
        var linkTimeout = Math.Clamp(options.TimeoutMs / 4, minLinkTimeout, 3000);
        await drawObjectTracking.WaitForDrawObjectLinkedAsync(address, linkTimeout, token).ConfigureAwait(false);
        return true;
    }

    private unsafe void UpdateGlobalDrawBlockState()
    {
        var drawingDetected = false;
        if (clientState.IsLoggedIn)
        {
            if (actorObjectService.TryGetLiveLocalPlayer(out var localPlayer))
            {
                var localAddress = (nint)localPlayer;
                if (localAddress != nint.Zero)
                {
                    drawingDetected = IsActorDrawing(localAddress, skipBlockList: true);
                }
            }

            if (!drawingDetected)
            {
                if (actorObjectService.DrawHooksActive)
                {
                    performanceCollector.LogPerformance(this, $"GlobalDrawBlockScan>RenderedPlayers",
                        () => drawingDetected = ScanRenderedPlayers());
                }
                else
                {
                    performanceCollector.LogPerformance(this, $"GlobalDrawBlockScan>TrackedPlayers",
                        () => drawingDetected = ScanTrackedPlayers());
                }
            }
        }

        _globalDrawBlock.SetActive(drawingDetected);
    }

    private bool ScanRenderedPlayers()
    {
        var playerAddresses = actorObjectService.RenderedPlayerAddresses;
        if (playerAddresses.Count == 0)
        {
            return ScanTrackedPlayers();
        }

        for (var i = 0; i < playerAddresses.Count; i++)
        {
            var playerAddress = playerAddresses[i];
            if (playerAddress == nint.Zero)
            {
                continue;
            }

            if (!actorObjectService.TryGetTrackedDescriptor(playerAddress, out var actor))
            {
                continue;
            }

            if (IsActorDrawing(actor))
                return true;
        }

        return false;
    }

    private bool ScanTrackedPlayers()
    {
        var playerDescriptors = actorObjectService.PlayerDescriptors;
        for (var i = 0; i < playerDescriptors.Count; i++)
        {
            if (IsActorDrawing(playerDescriptors[i]))
                return true;
        }

        return false;
    }

    private bool IsActorDrawing(ActorObjectService.ActorDescriptor actor)
    {
        if (actor.ObjectIndex >= GposeIndexUtils.GposeCameraIndex)
        {
            return false;
        }

        return IsActorDrawing(actor.Address, skipBlockList: false);
    }

    private bool IsActorDrawing(nint address, bool skipBlockList)
    {
        if (address == nint.Zero)
        {
            return false;
        }

        if (!actorObjectService.TryGetObjectRuntimeStateOnFrameworkThread(address, out var runtimeState))
        {
            return false;
        }

        if (!skipBlockList && IsBlockedActor(address, runtimeState.ObjectIndex))
            return false;

        return IsGlobalDrawBlockCondition(runtimeState.DrawCondition);
    }

    private bool IsBlockedActor(nint address, ushort objectIndex)
        => blockedCharacterHandler.IsCharacterBlocked(address, objectIndex, out var firstTime, out _)
            && firstTime;

    private static bool IsGlobalDrawBlockCondition(NativeObjectDrawCondition drawCondition)
        => drawCondition is NativeObjectDrawCondition.RenderFlags
            or NativeObjectDrawCondition.ModelInSlotLoaded
            or NativeObjectDrawCondition.ModelFilesInSlotLoaded;

    internal static bool ShouldStopForUnavailableTarget(ActorDrawWaitOptions options, nint address)
        => options.StopWhenTargetUnavailable && address == nint.Zero;

    private static Task DelayAsync(int delayMs, CancellationToken token)
        => delayMs > 0 ? Task.Delay(delayMs, token) : Task.CompletedTask;

    private void OnFrameworkUpdate(IFramework _)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.ActorReadinessUpdate);
        var frame = framework.LastUpdateUTC;
        _runtimeStates.BeginFrame(frame);
        ProbePendingRedraws(frame);
        var scanGlobalDrawBlock = _globalDrawBlock.TryConsumeScan(out var hasGlobalDrawBlockWaiters);
        if (scanGlobalDrawBlock)
        {
            performanceCollector.LogPerformance(this, $"GlobalDrawBlockScan",
                UpdateGlobalDrawBlockState);
        }
        else if (!hasGlobalDrawBlockWaiters)
        {
            _globalDrawBlock.ClearActiveState();
        }
    }

    internal sealed class PendingRedrawReadinessCheck
    {
        private readonly Lock _lock = new();
        private readonly Func<ActorDrawQuery> _poll;
        private readonly CancellationToken _token;
        private readonly ExecutionContext? _context = ExecutionContext.Capture();
        private ActorDrawProbeSchedule _schedule;
        private bool _probing;
        private bool _interrupted;

        public PendingRedrawReadinessCheck(ushort objectIndex, Func<ActorDrawQuery> poll, DateTime frame, long now,
            CancellationToken token)
        {
            ObjectIndex = objectIndex;
            _poll = poll;
            _token = token;
            _schedule = new ActorDrawProbeSchedule(now, ActiveRedrawPollIntervalMs);
            _schedule.StartBurst(frame, now);
        }

        public ushort ObjectIndex { get; }
        public TaskCompletionSource<ActorDrawQuery> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Wake(DateTime frame)
        {
            lock (_lock)
                _schedule.Wake(frame);
        }

        public void WakeFromNative()
            => _schedule.WakeFromNative();

        public bool TryProbe(DateTime frame, long now)
        {
            lock (_lock)
            {
                if (_probing || _interrupted || _token.IsCancellationRequested || Completion.Task.IsCompleted
                    || !_schedule.TryBegin(frame, now))
                    return false;

                _probing = true;
            }

            try
            {
                if (_context is { } context)
                    ExecutionContext.Run(context, static state => ((PendingRedrawReadinessCheck)state!).Poll(), this);
                else
                    Poll();
            }
            catch (OperationCanceledException) when (_token.IsCancellationRequested)
            {
                Completion.TrySetCanceled(_token);
            }
            catch (Exception ex)
            {
                Completion.TrySetException(ex);
            }
            finally
            {
                lock (_lock)
                {
                    _probing = false;
                    if (_interrupted)
                        CompleteInterruption();
                }
            }

            return true;
        }

        public void Interrupt()
        {
            lock (_lock)
            {
                _interrupted = true;
                if (!_probing)
                    CompleteInterruption();
            }
        }

        private void Poll()
        {
            var query = _poll();
            if (query.TargetChanged || !query.IsDrawing)
                Completion.TrySetResult(query);
        }

        private void CompleteInterruption()
        {
            if (_token.IsCancellationRequested)
                Completion.TrySetCanceled(_token);
            else
                Completion.TrySetResult(ActorDrawQuery.Empty with { TargetChanged = true });
        }
    }

    internal readonly record struct ActorDrawQuery(
        nint Address,
        NativeObjectDrawCondition DrawCondition,
        bool IsDrawing)
    {
        public bool TargetChanged { get; init; }
        public nint DrawObjectAddress { get; init; }

        public static ActorDrawQuery Empty => new(nint.Zero, NativeObjectDrawCondition.ObjectZero, IsDrawing: true);
    }

    /// <summary> controls how actor draw waits query and retry draw state </summary>
    public readonly record struct ActorDrawWaitOptions(
        int TimeoutMs,
        int PollIntervalMs,
        int InitialDelayMs,
        bool WaitForDrawObjectLink,
        bool IncludeGlobalDrawBlock,
        bool StopWhenTargetUnavailable,
        int GlobalBlockRetryLimit,
        int GlobalBlockRetryDelayMs)
    {
        public static ActorDrawWaitOptions TargetOnly(int timeoutMs, int pollIntervalMs = DefaultPollIntervalMs)
            => new(timeoutMs, pollIntervalMs, InitialDelayMs: 0, WaitForDrawObjectLink: true, IncludeGlobalDrawBlock: false, StopWhenTargetUnavailable: false, GlobalBlockRetryLimit: 0, DefaultGlobalBlockRetryDelayMs);

        public static ActorDrawWaitOptions AfterMutation(int timeoutMs, int pollIntervalMs = DefaultPollIntervalMs)
            => new(timeoutMs, pollIntervalMs, InitialDelayMs: pollIntervalMs, WaitForDrawObjectLink: true, IncludeGlobalDrawBlock: false, StopWhenTargetUnavailable: true, GlobalBlockRetryLimit: 0, DefaultGlobalBlockRetryDelayMs);

        public static ActorDrawWaitOptions WithGlobalBlockRetry(int timeoutMs, int pollIntervalMs = DefaultPollIntervalMs)
            => new(timeoutMs, pollIntervalMs, InitialDelayMs: pollIntervalMs, WaitForDrawObjectLink: true, IncludeGlobalDrawBlock: true, StopWhenTargetUnavailable: false, GlobalBlockRetryLimit: 2, DefaultGlobalBlockRetryDelayMs);
    }
}
