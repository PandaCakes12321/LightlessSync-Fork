using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;

namespace LightlessSync.PlayerData.Pairs;

internal readonly record struct PairOwnedObjectParentState(
    bool CanObserveTarget,
    nint PlayerAddress,
    uint PlayerEntityId,
    bool CanApplyNow)
{
    public bool AdmitsOwnedObjectApply => CanObserveTarget && CanApplyNow;

    public bool CanResolveOwnedObject =>
        CanObserveTarget && ActorEntityIdUtils.IsValid(PlayerEntityId);

    public bool MatchesOwnerEntity(uint ownerEntityId)
    {
        return ActorEntityIdUtils.IsValid(PlayerEntityId) && ownerEntityId == PlayerEntityId;
    }

    public bool InvalidatesBindingFrom(PairOwnedObjectParentState previous)
    {
        return !CanObserveTarget ||
               (previous.PlayerAddress != nint.Zero &&
                (previous.PlayerAddress != PlayerAddress || previous.PlayerEntityId != PlayerEntityId));
    }
}

/// <summary>
/// Stores desired data for one owned-object kind and applies it to the object
/// currently rendered for that slot. Cleanup and apply run one at a time.
/// </summary>
internal sealed class PairOwnedObjectHandler(
    ILogger logger,
    LightlessMediator mediator,
    ObjectKind objectKind,
    CharacterSyncAlgebra characterSyncAlgebra,
    string pairIdentity,
    ActorObjectService actorObjectService,
    DalamudUtilService dalamudUtil,
    IpcManager ipcManager,
    PairCleanupQuiescenceGate cleanupQuiescenceGate,
    PairHandlerRealizationLease handlerLease,
    PairPenumbraSession penumbraSession,
    PairIntegrationApplyRunner applyRunner,
    PairIntegrationCleanupRunner cleanupRunner,
    CancellationToken lifetimeToken,
    Func<nint, CancellationToken, ValueTask<(bool Retry, ActorObjectService.ActorDescriptor? Descriptor)>>? resolveBinding =
        null,
    Func<nint, bool>? isPetOwnerSupported = null) : DisposableMediatorSubscriberBase(logger, mediator), IPairTargetEffectAdmission
{
    private const int OwnedObjectReadyTimeoutMs = 60000;
    private static readonly TimeSpan OwnedObjectApplyPollInterval = TimeSpan.FromMilliseconds(100);

    private sealed class Binding(
        uint ownerEntityId,
        string? targetDisplayName,
        ActorLifetimeHandle? trackerLifetime,
        PairTarget target)
    {
        public readonly uint OwnerEntityId = ownerEntityId;
        public string? TargetDisplayName = targetDisplayName;
        public readonly ActorLifetimeHandle? TrackerLifetime = trackerLifetime;
        public readonly PairTarget Target = target;
        public nint Address => Target.Address;
        public int ObjectIndex => Target.ObjectIndex;
    }

    /// <summary>
    /// Requests one lookup of the current owned-object slot. When
    /// <see cref="RedrawIfResolved"/> is true, only the object found by this lookup
    /// or a newer slot event is redrawn. If neither finds an object, a later summon
    /// is not redrawn.
    /// </summary>
    private sealed record BindingResolutionRequest(nint PlayerAddress, bool RedrawIfResolved);

    private readonly PairIntegrationEffectReceipts _effectReceipts = new();
    private readonly PairOwnedObjectReconcileState _reconcileState = new(objectKind,
        characterSyncAlgebra.OwnedObjectBindings, characterSyncAlgebra.OwnedObjectTypeMask);

    private readonly Func<nint, CancellationToken, ValueTask<(bool Retry, ActorObjectService.ActorDescriptor? Descriptor)>>
        _resolveBinding = resolveBinding ??
                          ((address, token) =>
                              ResolveBindingAsync(objectKind, dalamudUtil, actorObjectService, address, token));

    private readonly Func<nint, bool> _isPetOwnerSupported =
        isPetOwnerSupported ?? (address => dalamudUtil.IsPetOwnerSupported(address));

    private readonly CancellationTokenSource _transitionLifetimeSource =
        CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);

    private readonly SemaphoreSlim _transitionWake = new(0, 1);

    private readonly Lock _stateGate = new();
    private PairOwnedObjectParentState _parentState;
    private Binding? _requestedBinding;
    private Binding? _currentBinding;
    private BindingResolutionRequest? _requestedResolution;
    private bool _disposed;
    private bool _transitionRunning;
    private long _nextTargetIncarnation;
    private Task _transitionTask = Task.CompletedTask;
    private Task? _retirementTask;

    public void ApplyDesiredPatch(CharacterSyncPatch patch, bool forceReplay = false)
    {
        var changed = _reconcileState.ApplyDesiredPatch(patch);
        if (forceReplay)
        {
            RequestBootstrap();
        }
        else if (changed != PairChangeType.None)
        {
            if (CurrentBinding is null)
            {
                QueueResolveCurrentBinding();
            }
            else
            {
                RequestReconcile();
            }
        }
    }

    public void UpdateParentState(PairOwnedObjectParentState state)
    {
        var reopened = false;
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            var previous = _parentState;
            _parentState = state;
            reopened = !previous.CanObserveTarget && state.CanObserveTarget;
            if (state.InvalidatesBindingFrom(previous))
            {
                bool hadWork = _currentBinding is not null || _requestedBinding is not null || _requestedResolution is not null;
                _requestedResolution = null;
                SetRequestedBindingUnsafe(null);
                if (hadWork)
                    SignalTransitionUnsafe();
            }
            else if (!previous.AdmitsOwnedObjectApply && state.AdmitsOwnedObjectApply)
            {
                SignalTransitionUnsafe();
            }
        }

        if (reopened)
        {
            RequestBootstrap();
        }
    }

    public bool MatchesRenderedAddress(nint address)
    {
        return CurrentBinding is { } current && current.Address == address;
    }

    public void RequestPluginReady(PairChangeType types)
    {
        if (!_reconcileState.SelectKnown(types))
        {
            return;
        }

        // A plugin-ready event must both replay the selected field and retry
        // cleanup or apply work that was waiting for that plugin.
        RequestReconcile();
        QueueResolveCurrentBinding();
    }

    public void RequestBootstrap()
    {
        SelectKnownForBinding();
        QueueResolveCurrentBinding();
    }

    /// <summary> queues a redraw owned by this handler without delaying player completion </summary>
    public void RequestRedrawIfRendered(Guid applicationId)
    {
        if (!ParentState.CanResolveOwnedObject)
        {
            return;
        }

        Logger.LogTrace(
            "[{applicationId}] Queuing owned Penumbra redraw lookup for {objectKind} on {handler}",
            applicationId, objectKind, pairIdentity);
        QueueResolveCurrentBinding(redrawIfResolved: true);
    }

    public void HandleSlotChanged(OwnedObjectSlotChangedMessage message)
    {
        if (message.OwnedKind != objectKind)
        {
            return;
        }

        if (CanBindObservation(message))
        {
            if (RequestBinding(message.CurrentAddress, message.CurrentObjectIndex, message.CurrentOwnerEntityId,
                    ResolveTargetDisplayName(message.CurrentAddress, message.CurrentObjectIndex,
                        message.CurrentOwnerEntityId, message.CurrentLifetime), message.CurrentLifetime))
            {
                SelectKnownForBinding();
            }

            return;
        }

        if (ShouldRetirePreviousBinding(message))
        {
            RequestBinding();
        }
    }

    public void Reset()
    {
        RequestBinding();
    }

    public void InvalidateRemoteBaseline()
    {
        _reconcileState.ClearDesired();
    }

    private void SelectKnownForBinding()
    {
        _reconcileState.SelectKnown();
    }

    private void QueueResolveCurrentBinding(bool redrawIfResolved = false)
    {
        lock (_stateGate)
        {
            // Do not discard a pending post-Penumbra-apply redraw when another
            // binding lookup is requested.
            redrawIfResolved |= _requestedResolution?.RedrawIfResolved == true;
            _requestedResolution = null;
            if (_disposed)
            {
                return;
            }

            var parent = _parentState;
            if (parent.CanResolveOwnedObject)
            {
                _requestedResolution = new BindingResolutionRequest(parent.PlayerAddress, redrawIfResolved);
                SignalTransitionUnsafe();
            }
        }
    }

    private async Task<bool> ResolveCurrentBindingAsync(BindingResolutionRequest request)
    {
        var cancellationToken = _transitionLifetimeSource.Token;
        try
        {
            var resolved = await _resolveBinding(request.PlayerAddress, cancellationToken).ConfigureAwait(false);
            return !resolved.Retry && CommitResolvedBinding(request, resolved.Descriptor);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return true;
        }
        catch (Exception exception)
        {
            Logger.LogDebug(exception, "Owned object resolution failed for {objectKind} on {handler}", objectKind,
                pairIdentity);
            return false;
        }
    }

    private static async ValueTask<(bool Retry, ActorObjectService.ActorDescriptor? Descriptor)> ResolveBindingAsync(
        ObjectKind objectKind, DalamudUtilService dalamudUtil, ActorObjectService actorObjectService, nint playerAddress,
        CancellationToken cancellationToken)
    {
        var resolvedAddress = await dalamudUtil.RunOnFrameworkAsync(() => objectKind switch
            {
                ObjectKind.Companion => dalamudUtil.GetCompanionPtr(playerAddress),
                ObjectKind.FashionAccessory => dalamudUtil.GetFashionAccessoryPtr(playerAddress),
                ObjectKind.MinionOrMount => dalamudUtil.GetMinionOrMountPtr(playerAddress),
                ObjectKind.Pet => dalamudUtil.GetPetPtr(playerAddress),
                _ => nint.Zero
            }, cancellationToken)
            .ConfigureAwait(false);
        if (resolvedAddress == nint.Zero)
        {
            return (false, null);
        }

        var resolved = await actorObjectService.TryResolveDescriptorByAddressAsync(resolvedAddress, cancellationToken)
            .ConfigureAwait(false);
        return resolved.Success ? (false, resolved.Descriptor) : (true, null);
    }

    private bool CommitResolvedBinding(BindingResolutionRequest request, ActorObjectService.ActorDescriptor? descriptor)
    {
        if (!cleanupQuiescenceGate.TryEnter(out var admission))
        {
            return false;
        }

        using (admission)
        {
            lock (_stateGate)
            {
                if (!ReferenceEquals(_requestedResolution, request))
                {
                    return true;
                }

                if (descriptor is not { } target || !CanBindResolvedDescriptor(target))
                {
                    SetRequestedBindingUnsafe(null);
                    _requestedResolution = null;
                    return true;
                }

                var existing = _requestedBinding;
                if (existing is not null &&
                    IsSamePhysicalTarget(existing, target.Address, target.ObjectIndex, target.OwnerEntityId,
                        target.Lifetime))
                {
                    if (!string.IsNullOrWhiteSpace(target.Name))
                    {
                        existing.TargetDisplayName = target.Name;
                    }
                }
                else
                {
                    SetRequestedBindingUnsafe(CreateBindingUnsafe(target.Address, target.ObjectIndex, target.OwnerEntityId,
                        target.Name, target.Lifetime));
                }

                if (request.RedrawIfResolved)
                {
                    _reconcileState.RequestHardRedraw();
                }

                _requestedResolution = null;
                return true;
            }
        }
    }

    private bool RequestBinding(nint address = default, ushort objectIndex = default, uint ownerEntityId = default,
        string? displayName = null, ActorLifetimeHandle? trackerLifetime = null)
    {
        lock (_stateGate)
        {
            if (_disposed)
            {
                return false;
            }

            // A slot event replaces a pending lookup. If a post-apply redraw was
            // requested, redraw the new nonzero target; an empty slot cancels it.
            var redrawIfResolved = address != nint.Zero && _requestedResolution?.RedrawIfResolved == true;
            _requestedResolution = null;
            if (address != nint.Zero &&
                _requestedBinding is { } existing &&
                IsSamePhysicalTarget(existing, address, objectIndex, ownerEntityId, trackerLifetime))
            {
                if (!string.IsNullOrWhiteSpace(displayName))
                {
                    existing.TargetDisplayName = displayName;
                }

                if (redrawIfResolved)
                {
                    _reconcileState.RequestHardRedraw();
                    SignalTransitionUnsafe();
                }

                return false;
            }

            SetRequestedBindingUnsafe(address == nint.Zero
                ? null
                : CreateBindingUnsafe(address, objectIndex, ownerEntityId, displayName, trackerLifetime));
            if (redrawIfResolved)
            {
                _reconcileState.RequestHardRedraw();
            }

            SignalTransitionUnsafe();
            return true;
        }
    }

    private void SetRequestedBindingUnsafe(Binding? binding)
    {
        if (!ReferenceEquals(_requestedBinding, binding))
        {
            _reconcileState.ClearHardRedraw();
            _requestedBinding = binding;
        }
    }

    private Binding? CurrentBinding
    {
        get
        {
            lock (_stateGate)
            {
                return _currentBinding;
            }
        }
    }

    internal Task WhenTransitionsIdleAsync()
    {
        lock (_stateGate)
        {
            return _transitionTask;
        }
    }

    private void RequestReconcile()
    {
        lock (_stateGate)
        {
            if (!_disposed)
            {
                SignalTransitionUnsafe();
            }
        }
    }

    private void SignalTransitionUnsafe()
    {
        if (!_transitionRunning)
        {
            _transitionRunning = true;
            _transitionTask = Task.Run(RunTargetTransitionsAsync);
            return;
        }

        if (_transitionWake.CurrentCount == 0)
        {
            _transitionWake.Release();
        }
    }

    private async Task RunTargetTransitionsAsync()
    {
        var cancellationToken = _transitionLifetimeSource.Token;
        var reachedIdle = false;
        try
        {
            while (_transitionWake.Wait(0)) { }

            await ProcessTargetTransitionsAsync(cancellationToken).ConfigureAwait(false);
            reachedIdle = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            if (!reachedIdle)
            {
                lock (_stateGate)
                {
                    _transitionRunning = false;
                }
            }
        }
    }

    private async Task ProcessTargetTransitionsAsync(CancellationToken cancellationToken)
    {
        var retryImmediately = true;

        async Task WaitForRetryAsync()
        {
            if (retryImmediately)
            {
                retryImmediately = false;
                return;
            }

            await WaitForTransitionRetryAsync(cancellationToken).ConfigureAwait(false);
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Binding? current;
            Binding? desired;
            lock (_stateGate)
            {
                current = _currentBinding;
                desired = _requestedBinding;
            }

            if (current is not null && !ReferenceEquals(current, desired))
            {
                _effectReceipts.AbandonAddressScopedTarget(current.Target.Lease);
                if (!await RunTransitionStepAsync(
                            token => CleanupBindingAsync(current, $"owned {objectKind} target replacement", token),
                            cancellationToken)
                        .ConfigureAwait(false))
                {
                    await WaitForRetryAsync().ConfigureAwait(false);
                    continue;
                }

                // Cleanup for this object finished. Clear the binding even if
                // cancellation arrived just after the final synchronous restore.
                lock (_stateGate)
                {
                    _currentBinding = null;
                }

                continue;
            }

            BindingResolutionRequest? resolution;
            lock (_stateGate)
            {
                resolution = _requestedResolution;
            }

            if (resolution is { } request)
            {
                if (!await ResolveCurrentBindingAsync(request).ConfigureAwait(false))
                {
                    lock (_stateGate)
                    {
                        if (!ReferenceEquals(_requestedResolution, request))
                        {
                            continue;
                        }
                    }

                    await WaitForRetryAsync().ConfigureAwait(false);
                }

                continue;
            }

            if (current is null && desired is not null)
            {
                if (!cleanupQuiescenceGate.TryEnter(out var admission))
                {
                    await WaitForRetryAsync().ConfigureAwait(false);
                    continue;
                }

                using (admission)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    lock (_stateGate)
                    {
                        if (!CanPublishBindingUnsafe(desired))
                        {
                            continue;
                        }

                        _currentBinding = desired;
                    }

                    _reconcileState.SelectKnown();
                }

                continue;
            }

            if (current is not null && _reconcileState.HasPendingWork)
            {
                if (!await RunTransitionStepAsync(token => ReconcileBindingAsync(current, token), cancellationToken)
                        .ConfigureAwait(false))
                {
                    await WaitForRetryAsync().ConfigureAwait(false);
                }

                continue;
            }

            lock (_stateGate)
            {
                if (!_disposed && HasPendingTransitionWorkUnsafe())
                {
                    continue;
                }

                _transitionRunning = false;
                return;
            }
        }
    }

    private async ValueTask<bool> RunTransitionStepAsync(Func<CancellationToken, ValueTask<bool>> operation,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!cleanupQuiescenceGate.TryEnter(out var admission))
            {
                return false;
            }

            using (admission)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return await operation(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception,
                "Owned target transition failed unexpectedly for {objectKind} on {handler}; the exact work remains pending",
                objectKind, pairIdentity);
            return false;
        }
    }

    private async Task WaitForTransitionRetryAsync(CancellationToken cancellationToken)
    {
        _ = await _transitionWake.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        while (_transitionWake.Wait(0)) { }
    }

    private bool ShouldRetirePreviousBinding(OwnedObjectSlotChangedMessage message)
    {
        if (message.PreviousAddress == nint.Zero)
        {
            return false;
        }

        lock (_stateGate)
        {
            return Matches(_requestedBinding) || Matches(_currentBinding);
        }

        bool Matches(Binding? binding)
        {
            return binding is not null &&
                   IsSamePhysicalTarget(binding, message.PreviousAddress, message.PreviousObjectIndex,
                       message.PreviousOwnerEntityId, message.PreviousLifetime);
        }
    }

    internal async Task<bool> CleanupCurrentBindingAsync(string reason, CancellationToken cancellationToken)
    {
        Binding? binding;
        lock (_stateGate)
        {
            _requestedResolution = null;
            SetRequestedBindingUnsafe(null);
            binding = _currentBinding;
        }

        if (binding is null)
        {
            return true;
        }

        var completed = await CleanupBindingAsync(binding, reason, cancellationToken).ConfigureAwait(false);
        if (!completed)
        {
            return false;
        }

        lock (_stateGate)
        {
            if (ReferenceEquals(_currentBinding, binding))
            {
                _currentBinding = null;
            }

            if (_transitionRunning && _transitionWake.CurrentCount == 0)
            {
                _transitionWake.Release();
            }
        }

        return true;
    }

    internal Task RetireAsync(string reason, bool restoreExternalState, CancellationToken cancellationToken)
    {
        lock (_stateGate)
        {
            if (_retirementTask is not null)
            {
                return _retirementTask;
            }

            _disposed = true;
            _requestedResolution = null;
            SetRequestedBindingUnsafe(null);
            return _retirementTask = Task.Run(() => RetireCoreAsync(reason, restoreExternalState, cancellationToken));
        }
    }

    private async Task RetireCoreAsync(string reason, bool restoreExternalState, CancellationToken cancellationToken)
    {
        try
        {
            await ShutdownSequence.RunAsync(
                () => ShutdownSequence.CancelAndDrainAsync(_transitionLifetimeSource, _transitionTask),
                async () =>
                {
                    if (restoreExternalState)
                    {
                        var binding = CurrentBinding;
                        if (binding is not null)
                        {
                            _ = await CleanupBindingAsync(binding, reason, cancellationToken, true).ConfigureAwait(false);
                        }
                    }
                }).ConfigureAwait(false);
        }
        finally
        {
            lock (_stateGate)
            {
                _currentBinding = null;
                SetRequestedBindingUnsafe(null);
            }

            _effectReceipts.Clear();
            _transitionLifetimeSource.Dispose();
            _transitionWake.Dispose();
        }
    }

    private async ValueTask<bool> CleanupBindingAsync(Binding binding, string reason, CancellationToken cancellationToken,
        bool retryUntilCanceled = false)
    {
        var cleanupTarget = binding.Target;
        var context = new PairCleanupContext(Guid.NewGuid(), reason, PairCleanupMode.RevertAndRetainStructuralSources,
            cleanupTarget, this, _effectReceipts, PairCleanupScope.Target, penumbraSession);
        var run = cleanupRunner.CreateRun(context);
        var report = retryUntilCanceled
            ? await cleanupRunner.RunUntilCompleteAsync(run, cancellationToken).ConfigureAwait(false)
            : await cleanupRunner.RunWithRetriesAsync(run, cancellationToken).ConfigureAwait(false);
        return !report.RequiresRetry;
    }

    private async ValueTask<bool> ReconcileBindingAsync(Binding binding, CancellationToken cancellationToken)
    {
        if (!IsStillRequested(binding))
        {
            return true;
        }

        if (!await WaitUntilReadyAsync(binding, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        if (!IsStillRequested(binding))
        {
            return true;
        }

        var work = _reconcileState.Capture();
        if (!work.HasWork)
            return true;

        PairIntegrationApplyReport? report;
        bool softReapplySucceeded;
        bool hardRedrawSucceeded;
        if (work.SelectedTypes != PairChangeType.None)
        {
            var context = CreateApplyContext(binding, work, cancellationToken);
            (report, softReapplySucceeded, hardRedrawSucceeded) = await dalamudUtil
                .RunOnFrameworkAsync(() => ExecuteFrameworkApply(context, work.HardRedrawRequested), cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            hardRedrawSucceeded = await dalamudUtil
                .RunOnFrameworkAsync(() => ExecuteHardRedrawOnFrameworkThread(binding, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            report = null;
            softReapplySucceeded = true;
        }

        var settledTypes = report?.GetSettledTypes(softReapplySucceeded, hardRedrawSucceeded) ?? PairChangeType.None;

        _reconcileState.Complete(work, settledTypes, hardRedrawSucceeded);

        var pending = work.SelectedTypes & ~settledTypes;
        var completed = pending == PairChangeType.None && softReapplySucceeded && hardRedrawSucceeded;
        if (!completed && Logger.IsEnabled(LogLevel.Debug))
        {
            var blocked = report?.Steps.FirstOrDefault(static step => !step.Result.AllowsCharacterCommit);
            Logger.LogDebug("Owned {objectKind} apply remains pending for {pair} (changes={changes}, softReapply={softReapply}, hardRedraw={hardRedraw}, reason={reason})",
                objectKind, pairIdentity, pending, softReapplySucceeded, hardRedrawSucceeded, blocked?.Result.Reason);
        }

        return completed;
    }

    private PairApplyTargetContext CreateApplyContext(Binding binding, PairOwnedObjectReconcileWork work,
        CancellationToken cancellationToken)
    {
        var targetDisplayName = string.IsNullOrWhiteSpace(binding.TargetDisplayName)
            ? ResolveTargetDisplayName(binding)
            : binding.TargetDisplayName;

        return new PairApplyTargetContext(Guid.NewGuid(), work.Desired, work.SelectedTypes, binding.Target,
            cancellationToken, this, _effectReceipts, targetDisplayName, penumbraSession);
    }

    private ( PairIntegrationApplyReport Report, bool SoftReapplySucceeded, bool HardRedrawSucceeded ) ExecuteFrameworkApply(
        PairApplyTargetContext context, bool hardRedrawRequested)
    {
        dalamudUtil.EnsureIsOnFramework();
        var report = applyRunner.ExecuteAllOnFrameworkThread(context);
        var wantsSoftReapply = report.Steps.Any(static step =>
            step.Result.RedrawIntent == IntegrationRedrawIntent.SoftReapply);
        var wantsHardRedraw = hardRedrawRequested ||
                              report.Steps.Any(static step =>
                                  step.Result.RedrawIntent == IntegrationRedrawIntent.HardRedraw);

        var softReapplySucceeded = ExecuteRequestedTargetAction(context, wantsSoftReapply,
            _ => ipcManager.Glamourer.TryReapplyByObjectIndexOnFrameworkThread(Logger, context.Target.ObjectIndex,
                context.ApplicationId));
        var hardRedrawSucceeded = ExecuteRequestedTargetAction(context, wantsHardRedraw, TryRequestImmediatePenumbraRedraw);

        return (report, softReapplySucceeded, hardRedrawSucceeded);
    }

    private static bool ExecuteRequestedTargetAction(PairApplyTargetContext context, bool requested,
        Func<PairTarget, bool> action)
    {
        return !requested || (context.ExecuteOnValidatedTarget(action, out var succeeded) && succeeded);
    }

    private bool ExecuteHardRedrawOnFrameworkThread(Binding binding, CancellationToken cancellationToken)
    {
        return ExecuteApplyTargetOnFrameworkThread(binding.Target, TryRequestImmediatePenumbraRedraw, cancellationToken,
                   out var succeeded) &&
               succeeded;
    }

    private bool TryRequestImmediatePenumbraRedraw(PairTarget target)
        => ipcManager.Penumbra.TryRequestImmediateRedraw(target.ObjectIndex, RedrawType.Redraw);

    private async Task<bool> WaitUntilReadyAsync(Binding binding, CancellationToken cancellationToken)
    {
        var timeoutAt = Environment.TickCount64 + OwnedObjectReadyTimeoutMs;
        var lastDrawCondition = NativeObjectDrawCondition.ObjectZero;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsStillRequested(binding))
            {
                return true;
            }

            if (!ParentState.AdmitsOwnedObjectApply)
            {
                Logger.LogTrace("Owned {objectKind} apply is waiting on {handler} to admit applies", objectKind, pairIdentity);
                return false;
            }

            if (dalamudUtil.ShouldBlockPairApplyDuringLoadScreen)
            {
                timeoutAt = Environment.TickCount64 + OwnedObjectReadyTimeoutMs;
                await Task.Delay(OwnedObjectApplyPollInterval, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var runtime = await actorObjectService.TryGetObjectRuntimeStateAsync(binding.Address, cancellationToken)
                .ConfigureAwait(false);
            if (RuntimeStateMatches(binding, runtime))
            {
                lastDrawCondition = runtime.State.DrawCondition;
                if (runtime.State.IsReady)
                {
                    return true;
                }
            }

            if (Environment.TickCount64 >= timeoutAt)
            {
                Logger.LogDebug(
                    "Owned object apply timed out waiting for {objectKind} on {handler}; drawCondition={drawCondition}",
                    objectKind, pairIdentity, lastDrawCondition);
                return false;
            }

            await Task.Delay(OwnedObjectApplyPollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private bool ExecuteApplyTargetOnFrameworkThread(PairTarget target, Func<PairTarget, bool> action,
        CancellationToken cancellationToken, out bool actionSucceeded)
    {
        actionSucceeded = false;
        cancellationToken.ThrowIfCancellationRequested();
        dalamudUtil.EnsureIsOnFramework();
        var binding = GetAdmittedApplyBinding(target);
        if (binding is null || !CanApplyToLiveBinding(binding))
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        actionSucceeded = action(target);
        return true;
    }

    private Task<bool> RunCleanupTargetAsync(PairTarget target, Action<PairTarget>? action,
        CancellationToken cancellationToken)
    {
        // Check cancellation in the framework callback before validating the target.
        // Once validated, finish the synchronous effect and receipt update together.
        return dalamudUtil.RunOnFrameworkAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ValidateCleanupTargetOnFrameworkThread(target))
            {
                return false;
            }

            action?.Invoke(target);
            return true;
        }, cancellationToken);
    }

    private bool ValidateCleanupTargetOnFrameworkThread(PairTarget target)
    {
        dalamudUtil.EnsureIsOnFramework();
        var current = CurrentBinding;
        return current is not null &&
               MatchesTargetIncarnation(current, target) &&
               ValidateLiveDescriptor(current, ParentState);
    }

    bool IPairTargetEffectAdmission.IsHandlerLifetimeCurrent(PairHandlerRealizationLease candidateLease)
    {
        lock (_stateGate)
        {
            return !_disposed && candidateLease == handlerLease;
        }
    }

    bool IPairTargetEffectAdmission.ExecuteApplyTargetOnFrameworkThread(PairTarget target, Func<PairTarget, bool> action,
        CancellationToken cancellationToken, out bool actionSucceeded)
    {
        return ExecuteApplyTargetOnFrameworkThread(target, action, cancellationToken, out actionSucceeded);
    }

    ValueTask<bool> IPairTargetEffectAdmission.ExecuteCleanupTargetAsync(PairTarget target, Action<PairTarget>? action,
        CancellationToken cancellationToken)
    {
        return new ValueTask<bool>(RunCleanupTargetAsync(target, action, cancellationToken));
    }

    ValueTask<PairCleanupStepResult> IPairTargetEffectAdmission.RunCleanupRedrawBarrierAsync(PairCleanupContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(PairCleanupStepResult.Completed());
    }

    private bool CanApplyToLiveBinding(Binding binding)
    {
        var parent = ParentState;
        return parent.AdmitsOwnedObjectApply && ValidateLiveDescriptor(binding, parent);
    }

    private bool ValidateLiveDescriptor(Binding binding, PairOwnedObjectParentState parent)
    {
        var playerAddress = parent.PlayerAddress;
        return playerAddress != nint.Zero &&
               parent.MatchesOwnerEntity(binding.OwnerEntityId) &&
               dalamudUtil.TryGetHashedCIDFromAddress(playerAddress, out var currentIdentity) &&
               string.Equals(currentIdentity, pairIdentity, StringComparison.OrdinalIgnoreCase) &&
               (objectKind != ObjectKind.Pet || _isPetOwnerSupported(playerAddress)) &&
               actorObjectService.TryResolveDescriptorByAddressOnFrameworkThread(binding.Address, out var descriptor) &&
               DescriptorMatches(descriptor, binding);
    }

    private bool IsStillRequested(Binding binding)
    {
        lock (_stateGate)
        {
            return ReferenceEquals(_requestedBinding, binding) && _requestedResolution is null;
        }
    }

    private bool IsCurrentPairOwner(PairOwnedObjectParentState parent, uint ownerEntityId, string? ownerIdent)
    {
        return parent.MatchesOwnerEntity(ownerEntityId) &&
               (string.IsNullOrWhiteSpace(ownerIdent) ||
                string.Equals(ownerIdent, pairIdentity, StringComparison.OrdinalIgnoreCase));
    }

    private bool CanBindObservation(OwnedObjectSlotChangedMessage message)
    {
        var parent = ParentState;
        return IsValidObservation(message.CurrentAddress, message.CurrentObjectIndex, message.CurrentOwnerEntityId) &&
               parent.CanObserveTarget &&
               IsCurrentPairOwner(parent, message.CurrentOwnerEntityId, message.CurrentOwnerIdent) &&
               (objectKind != ObjectKind.Pet || _isPetOwnerSupported(parent.PlayerAddress));
    }

    private bool CanBindResolvedDescriptor(ActorObjectService.ActorDescriptor descriptor)
    {
        var parent = ParentState;
        return IsValidObservation(descriptor.Address, descriptor.ObjectIndex, descriptor.OwnerEntityId) &&
               parent.CanObserveTarget &&
               descriptor.OwnedKind == objectKind &&
               IsCurrentPairOwner(parent, descriptor.OwnerEntityId, null);
    }

    private string? ResolveTargetDisplayName(Binding binding)
    {
        return ResolveTargetDisplayName(binding.Address, binding.ObjectIndex, binding.OwnerEntityId,
            binding.TrackerLifetime);
    }

    private string? ResolveTargetDisplayName(nint address, int objectIndex, uint ownerEntityId,
        ActorLifetimeHandle? trackerLifetime)
    {
        if (actorObjectService is null ||
            !actorObjectService.TryGetTrackedDescriptor(address, out var descriptor) ||
            !DescriptorMatches(descriptor, address, objectIndex, ownerEntityId, trackerLifetime))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(descriptor.Name) ? null : descriptor.Name;
    }

    private bool DescriptorMatches(ActorObjectService.ActorDescriptor descriptor, Binding binding)
    {
        return DescriptorMatches(descriptor, binding.Address, binding.ObjectIndex, binding.OwnerEntityId,
            binding.TrackerLifetime);
    }

    private bool DescriptorMatches(ActorObjectService.ActorDescriptor descriptor, nint address, int objectIndex,
        uint ownerEntityId, ActorLifetimeHandle? trackerLifetime = null)
    {
        return descriptor.Address == address &&
               descriptor.ObjectIndex == objectIndex &&
               descriptor.OwnedKind == objectKind &&
               descriptor.OwnerEntityId == ownerEntityId &&
               SameTrackerLifetime(trackerLifetime, descriptor.Lifetime);
    }

    private static bool IsValidObservation(nint address, ushort objectIndex, uint ownerEntityId)
    {
        return address != nint.Zero && objectIndex != 0 && ActorEntityIdUtils.IsValid(ownerEntityId);
    }

    private Binding CreateBindingUnsafe(nint address, ushort objectIndex, uint ownerEntityId, string? displayName,
        ActorLifetimeHandle? trackerLifetime)
    {
        return new Binding(ownerEntityId, displayName, trackerLifetime,
            new PairTarget(objectKind, address, objectIndex, pairIdentity,
                new PairTargetIncarnationLease(handlerLease.SessionId, objectKind, ++_nextTargetIncarnation)));
    }

    private PairOwnedObjectParentState ParentState
    {
        get
        {
            lock (_stateGate)
            {
                return _parentState;
            }
        }
    }

    private Binding? GetAdmittedApplyBinding(PairTarget target)
    {
        lock (_stateGate)
        {
            var binding = _currentBinding;
            return binding is not null && ReferenceEquals(_requestedBinding, binding) && binding.Target == target
                ? binding
                : null;
        }
    }

    private bool CanPublishBindingUnsafe(Binding binding)
    {
        return !_disposed && ReferenceEquals(_requestedBinding, binding);
    }

    private bool HasPendingTransitionWorkUnsafe()
    {
        return !ReferenceEquals(_currentBinding, _requestedBinding) ||
               _requestedResolution is not null ||
               (_currentBinding is not null && _reconcileState.HasPendingWork);
    }

    private static bool RuntimeStateMatches(Binding binding,
        (bool Success, ActorObjectService.ObjectRuntimeState State) runtime)
    {
        return runtime.Success &&
               runtime.State.Address == binding.Address &&
               runtime.State.ObjectIndex == binding.ObjectIndex;
    }

    private static bool MatchesTargetIncarnation(Binding binding, PairTarget target)
    {
        return binding.Target.Lease == target.Lease &&
               target.Address == binding.Address &&
               target.ObjectIndex == binding.ObjectIndex;
    }

    private static bool IsSamePhysicalTarget(Binding binding, nint address, ushort objectIndex, uint ownerEntityId,
        ActorLifetimeHandle? trackerLifetime)
    {
        return binding.Address == address &&
               binding.ObjectIndex == objectIndex &&
               binding.OwnerEntityId == ownerEntityId &&
               SameTrackerLifetime(binding.TrackerLifetime, trackerLifetime);
    }

    private static bool SameTrackerLifetime(ActorLifetimeHandle? left, ActorLifetimeHandle? right)
    {
        return (left is null && right is null) || ReferenceEquals(left, right);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _ = RetireAsync($"owned {objectKind} handler disposal", false, CancellationToken.None);
        }

        base.Dispose(disposing);
    }
}
