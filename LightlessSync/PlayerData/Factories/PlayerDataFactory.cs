using LightlessSync.Interop.Ipc;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Services;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Factories;

/// <summary> Coordinates readiness and player exports around the managed capture pipeline. </summary>
internal sealed class PlayerDataFactory(
    ILogger<PlayerDataFactory> logger,
    DalamudUtilService dalamudUtil,
    IpcManager ipcManager,
    ActorDrawReadinessService actorDrawReadiness,
    PerformanceCollectorService performanceCollector,
    LocalCapturePipeline captures)
{
    private readonly ILogger<PlayerDataFactory>  _logger = logger;
    private readonly DalamudUtilService          _dalamudUtil = dalamudUtil;
    private readonly IpcManager                  _ipcManager = ipcManager;
    private readonly ActorDrawReadinessService   _actorDrawReadiness = actorDrawReadiness;
    private readonly PerformanceCollectorService _performanceCollector = performanceCollector;
    private readonly LocalCapturePipeline        _captures = captures;

    /// <summary>
    /// Captures player data for the CharaData system (MCDO/MCDF/gpose lobby), using
    /// the same <see cref="LocalCapturePipeline"/> as pair sync.
    /// </summary>
    public async Task<LocalFullCaptureResult> CapturePlayerAsync(GameObjectHandler playerRelatedObject,
        CancellationToken token)
    {
        EnsureCriticalCaptureIntegrationsAvailable();

        if (playerRelatedObject.ObjectKind != ObjectKind.Player)
        {
            throw new InvalidOperationException("Registry-backed CharaData export supports only the player target.");
        }

        var environment = new SinglePlayerFullCaptureEnvironment(this, playerRelatedObject);
        var capture = await _performanceCollector.LogPerformance(this, $"CreateCharacterData>{playerRelatedObject.ObjectKind}",
                async () => await _captures.CaptureFullAsync(CharacterSyncAlgebra.Empty,
                        ImmutableDictionary<ObjectKind, LocalModCaptureSidecar>.Empty,
                        ObjectKindSet.From(ObjectKind.Player),
                        environment, token)
                    .ConfigureAwait(false))
            .ConfigureAwait(false);
        await environment.EnsureCurrentAsync(token).ConfigureAwait(false);
        return capture;
    }

    internal void EnsureCriticalCaptureIntegrationsAvailable()
    {
        if (!_ipcManager.Initialized)
        {
            throw new InvalidOperationException("Penumbra or Glamourer is not connected");
        }
    }

    public async Task<bool> EnsureCaptureReadyAsync(GameObjectHandler playerRelatedObject, CancellationToken token)
    {
        EnsureCriticalCaptureIntegrationsAvailable();

        var identity = await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            playerRelatedObject.Refresh();
            return playerRelatedObject.CaptureIdentity();
        }, token).ConfigureAwait(false);
        if (!identity.IsPresent)
        {
            return false;
        }

        var ready = await _actorDrawReadiness.WaitUntilNotDrawingAsync(_logger, playerRelatedObject, Guid.NewGuid(),
                ActorDrawReadinessService.ActorDrawWaitOptions.WithGlobalBlockRetry(30000), token)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!ready)
            throw new LocalCaptureUnavailableException("The capture target is not ready");
        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            playerRelatedObject.Refresh();
            EnsureCaptureTargetReady(identity, playerRelatedObject.CaptureIdentity(), playerRelatedObject.CurrentDrawCondition);
        }, token).ConfigureAwait(false);
        return true;
    }

    internal static void EnsureCaptureTargetReady(GameObjectHandler.ObjectIdentity expected,
        GameObjectHandler.ObjectIdentity current, GameObjectHandler.DrawCondition drawCondition)
    {
        if (!current.IsPresent || !expected.IsSameActor(current)
            || current.DrawObjectAddress == nint.Zero || drawCondition != GameObjectHandler.DrawCondition.None)
            throw new LocalCaptureUnavailableException("The capture target changed or is still redrawing");
    }

    internal sealed class SinglePlayerFullCaptureEnvironment(PlayerDataFactory owner, GameObjectHandler player)
        : ILocalFullCaptureEnvironment
    {
        private readonly IReadOnlyDictionary<ObjectKind, GameObjectHandler> _trackedObjects =
            new Dictionary<ObjectKind, GameObjectHandler> { [ObjectKind.Player] = player };
        private GameObjectHandler.ObjectIdentity _identity;

        public async ValueTask<bool> EnsureReadyAsync(ObjectKind objectKind, CancellationToken cancellationToken)
        {
            if (objectKind != ObjectKind.Player)
            {
                throw new ArgumentOutOfRangeException(nameof(objectKind), objectKind,
                    "The single-player capture environment supports only the player target.");
            }

            if (!await owner.EnsureCaptureReadyAsync(player, cancellationToken).ConfigureAwait(false))
                return false;

            _identity = await owner._dalamudUtil.RunOnFrameworkThread(player.CaptureSnapshotIdentity, cancellationToken)
                .ConfigureAwait(false);
            return _identity.IsPresent;
        }

        public Task EnsureCurrentAsync(CancellationToken cancellationToken)
        {
            return owner._dalamudUtil.RunOnFrameworkThread(() => player.EnsureSnapshotCurrent(_identity), cancellationToken);
        }

        public LocalCaptureContext CreateContext(CharacterSyncSnapshot snapshot,
            IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> currentModSidecars)
        {
            return new LocalCaptureContext(snapshot, _trackedObjects, currentModSidecars: currentModSidecars,
                purpose: LocalCapturePurpose.CharacterData);
        }
    }
}
