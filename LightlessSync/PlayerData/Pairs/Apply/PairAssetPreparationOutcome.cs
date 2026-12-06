using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;

namespace LightlessSync.PlayerData.Pairs
{
    internal enum PairAssetPreparationFailureKind
    {
        FileTransferNotInitialized,
        HandlerUnavailable,
        VRAMThreshold,
        StorageUnavailable,
        AssetResolutionPending,
        PerformanceThreshold
    }

    internal sealed record PairAssetPreparationFailure(PairAssetPreparationFailureKind Kind, string Reason);

    internal abstract record PairAssetPreparationOutcome(PairAssetResolutionProgress? Resolution);

    /// <summary>Texture or model work that may replace file paths after the initial apply.</summary>
    internal sealed record PairPostApplyOptimization(
        IReadOnlyList<AssetOptimizationJob> TextureWork,
        IReadOnlyList<AssetOptimizationJob> ModelWork)
    {
        public static PairPostApplyOptimization Empty { get; } = new([], []);

        public bool HasWork => TextureWork.Count > 0 || ModelWork.Count > 0;

        public static PairPostApplyOptimization From(PairAssetOptimizationScheduleResult scheduled, bool texturesWereAwaited)
        {
            IReadOnlyList<AssetOptimizationJob> textures = texturesWereAwaited ? [] : scheduled.TextureWork;
            return textures.Count == 0 && scheduled.ModelWork.Count == 0 ? Empty : new(textures, scheduled.ModelWork);
        }

        internal async Task<PairRedrawDecision> WaitForRedrawAsync(CancellationToken token)
        {
            await AssetOptimizationJob.WaitForPendingAsync(TextureWork.Concat(ModelWork).Select(static work => work.Completion),
                token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return GetReplayRedrawDecision(TextureWork.Any(static work => work.HasNewOutput),
                ModelWork.Any(static work => work.HasNewOutput));
        }

        public static PairRedrawDecision GetReplayRedrawDecision(bool textureCompleted, bool modelCompleted)
        {
            return modelCompleted ? PairRedrawDecision.HardRedraw :
                textureCompleted ? PairRedrawDecision.DeferredSoftReapply : PairRedrawDecision.None;
        }
    }

    /// <summary>Mod data ready to apply after its files have been resolved and downloaded.</summary>
    internal sealed record PairAssetsReady(
        CharacterSyncSnapshot PreparedSnapshot,
        Dictionary<(string GamePath, string? Hash), string> ModdedPaths,
        PairPostApplyOptimization PostApplyOptimization,
        PairAssetResolutionProgress? Resolution = null,
        PlayerPerformanceMeasurement? PerformanceMeasurement = null) : PairAssetPreparationOutcome(Resolution);

    /// <summary>Why mod asset preparation could not finish.</summary>
    internal sealed record PairAssetsBlocked(
        PairAssetPreparationFailure Failure,
        PairAssetResolutionProgress? Resolution = null) : PairAssetPreparationOutcome(Resolution);
}
