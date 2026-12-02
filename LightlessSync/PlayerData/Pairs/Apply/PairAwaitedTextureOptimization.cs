using LightlessSync.Services;

namespace LightlessSync.PlayerData.Pairs
{
    /// <summary>Resolves mod paths again after awaited texture work produces new files.</summary>
    internal static class PairAwaitedTextureOptimization
    {
        public static async Task<PairAssetResolutionProgress?> RefreshAsync(PairAssetResolutionSession session,
            PairAssetOptimizationScheduleResult optimization,
            Func<IEnumerable<string>, CancellationToken, Task> waitForPendingJobs, Func<string, long> getOutputVersion,
            Func<PairAssetResolutionSession, CancellationToken, Task<PairAssetResolutionProgress>> realize,
            CancellationToken token)
        {
            await waitForPendingJobs(optimization.TextureWork.Select(static work => work.Hash), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            List<string>? completedHashes = null;
            foreach (var work in optimization.TextureWork)
            {
                if (work.HasNewOutput(getOutputVersion(work.Hash)))
                {
                    (completedHashes ??= []).Add(work.Hash);
                }
            }

            if (completedHashes is null)
            {
                return null;
            }

            session.RefreshHashes(completedHashes);
            return await realize(session, token).ConfigureAwait(false);
        }
    }
}
