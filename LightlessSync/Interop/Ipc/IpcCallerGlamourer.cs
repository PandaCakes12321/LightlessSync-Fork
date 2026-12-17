using Dalamud.Plugin;
using Glamourer.Api.Enums;
using Glamourer.Api.IpcSubscribers;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Notifications;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public sealed class IpcCallerGlamourer : IpcServiceBase, IGlamourerCharacterIpc
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly RedrawManager _redrawManager;

    private readonly ApiVersion _glamourerApiVersions;
    private readonly ApplyState _glamourerApplyAll;
    private readonly GetStateBase64 _glamourerGetAllCustomization;
    private readonly ReapplyState _glamourerReapply;
    private readonly RevertState _glamourerRevert;
    private readonly RevertStateName _glamourerRevertByName;
    private readonly UnlockState _glamourerUnlock;
    private readonly UnlockStateName _glamourerUnlockByName;
    private const uint LockCode = 0x6D617265;

    public IpcCallerGlamourer(ILogger<IpcCallerGlamourer> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil,
        LightlessMediator lightlessMediator, RedrawManager redrawManager) : base(logger, lightlessMediator, pi,
        new IpcServiceDescriptor("Glamourer", "Glamourer", new Version(1, 3, 0, 10)))
    {
        _glamourerApiVersions = new ApiVersion(pi);
        _glamourerGetAllCustomization = new GetStateBase64(pi);
        _glamourerApplyAll = new ApplyState(pi);
        _glamourerReapply = new ReapplyState(pi);
        _glamourerRevert = new RevertState(pi);
        _glamourerRevertByName = new RevertStateName(pi);
        _glamourerUnlock = new UnlockState(pi);
        _glamourerUnlockByName = new UnlockStateName(pi);

        _dalamudUtil = dalamudUtil;
        _redrawManager = redrawManager;
        CheckAPI();

        var stateChanged = StateChanged.Subscriber(pi, GlamourerChanged);
        stateChanged.Enable();
        DisposeWithService(redrawManager.Cancel);
        DisposeWithService(stateChanged.Dispose);

        Mediator.Subscribe<DalamudLoginMessage>(this, _ => ReconcileAvailabilityAlert());
    }

    public async Task ApplyAllAsync(
        ILogger logger,
        GameObjectHandler handler,
        string? customization, Guid applicationId, CancellationToken token)
    {
        if (!APIAvailable || string.IsNullOrEmpty(customization) || _dalamudUtil.IsZoning)
        {
            return;
        }

        var applied = await _redrawManager
            .RunLocalRedrawAsync(logger, handler,
                chara => ApplyCharaDataByObjectIndexOnFrameworkThread(logger, chara.ObjectIndex, customization, applicationId), token)
            .ConfigureAwait(false);
        if (!applied)
            throw new InvalidOperationException("Glamourer could not apply character data to the selected actor.");
    }

    ValueTask<string> IGlamourerCharacterIpc.CaptureCustomizationAsync(nint character, CancellationToken cancellationToken)
    {
        return new ValueTask<string>(CaptureAuthoritativeAsync(_dalamudUtil, () =>
            {
                if (!IpcTargetResolver.TryGetCharacter(_dalamudUtil, character, out var chara))
                {
                    throw new InvalidOperationException("Glamourer capture target is no longer available.");
                }

                return CaptureByObjectIndexOnFrameworkThread(chara.ObjectIndex);
            }, cancellationToken));
    }

    internal string CaptureByObjectIndexOnFrameworkThread(ushort objectIndex)
    {
        _dalamudUtil.EnsureIsOnFramework();
        var (result, customization) = _glamourerGetAllCustomization.Invoke(objectIndex, LockCode);
        if (result != GlamourerApiEc.Success)
            throw new InvalidOperationException($"Glamourer could not capture object index {objectIndex}: {result}.");
        if (string.IsNullOrEmpty(customization))
            throw new InvalidOperationException($"Glamourer returned success without customization data for object index {objectIndex}.");
        return customization;
    }

    internal bool ApplyCharaDataByObjectIndexOnFrameworkThread(ILogger logger, ushort objectIndex, string customization,
        Guid applicationId)
    {
        if (!APIAvailable)
            return false;

        return RunGlamourerCall(logger, applicationId, "Failed to apply character data in Glamourer", () =>
        {
            var unlocked = _glamourerUnlock.Invoke(objectIndex, LockCode);
            if (unlocked is not (GlamourerApiEc.Success or GlamourerApiEc.NothingDone))
                return unlocked;

            return _glamourerApplyAll.Invoke(customization, objectIndex, 0, ApplyFlagEx.DesignDefault);
        });
    }

    internal bool TryReapplyByObjectIndexOnFrameworkThread(ILogger logger, int objectIndex, Guid applicationId)
    {
        if (!APIAvailable || _dalamudUtil.IsZoning || objectIndex is < ushort.MinValue or > ushort.MaxValue)
        {
            return false;
        }

        return RunGlamourerCall(
            logger, applicationId, "Error during GlamourerReapplyByObjectIndex", () =>
            {
                logger.LogDebug("[{appid}] Calling on IPC: GlamourerReapplyByObjectIndex", applicationId);
                return _glamourerReapply.Invoke((ushort)objectIndex, LockCode, ApplyFlag.Once);
            });
    }

    public Task RevertAsync(ILogger logger, GameObjectHandler handler, Guid applicationId, CancellationToken token)
    {
        if (!APIAvailable)
        {
            return Task.CompletedTask;
        }

        token.ThrowIfCancellationRequested();
        return _dalamudUtil.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            handler.Refresh();
            if (IpcTargetResolver.TryGetCharacterObjectIndex(handler, out ushort objectIndex))
                RevertByObjectIndexOnFrameworkThread(logger, objectIndex, applicationId);
        }, token);
    }

    GlamourerReconcileResult IGlamourerCharacterIpc.ReconcileOnFrameworkThread(int objectIndex, string customization, Guid applicationId)
    {
        if (string.IsNullOrEmpty(customization))
        {
            return RevertByObjectIndexOnFrameworkThread(Logger, (ushort)objectIndex, applicationId)
                ? GlamourerReconcileResult.Applied
                : GlamourerReconcileResult.Failed;
        }

        if (!APIAvailable)
            return GlamourerReconcileResult.Failed;

        GlamourerApiEc result = GlamourerApiEc.UnknownError;
        var applied = RunGlamourerCall(
            Logger, applicationId, "Failed to apply Glamourer data by object index", () =>
            {
                Logger.LogDebug("[{appid}] Calling on IPC: GlamourerApplyAllByObjectIndex", applicationId);
                result = _glamourerApplyAll.Invoke(customization, (ushort)objectIndex, LockCode);
                return result;
            }, logFailure: ec => ec != GlamourerApiEc.InvalidKey);

        if (applied)
            return GlamourerReconcileResult.Applied;

        if (result == GlamourerApiEc.InvalidKey)
        {
            Logger.LogDebug("[{appid}] Glamourer state of object index {index} is locked by another plugin, leaving it to that plugin",
                applicationId, objectIndex);
            return GlamourerReconcileResult.LockedByOtherPlugin;
        }

        return GlamourerReconcileResult.Failed;
    }

    bool IGlamourerCharacterIpc.TryRevertByObjectIndexOnFrameworkThread(int objectIndex, Guid applicationId)
    {
        return RevertByObjectIndexOnFrameworkThread(Logger, (ushort)objectIndex, applicationId);
    }

    internal bool ApplyAllByObjectIndexOnFrameworkThread(ILogger logger, ushort objectIndex, string customization,
        Guid applicationId)
    {
        if (!APIAvailable)
            return false;

        return RunGlamourerCall(
            logger, applicationId, "Failed to apply Glamourer data by object index", () =>
            {
                logger.LogDebug("[{appid}] Calling on IPC: GlamourerApplyAllByObjectIndex", applicationId);
                return _glamourerApplyAll.Invoke(customization, objectIndex, LockCode);
            });
    }

    private bool RevertByObjectIndexOnFrameworkThread(ILogger logger, ushort objectIndex, Guid applicationId)
    {
        if (!APIAvailable)
            return false;

        return RunGlamourerCall(
            logger, applicationId, "Error during GlamourerRevertByObjectIndex", () =>
            {
                logger.LogDebug("[{appid}] Calling On IPC: GlamourerUnlockByObjectIndex", applicationId);
                _glamourerUnlock.Invoke(objectIndex, LockCode);
                logger.LogDebug("[{appid}] Calling On IPC: GlamourerRevertByObjectIndex", applicationId);
                return _glamourerRevert.Invoke(objectIndex, LockCode);
            }, true);
    }

    private bool RunGlamourerCall(
        ILogger logger,
        Guid applicationId, string failureMessage, Func<GlamourerApiEc> call, bool acceptNothingDone = false,
        Func<GlamourerApiEc, bool>? logFailure = null)
    {
        _dalamudUtil.EnsureIsOnFramework();
        try
        {
            var result = call();
            if (result == GlamourerApiEc.Success || (acceptNothingDone && result == GlamourerApiEc.NothingDone))
            {
                return true;
            }

            if (logFailure?.Invoke(result) ?? true)
                logger.LogWarning("[{appid}] {message}: Glamourer returned {result}", applicationId, failureMessage, result);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[{appid}] {message}", applicationId, failureMessage);
        }

        return false;
    }

    ValueTask<bool> IGlamourerCharacterIpc.TryRevertByNameAsync(string name, Guid applicationId)
    {
        return !APIAvailable || _dalamudUtil.IsZoning
            ? ValueTask.FromResult(false)
            : new ValueTask<bool>(_dalamudUtil.RunOnFrameworkThread(() => TryRevertByName(Logger, name, applicationId)));
    }

    private bool TryRevertByName(ILogger logger, string name, Guid applicationId)
    {
        return !_dalamudUtil.IsZoning &&
               CallIpcOr(() =>
               {
                   logger.LogDebug("[{appid}] Calling On IPC: GlamourerRevertByName", applicationId);
                   _glamourerRevertByName.Invoke(name, LockCode);
                   logger.LogDebug("[{appid}] Calling On IPC: GlamourerUnlockName", applicationId);
                   _glamourerUnlockByName.Invoke(name, LockCode);
                   return true;
               }, false, "Error during Glamourer RevertByName");
    }

    protected override IpcConnectionState EvaluateState()
    {
        return EvaluateAvailableState(() =>
        {
            var version = _glamourerApiVersions.Invoke();
            return version is { Major: 1, Minor: >= 1 } ? IpcConnectionState.Available : IpcConnectionState.VersionMismatch;
        });
    }

    protected override void OnConnectionStateChanged(IpcConnectionState previous, IpcConnectionState current)
    {
        base.OnConnectionStateChanged(previous, current);

        ReconcileAvailabilityAlert();
    }

    private void ReconcileAvailabilityAlert()
    {
        if (State != IpcConnectionState.VersionMismatch)
        {
            Mediator.Publish(NotificationAlerts.Resolved(NotificationAlertIds.GlamourerUnavailable));
            return;
        }

        Mediator.Publish(NotificationAlerts.Active(
            NotificationAlertIds.GlamourerUnavailable,
            "Incompatible Glamourer version",
            "Your Glamourer installation is out of date or incompatible. Update Glamourer to continue to use Lightless.",
            NotificationType.Error));
    }

    private void GlamourerChanged(nint address)
    {
        Mediator.Publish(new GlamourerChangedMessage(address));
    }
}
