using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;

namespace LightlessSync.PlayerData.Services;

/// <summary> Builds detached full and incremental character captures from integration slots. </summary>
internal sealed class LocalCapturePipeline
{
    private static readonly TimeSpan DefaultPerObjectTimeout = TimeSpan.FromSeconds(30);

    private readonly ILogger<LocalCapturePipeline>               _logger;
    private readonly ImmutableArray<CharacterFieldIntegration>   _captureSources;
    private readonly ImmutableArray<CharacterFieldIntegration>[] _captureIntegrationsByObjectKind;
    private readonly CharacterSyncAlgebra                        _syncAlgebra;

    public LocalCapturePipeline(ILogger<LocalCapturePipeline> logger, IntegrationRegistry integrationRegistry,
        CharacterSyncAlgebra syncAlgebra) : this(logger, integrationRegistry.CaptureIntegrations, syncAlgebra)
    {
    }

    internal LocalCapturePipeline(ILogger<LocalCapturePipeline> logger,
        IReadOnlyList<CharacterFieldIntegration> captureIntegrations, CharacterSyncAlgebra syncAlgebra)
    {
        _logger = logger;
        _syncAlgebra = syncAlgebra;
        _captureSources = captureIntegrations.ToImmutableArray();
        _captureIntegrationsByObjectKind = new ImmutableArray<CharacterFieldIntegration>[PairTrackedObjectKinds.All.Length];
        foreach (var objectKind in PairTrackedObjectKinds.All)
        {
            _captureIntegrationsByObjectKind[(int)objectKind] =
            [
                .. _captureSources.Where(source => source.Fields.Any(field => field.ObjectKinds.Contains(objectKind)))
            ];
        }
    }

    /// <summary> The ordered integration sources used for capture and event subscriptions. </summary>
    public ImmutableArray<CharacterFieldIntegration> Sources => _captureSources;

    /// <summary> Connects local integration events and pending capture notifications to their owner. </summary>
    public void SubscribeLocalCapture(LocalChangeSubscriptionContext context)
    {
        foreach (var integration in _captureSources)
        {
            context.Attach(integration.CaptureSlot);
            integration.Subscribe(context);
        }
    }

