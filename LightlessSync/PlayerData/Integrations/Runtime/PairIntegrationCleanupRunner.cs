namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// Restores plugin effects during player or owned-object cleanup. Player
/// cleanup also clears Penumbra state, redraws the target when needed, and can
/// delete the temporary collection. Completed steps are not repeated on retry.
/// </summary>
internal sealed class PairIntegrationCleanupRunner(
    IStructuralSourceCleanup? structuralSource,
    IEnumerable<IPluginStateCleanup> pluginRestorers)
{
    internal sealed class RunState(PairCleanupContext context, bool structuralQuiesced)
    {
        public PairCleanupContext Context { get; } = context;
        public HashSet<IPluginStateCleanup> CompletedPlugins { get; } = new(ReferenceEqualityComparer.Instance);
        public bool StructuralQuiesced { get; set; } = structuralQuiesced;
        public bool StructuralReleasePending { get; set; }
        public PairPenumbraSessionSnapshot? QuiescedPenumbraState { get; set; }
        public bool BarrierPending { get; set; }
        public bool AnyEffectCompleted { get; set; }
    }

    private const string StructuralName = "Penumbra structural source";
    private const string BarrierName = "target redraw barrier";

    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromMilliseconds(500)
    ];

    private readonly IPluginStateCleanup[] _pluginRestorers = pluginRestorers.ToArray();

    public RunState CreateRun(PairCleanupContext context)
    {
        return new RunState(context, structuralSource is null);
    }

    public async Task<PairCleanupReport> RunAsync(RunState run, CancellationToken cancellationToken = default)
    {
        List<(string Step, string Reason)> incompleteSteps = [];

        void Incomplete(string step, string reason)
        {
            incompleteSteps.Add((step, reason));
        }

        bool Successful(string step, PairCleanupStepResult result)
        {
            if (result.IsSuccessful)
            {
                return true;
            }

            Incomplete(step, result.Reason ?? "cleanup returned an unspecified result");
            return false;
        }

        if (!run.StructuralQuiesced)
        {
            var step = $"{StructuralName} quiesce";
            var result = await AttemptAsync(() => structuralSource!.QuiesceAsync(run.Context, cancellationToken),
                    cancellationToken, PairStructuralQuiesceResult.Retry)
                .ConfigureAwait(false);
            if (Successful(step, result.Step))
            {
                run.StructuralQuiesced = true;
                run.StructuralReleasePending = result.ReleaseRequired && run.Context.ReleasesStructuralSources;
                run.QuiescedPenumbraState = run.Context.PenumbraSession?.Current;
                run.BarrierPending |= result.Step.RequiresRedrawBarrier || run.Context.HasPendingOwnedRedraws;
                run.AnyEffectCompleted |= result.Step.EffectCompleted;
            }
        }

        foreach (var restorer in _pluginRestorers)
        {
            if (run.CompletedPlugins.Contains(restorer))
            {
                continue;
            }

            var step = $"{restorer.DisplayName} restore";
            var result = await AttemptAsync(() => restorer.RestoreAsync(run.Context, cancellationToken),
                    cancellationToken, static reason => PairCleanupStepResult.Retry(reason))
                .ConfigureAwait(false);
            run.BarrierPending |= result.RequiresRedrawBarrier;
            if (!Successful(step, result))
            {
                continue;
            }

            run.CompletedPlugins.Add(restorer);
            run.AnyEffectCompleted |= result.EffectCompleted;
        }

        if (run.BarrierPending)
        {
            var result = await AttemptAsync(() => run.Context.RunRedrawBarrierAsync(cancellationToken),
                    cancellationToken, static reason => PairCleanupStepResult.Retry(reason))
                .ConfigureAwait(false);
            if (Successful(BarrierName, result))
            {
                run.BarrierPending = false;
            }
        }

        if (!run.BarrierPending && run.QuiescedPenumbraState is { } quiesced &&
            run.Context.PenumbraSession is { } session)
        {
            if (session.Current is null || session.TryCompleteQuiescence(quiesced, run.Context.ApplicationId))
            {
                run.QuiescedPenumbraState = null;
            }
            else
            {
                Incomplete(StructuralName, "collection changed before source quiescence could be recorded");
            }
        }

        if (run.Context.ReleasesStructuralSources && run.StructuralReleasePending)
        {
            var step = $"{StructuralName} release";
            if (run.BarrierPending || run.QuiescedPenumbraState is not null)
            {
                Incomplete(step, "required redraw barrier has not completed");
            }
            else
            {
                var result = await AttemptAsync(
                        () => structuralSource!.FinalizeReleaseAsync(run.Context, cancellationToken), cancellationToken,
                        static reason => PairCleanupStepResult.Retry(reason))
                    .ConfigureAwait(false);
                if (Successful(step, result))
                {
                    run.StructuralReleasePending = false;
                }
            }
        }

        return new PairCleanupReport(incompleteSteps, run.AnyEffectCompleted);
    }

    public async Task<PairCleanupReport> RunWithRetriesAsync(RunState run, CancellationToken cancellationToken = default)
    {
        var attempt = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var report = await RunAsync(run, cancellationToken).ConfigureAwait(false);
            if (!report.RequiresRetry || attempt == RetryDelays.Length)
            {
                return report;
            }

            await Task.Delay(RetryDelays[attempt], cancellationToken).ConfigureAwait(false);
            attempt++;
        }
    }

    public async Task<PairCleanupReport> RunUntilCompleteAsync(RunState run,
        CancellationToken cancellationToken = default)
    {
        var attempt = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var report = await RunAsync(run, cancellationToken).ConfigureAwait(false);
            if (!report.RequiresRetry)
            {
                return report;
            }

            var retryDelay = attempt < RetryDelays.Length ? RetryDelays[attempt] : TimeSpan.FromSeconds(1);
            await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
            attempt++;
        }
    }

    private static async ValueTask<T> AttemptAsync<T>(Func<ValueTask<T>> operation, CancellationToken cancellationToken,
        Func<string, T> retry)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return retry(exception.Message);
        }
    }
}
