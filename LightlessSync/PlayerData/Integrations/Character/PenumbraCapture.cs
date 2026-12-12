using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Animation;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Integrations;

internal interface IPenumbraCapture
{
    Task<PenumbraCaptureResult> CaptureAsync(IReadOnlyDictionary<ObjectKind, GameObjectHandler> trackedObjects,
        ObjectKindSet objectKinds, PenumbraCapturePurpose purpose, bool includeManipulation, CancellationToken token);
}

/// <summary>
/// Capture pipeline for Penumbra. The caller handles the actor lifecycle and waits
/// for the actor to finish drawing before a full capture. This class rechecks draw
/// readiness during capture and performs resource enumeration, transient handling,
/// hashing, animation validation, etc.
/// </summary>
internal sealed class PenumbraCapture(
    ILogger<PenumbraCapture> logger,
    DalamudUtilService dalamudUtil,
    IpcCallerPenumbra penumbra,
    TransientResourceManager transientResources,
    FileCacheManager fileCache,
    AnimationRuntimeCacheManager animationCache,
    PapAnimationService papAnimations,
    LightlessMediator mediator,
    LightlessConfigService config) : IPenumbraCapture
{
    private const int MaxTransientResolvedEntries = 1000;

    private readonly IPairAnimationPolicy _animationPolicy = new PairAnimationPolicy(logger, fileCache, config,
        animationCache, papAnimations, mediator, transientResources);

    /// <summary>
    /// Captures the requested tracked objects.
    /// </summary>
    public async Task<PenumbraCaptureResult> CaptureAsync(
        IReadOnlyDictionary<ObjectKind, GameObjectHandler> trackedObjects, ObjectKindSet objectKinds,
        PenumbraCapturePurpose purpose, bool includeManipulation, CancellationToken token)
    {
        if (purpose == PenumbraCapturePurpose.CharacterData)
        {
            if (!objectKinds.SetEquals(ObjectKindSet.From(ObjectKind.Player))
                || !trackedObjects.TryGetValue(ObjectKind.Player, out var player))
                throw new InvalidOperationException("Character data capture requires one player target.");

            var identity = await dalamudUtil.RunOnFrameworkThread(player.CaptureSnapshotIdentity, token).ConfigureAwait(false);
            var snapshot = await penumbra.GetCharacterSnapshotAsync(player, identity, token).ConfigureAwait(false);
            var replacements = BuildStaticReplacements(snapshot.ResolvedPaths, characterData: true);
            await Task.Run(() => PopulateHashes(replacements, token, requireAllFiles: true), token).ConfigureAwait(false);
            await dalamudUtil.RunOnFrameworkThread(() => player.EnsureSnapshotCurrent(identity), token).ConfigureAwait(false);
            return new PenumbraCaptureResult(
                new Dictionary<ObjectKind, LocalModCaptureSidecar> { [ObjectKind.Player] = new(replacements) },
                includeManipulation ? snapshot.ManipulationData : string.Empty);
        }

        Dictionary<ObjectKind, LocalModCaptureSidecar> captures = [];
        Dictionary<GameObjectHandler, GameObjectHandler.ObjectIdentity> captureIdentities = [];
        var deferred = ObjectKindSet.Empty;
        TransientResourceManager.MinionOrMountCaptureStamp? minionOrMountStamp = null;
        foreach (var objectKind in objectKinds)
        {
            token.ThrowIfCancellationRequested();
            if (!trackedObjects.TryGetValue(objectKind, out var handler))
            {
                continue;
            }

            try
            {
                var captured = await CaptureObjectAsync(handler, purpose, token).ConfigureAwait(false);
                captures[objectKind] = captured.Sidecar;
                minionOrMountStamp ??= captured.MinionOrMountStamp;
                if (captured.Identity.IsPresent)
                    captureIdentities[handler] = captured.Identity;
            }
            catch (LocalCaptureUnavailableException exception) when (CanDefer(objectKind))
            {
                Defer(objectKind, exception);
            }
        }

        token.ThrowIfCancellationRequested();
        var manipulation = includeManipulation
            ? await dalamudUtil.RunOnFrameworkThread(penumbra.GetPlayerMetaManipulationsForCapture, token).ConfigureAwait(false)
            : string.Empty;
        if (minionOrMountStamp is { } stamp)
        {
            transientResources.EnsureCaptureCurrent(ObjectKind.MinionOrMount, stamp);
        }

        foreach (var (handler, identity) in captureIdentities)
        {
            try
            {
                await EnsureCaptureIdentityCurrentAsync(handler, identity, token).ConfigureAwait(false);
            }
            catch (LocalCaptureUnavailableException exception) when (CanDefer(handler.ObjectKind))
            {
                Defer(handler.ObjectKind, exception);
            }
        }

        return new PenumbraCaptureResult(captures, manipulation, deferred);

        bool CanDefer(ObjectKind kind)
            => purpose == PenumbraCapturePurpose.IncrementalCapture && kind != ObjectKind.Player
                && !dalamudUtil.IsZoning && penumbra.APIAvailable;

        void Defer(ObjectKind kind, LocalCaptureUnavailableException exception)
        {
            captures.Remove(kind);
            deferred = deferred.Add(kind);
            logger.LogDebug("Deferring local {kind} capture: {reason}", kind, exception.Message);
        }
    }

    private async
        Task<( LocalModCaptureSidecar Sidecar, TransientResourceManager.MinionOrMountCaptureStamp? MinionOrMountStamp,
            GameObjectHandler.ObjectIdentity Identity )>
        CaptureObjectAsync(GameObjectHandler handler, PenumbraCapturePurpose purpose, CancellationToken token)
    {
        if (!penumbra.APIAvailable)
        {
            throw new LocalCaptureUnavailableException("Penumbra is not connected");
        }

        var captureIdentity = await CaptureCurrentIdentityAsync(handler, token).ConfigureAwait(false);
        if (!captureIdentity.IsPresent)
        {
            return purpose == PenumbraCapturePurpose.IncrementalCapture
                ? (LocalModCaptureSidecar.Empty, null, captureIdentity)
                : throw new LocalCaptureUnavailableException($"Cannot capture Penumbra state for absent {handler.ObjectKind}");
        }

        var captureStamp = transientResources.BeginCapture(handler.ObjectKind, captureIdentity.Address);
        var resourceStamp = transientResources.BeginResourceCapture(handler.ObjectKind, captureIdentity.Address);
        var resolvedPaths = await penumbra.GetCharacterData(handler).ConfigureAwait(false);
        await EnsureCaptureIdentityCurrentAsync(handler, captureIdentity, token).ConfigureAwait(false);
        transientResources.EnsureCaptureCurrent(handler.ObjectKind, captureStamp);
        resolvedPaths = RequireAuthoritativeCharacterData(resolvedPaths);

        token.ThrowIfCancellationRequested();
        var replacements = BuildStaticReplacements(resolvedPaths);

        var resolvedTransientPaths = await ReconcileTransientReplacementsAsync(
                handler, captureIdentity, replacements, captureStamp, token)
            .ConfigureAwait(false);
        await EnsureCaptureIdentityCurrentAsync(handler, captureIdentity, token).ConfigureAwait(false);
        transientResources.EnsureCaptureCurrent(handler.ObjectKind, captureStamp);

        foreach (var (resolvedPath, gamePaths) in resolvedTransientPaths)
        {
            replacements.Add(new FileReplacement([.. gamePaths], resolvedPath));
        }

        transientResources.CleanUpSemiTransientResources(handler.ObjectKind, replacements, captureStamp);

        replacements.RemoveWhere(static replacement => !replacement.HasFileReplacement);

        token.ThrowIfCancellationRequested();
        await Task.Run(() => PopulateHashes(replacements, token), token).ConfigureAwait(false);
        await EnsureCaptureIdentityCurrentAsync(handler, captureIdentity, token).ConfigureAwait(false);
        transientResources.EnsureCaptureCurrent(handler.ObjectKind, captureStamp);

        if (purpose == PenumbraCapturePurpose.FullCapture && handler.ObjectKind == ObjectKind.Player)
        {
            await ValidateOutgoingAnimationsAsync(handler, replacements, token).ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();
        var activeTransientResources = transientResources.GetActiveTransientResources(handler.ObjectKind, captureStamp);
        await EnsureCaptureIdentityCurrentAsync(handler, captureIdentity, token).ConfigureAwait(false);
        if (!resourceStamp.Source.IsCurrent)
        {
            throw new LocalCaptureUnavailableException($"The local {handler.ObjectKind} changed during resource capture");
        }

        return (new LocalModCaptureSidecar(replacements, activeTransientResources, resourceStamp), captureStamp, captureIdentity);
    }

    private Task<GameObjectHandler.ObjectIdentity> CaptureCurrentIdentityAsync(GameObjectHandler handler,
        CancellationToken token)
    {
        return dalamudUtil.RunOnFrameworkThread(() =>
        {
            if (dalamudUtil.IsZoning)
                throw new LocalCaptureUnavailableException("The local player is changing zones");

            handler.Refresh();
            var identity = handler.CaptureIdentity();
            EnsureCaptureReady(handler.ObjectKind, identity, handler.CurrentDrawCondition);
            return identity;
        }, token);
    }

    internal static void EnsureCaptureReady(ObjectKind kind, GameObjectHandler.ObjectIdentity identity,
        GameObjectHandler.DrawCondition condition)
    {
        if ((kind == ObjectKind.Player || identity.IsPresent) && !identity.IsReadyForCapture(condition))
            throw new LocalCaptureUnavailableException($"The local {kind} is still loading ({condition})");
    }

    private async Task EnsureCaptureIdentityCurrentAsync(GameObjectHandler handler,
        GameObjectHandler.ObjectIdentity captureIdentity, CancellationToken token)
    {
        var currentIdentity = await CaptureCurrentIdentityAsync(handler, token).ConfigureAwait(false);
        if (captureIdentity != currentIdentity)
        {
            throw new LocalCaptureUnavailableException($"The local {handler.ObjectKind} changed during Penumbra capture");
        }
    }

    internal static Dictionary<string, HashSet<string>> RequireAuthoritativeCharacterData(
        Dictionary<string, HashSet<string>>? resolvedPaths)
    {
        return resolvedPaths ??
               throw new LocalCaptureUnavailableException("Penumbra has no resource snapshot yet; the actor may still be redrawing");
    }

    internal static HashSet<FileReplacement> BuildStaticReplacements(Dictionary<string, HashSet<string>> resolvedPaths,
        bool characterData = false)
    {
        HashSet<FileReplacement> replacements = new(FileReplacementComparer.Instance);
        foreach (var (resolvedPath, gamePaths) in resolvedPaths)
        {
            FileReplacement replacement = new([.. gamePaths], resolvedPath);
            if (characterData)
            {
                replacement.GamePaths.RemoveWhere(static path => !FileReplacementFormatPolicy.IsSupportedPath(path)
                    || !FileReplacementFormatPolicy.IsSupportedCharacterDataPath(path));
            }

            if (replacement.HasFileReplacement && (characterData || replacement.GamePaths.All(FileReplacementFormatPolicy.IsSupportedPath)))
                replacements.Add(replacement);
        }

        return replacements;
    }

    private async Task<IReadOnlyDictionary<string, string[]>> ReconcileTransientReplacementsAsync(
        GameObjectHandler handler, GameObjectHandler.ObjectIdentity captureIdentity,
        HashSet<FileReplacement> staticReplacements,
        TransientResourceManager.MinionOrMountCaptureStamp? captureStamp, CancellationToken token)
    {
        await transientResources.WaitForRecording(token).ConfigureAwait(false);
        await EnsureCaptureIdentityCurrentAsync(handler, captureIdentity, token).ConfigureAwait(false);
        var objectKind = handler.ObjectKind;
        transientResources.EnsureCaptureCurrent(objectKind, captureStamp);

        if (objectKind == ObjectKind.Pet)
        {
            foreach (var gamePath in KeepPetSnapshotReplacements(staticReplacements))
            {
                if (transientResources.AddTransientResource(objectKind, gamePath))
                {
                    logger.LogDebug("Marking static {item} for Pet as transient", gamePath);
                }
            }

        }

        token.ThrowIfCancellationRequested();
        transientResources.ClearTransientPaths(objectKind,
            staticReplacements.SelectMany(static replacement => replacement.GamePaths), captureStamp);

        transientResources.PersistTransientResources(objectKind, captureStamp);
        var transientPaths = transientResources.GetSemiTransientResources(objectKind, captureStamp)
            .Where(static path => !string.IsNullOrEmpty(path))
            .ToHashSet(StringComparer.Ordinal);
        if (transientPaths.Count == 0)
        {
            transientResources.EnsureCaptureCurrent(objectKind, captureStamp);
            return new Dictionary<string, string[]>(StringComparer.Ordinal);
        }

        var resolved = await ResolvePathsAsync(transientPaths).ConfigureAwait(false);
        await EnsureCaptureIdentityCurrentAsync(handler, captureIdentity, token).ConfigureAwait(false);
        transientResources.EnsureCaptureCurrent(objectKind, captureStamp);
        if (resolved.Count > MaxTransientResolvedEntries)
        {
            logger.LogWarning(
                "Transient entries ({resolved}) are above the threshold {max}; " +
                "consider disabling some mods (VFX have heavy load) to reduce transient load", resolved.Count,
                MaxTransientResolvedEntries);
        }

        return resolved;
    }

    internal static HashSet<string> KeepPetSnapshotReplacements(HashSet<FileReplacement> staticReplacements)
    {
        HashSet<string> transientPaths = new(StringComparer.Ordinal);
        HashSet<FileReplacement> snapshotReplacements = new(FileReplacementComparer.Instance);

        foreach (var replacement in staticReplacements)
        {
            List<string> snapshotPaths = [];
            foreach (var gamePath in replacement.GamePaths)
            {
                if (TransientConfig.TransientPlayerConfig.IsPetSnapshotResourcePath(gamePath))
                {
                    snapshotPaths.Add(gamePath);
                }
                else
                {
                    transientPaths.Add(gamePath);
                }
            }

            if (snapshotPaths.Count != 0)
            {
                snapshotReplacements.Add(new FileReplacement([.. snapshotPaths], replacement.ResolvedPath));
            }
        }

        staticReplacements.Clear();
        staticReplacements.UnionWith(snapshotReplacements);
        return transientPaths;
    }

    private async Task<IReadOnlyDictionary<string, string[]>> ResolvePathsAsync(HashSet<string> forwardResolve)
    {
        var forwardPaths = forwardResolve.ToArray();
        var (forward, _) = await penumbra.ResolvePathsAsync(forwardPaths, []).ConfigureAwait(false);

        Dictionary<string, HashSet<string>> resolvedPaths = new(forwardPaths.Length, StringComparer.Ordinal);
        for (var i = 0; i < forwardPaths.Length; i++)
        {
            // Resolved paths can be case-sensitive on Linux. Game paths are normalized separately.
            var resolvedPath = forward[i];
            var gamePath = FileReplacement.NormalizeGamePath(forwardPaths[i]);
            if (!resolvedPaths.TryGetValue(resolvedPath, out var gamePaths))
            {
                resolvedPaths[resolvedPath] = gamePaths = new HashSet<string>(StringComparer.Ordinal);
            }

            gamePaths.Add(gamePath);
        }

        return resolvedPaths.ToDictionary(static pair => pair.Key, static pair => pair.Value.ToArray(),
            StringComparer.Ordinal);
    }

    private void PopulateHashes(HashSet<FileReplacement> replacements, CancellationToken token, bool requireAllFiles = false)
    {
        var toCompute = replacements.Where(static replacement => !replacement.IsFileSwap).ToArray();
        logger.LogDebug("Getting hashes for {amount} files", toCompute.Length);

        var hashesByPath = fileCache.GetFileHashesByPaths([
            .. toCompute.Select(static replacement => replacement.ResolvedPath)
        ], token);
        var removed = ApplyHashes(replacements, hashesByPath, token, requireAllFiles);
        if (removed > 0)
        {
            logger.LogDebug("Removed {amount} invalid files", removed);
        }
    }

    internal static int ApplyHashes(HashSet<FileReplacement> replacements, IReadOnlyDictionary<string, string> hashesByPath,
        CancellationToken token, bool requireAllFiles)
    {
        token.ThrowIfCancellationRequested();
        foreach (var replacement in replacements)
        {
            if (replacement.IsFileSwap)
                continue;

            token.ThrowIfCancellationRequested();
            replacement.Hash = hashesByPath.TryGetValue(replacement.ResolvedPath, out var hash) ? hash : string.Empty;
            if (requireAllFiles && string.IsNullOrEmpty(replacement.Hash))
                throw new FileNotFoundException("A character file could not be read for export.", replacement.ResolvedPath);
        }

        return replacements.RemoveWhere(static replacement =>
            !replacement.IsFileSwap && string.IsNullOrEmpty(replacement.Hash));
    }

    private async Task ValidateOutgoingAnimationsAsync(GameObjectHandler handler, HashSet<FileReplacement> replacements,
        CancellationToken token)
    {
        if (!replacements.Any(static replacement => !replacement.IsFileSwap &&
                                                    replacement.GamePaths.Any(static path =>
                                                        path.EndsWith(".pap", StringComparison.OrdinalIgnoreCase))))
        {
            return;
        }

        var activeSkeletons = await dalamudUtil
            .RunOnFrameworkAsync(() => papAnimations.GetActiveSkeletonDefinitions(handler), token)
            .ConfigureAwait(false);

        try
        {
            await _animationPolicy.VerifyOutgoingPlayerAnimationBonesAsync(activeSkeletons, replacements, token)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Failed to verify player animations, continuing without further verification");
        }
    }
}

internal enum PenumbraCapturePurpose
{
    IncrementalCapture,
    FullCapture,
    CharacterData
}

internal sealed record PenumbraCaptureResult(
    IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> Objects,
    string ManipulationData,
    ObjectKindSet DeferredKinds = default);