    public async Task<LocalFullCaptureResult> CaptureFullAsync(CharacterSyncSnapshot baseline,
        IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> currentModSidecars, ObjectKindSet requestedObjectKinds,
        ILocalFullCaptureEnvironment environment, CancellationToken cancellationToken, TimeSpan? perObjectTimeout = null,
        IReadOnlySet<CharacterFieldIntegration>? deferredSources = null)
    {
        var captureTimeout = perObjectTimeout ?? DefaultPerObjectTimeout;
        var snapshot = baseline;
        var sidecars = new Dictionary<ObjectKind, LocalModCaptureSidecar>(currentModSidecars);
        var coveredSources = new HashSet<CharacterFieldIntegration>(ReferenceEqualityComparer.Instance);
        var incompleteSources = new HashSet<CharacterFieldIntegration>(ReferenceEqualityComparer.Instance);

        foreach (var objectKind in requestedObjectKinds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var objectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            objectCts.CancelAfter(captureTimeout);
            var isCapturable = await environment.EnsureReadyAsync(objectKind, objectCts.Token)
                .AsTask()
                .WaitAsync(objectCts.Token)
                .ConfigureAwait(false);
            objectCts.Token.ThrowIfCancellationRequested();
            if (!isCapturable)
            {
                if (objectKind == ObjectKind.Player)
                {
                    throw new LocalCaptureUnavailableException("The local player became unreadable during full capture.");
                }

                var absentFields = _syncAlgebra.Bindings.Where(field => field.ObjectKinds.Contains(objectKind))
                    .Select(field => new CharacterFieldKey(field.Type, objectKind))
                    .ToArray();
                snapshot = new LocalCaptureResult(_syncAlgebra.CreatePatch(CharacterSyncSnapshot.Empty, absentFields))
                    .ApplyTo(snapshot, sidecars, _syncAlgebra);
                foreach (var source in _captureIntegrationsByObjectKind[(int)objectKind])
                {
                    coveredSources.Add(source);
                }

                continue;
            }

            var singletonKind = ObjectKindSet.From(objectKind);
            foreach (var source in _captureIntegrationsByObjectKind[(int)objectKind])
            {
                var context = environment.CreateContext(snapshot, sidecars);
                var required = context.Purpose == LocalCapturePurpose.CharacterData
                    ? source.IsRequiredForCharacterDataCapture
                    : source.IsRequiredForFullCapture;
                if (context.Purpose == LocalCapturePurpose.PairSync && !required
                    && deferredSources?.Contains(source) == true)
                {
                    incompleteSources.Add(source);
                    continue;
                }
                LocalCaptureResult result;
                try
                {
                    result = await source.CaptureSlot
                        .CaptureFullAsync(singletonKind, context, objectCts.Token)
                        .AsTask()
                        .WaitAsync(objectCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (objectCts.IsCancellationRequested)
                {
                    throw;
                }
                catch (OptionalPluginUnavailableForCaptureException exception) when (!source.IsRequiredForFullCapture
                    && (!required || CharacterIntegrationIpcState.IsMissingOrDisabled(exception.State)))
                {
                    objectCts.Token.ThrowIfCancellationRequested();
                    incompleteSources.Add(source);
                    continue;
                }
                catch (Exception exception) when (!required)
                {
                    objectCts.Token.ThrowIfCancellationRequested();
                    incompleteSources.Add(source);
                    _logger.LogWarning(exception,
                        "Full capture failed for optional integration {integration}; preserving its last authoritative value",
                        source.DisplayName);
                    continue;
                }

                objectCts.Token.ThrowIfCancellationRequested();
                snapshot = result.ApplyTo(snapshot, sidecars, _syncAlgebra);
                coveredSources.Add(source);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        coveredSources.ExceptWith(incompleteSources);
        return new LocalFullCaptureResult(snapshot, sidecars, coveredSources);
    }

    public async Task<LocalIncrementalCaptureResult> CaptureIncrementalAsync(CharacterSyncSnapshot baseline,
        IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> currentModSidecars, ILocalCaptureEnvironment environment,
        CancellationToken cancellationToken)
    {
        var snapshot = baseline;
        var sidecars = new Dictionary<ObjectKind, LocalModCaptureSidecar>(currentModSidecars);
        var fullCaptureRequiredKinds = ObjectKindSet.Empty;
        var patchedModKinds = ObjectKindSet.Empty;
        var retrySources = new List<CharacterFieldIntegration>();

        foreach (var source in _captureSources)
        {
            var slot = source.CaptureSlot;
            if (!slot.IsActive)
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var capture = slot.CaptureActiveAsync(environment.CreateContext(snapshot, sidecars), cancellationToken);
                var result = await capture.AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                snapshot = result.ApplyTo(snapshot, sidecars, _syncAlgebra);
                fullCaptureRequiredKinds = fullCaptureRequiredKinds.Union(result.FullCaptureRequiredKinds);
                foreach (var field in result.Patch.Fields)
                {
                    if (field.Type == PairChangeType.ModdedPaths)
                    {
                        patchedModKinds = patchedModKinds.Add(field.ObjectKind);
                    }
                }
            }
            catch (OptionalPluginUnavailableForCaptureException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogDebug(exception, "Preserving local {integration} state while its optional plugin is unavailable",
                    source.DisplayName);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (LocalCaptureUnavailableException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogDebug("Deferring local {integration} capture: {reason}", source.DisplayName, exception.Message);
                retrySources.Add(source);
            }
            catch (Exception exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogWarning(exception,
                    "Local capture failed for {integration}; retaining its last value and retrying", source.DisplayName);
                retrySources.Add(source);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new LocalIncrementalCaptureResult(snapshot, sidecars, fullCaptureRequiredKinds, patchedModKinds,
            retrySources);
    }

}
