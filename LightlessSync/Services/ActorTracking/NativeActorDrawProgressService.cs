using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Diagnostics.CodeAnalysis;

namespace LightlessSync.Services.ActorTracking;

[SuppressMessage("Code Smell", "S6640", Justification = "The hook signatures and synchronous CS reads require pointers.")]
internal sealed class NativeActorDrawProgressService(
    IFramework framework,
    IGameInteropProvider interop,
    ISigScanner scanner,
    ActorDrawReadinessService readiness,
    DrawObjectTrackingService drawTracking,
    ILogger<NativeActorDrawProgressService> logger) : IHostedService, IDisposable
{
    private unsafe delegate void StageModels(CharacterBase* draw);
    private unsafe delegate byte ClearVisibility(GameObject* actor, int bitIndex, byte layoutVisibility);

    private Hook<StageModels>? _modelHook;
    private Hook<ClearVisibility>? _visibilityHook;
    private volatile bool _observing;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await FrameworkThreadUtility.PrepareAndRunAsync(framework,
                    token => NativeRedrawHookTargets.Resolve(scanner, token), Install, cancellationToken)
                .ConfigureAwait(false);
            logger.LogDebug("Native redraw signals enabled");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Native redraw signals unavailable. Using scheduled redraw checks");
        }
    }

    private unsafe void Install(NativeRedrawHookTargets addresses)
    {
        try
        {
            _modelHook = interop.HookFromAddress<StageModels>(addresses.ModelStaging, StageModelsDetour);
            _visibilityHook = interop.HookFromAddress<ClearVisibility>(addresses.Visibility, ClearVisibilityDetour);
            _modelHook.Enable();
            _visibilityHook.Enable();
            _observing = true;
        }
        catch
        {
            DisposeHooks();
            throw;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _observing = false;
        return HasLiveHooks
            ? FrameworkThreadUtility.RunDuringShutdownAsync(framework, DisableHooks)
            : Task.CompletedTask;
    }

    public void Dispose()
    {
        _observing = false;
        if (HasLiveHooks)
            FrameworkThreadUtility.RunDuringShutdown(framework, DisposeHooks);
    }

    private bool HasLiveHooks
        => _modelHook is { IsDisposed: false } || _visibilityHook is { IsDisposed: false };

    private void DisableHooks()
    {
        try
        {
            if (_visibilityHook is { IsDisposed: false, IsEnabled: true } visibilityHook)
                visibilityHook.Disable();
        }
        finally
        {
            if (_modelHook is { IsDisposed: false, IsEnabled: true } modelHook)
                modelHook.Disable();
        }
    }

    private void DisposeHooks()
    {
        try
        {
            _visibilityHook?.Dispose();
        }
        finally
        {
            _modelHook?.Dispose();
        }
    }

    private bool CanObserve
        => _observing && readiness.HasPendingRedraws && framework.IsInFrameworkUpdateThread;

    private unsafe void StageModelsDetour(CharacterBase* draw)
    {
        ActorDrawReadinessService.NativeWakeTarget wait = default;
        nint owner = 0;
        ushort index = 0;
        if (draw != null && CanObserve && IsModelStaging(draw)
            && drawTracking.TryGetDrawOwner((nint)draw, out owner, out index))
            wait = readiness.FindNativeWakeTarget(owner, index);

        _modelHook!.OriginalDisposeSafe(draw);
        if (wait.IsPending && _observing
            && NativeGameObjectUtils.TryGetGameObjectByIndex(index, owner, out var actor)
            && (nint)actor->DrawObject == (nint)draw && !IsModelStaging(draw))
            wait.Signal();
    }

    private static unsafe bool IsModelStaging(CharacterBase* draw)
        => (draw->HasModelInSlotLoaded | draw->HasModelFilesInSlotLoaded) != 0;

    private unsafe byte ClearVisibilityDetour(GameObject* actor, int bitIndex, byte layoutVisibility)
    {
        bool observe = bitIndex == NativeGameObjectUtils.NameplateVisibilityBit && actor != null && CanObserve
            && NativeGameObjectUtils.IsLoadingRenderFlags(actor->RenderFlags);
        ushort index = observe ? actor->ObjectIndex : (ushort)0;
        var wait = observe ? readiness.FindNativeWakeTarget((nint)actor, index) : default;
        byte result = _visibilityHook!.OriginalDisposeSafe(actor, bitIndex, layoutVisibility);
        if (wait.IsPending && _observing
            && NativeGameObjectUtils.TryGetGameObjectByIndex(index, (nint)actor, out var current)
            && !NativeGameObjectUtils.IsLoadingRenderFlags(current->RenderFlags))
            wait.Signal();
        return result;
    }
}
