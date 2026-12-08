using Dalamud.Plugin.Services;

namespace LightlessSync.Utils;

internal static class FrameworkThreadUtility
{
    public static T Run<T>(IFramework framework, Func<T> func)
    {
        FrameworkUnloadUtility.ThrowIfGameFrameworkExiting();
        if (framework.IsInFrameworkUpdateThread)
            return func();

        return framework.RunOnFrameworkThread(() =>
        {
            EnsureFrameworkThread(framework);
            FrameworkUnloadUtility.ThrowIfGameFrameworkExiting();
            return func();
        }).GetAwaiter().GetResult();
    }

    public static void Run(IFramework framework, Action action)
    {
        if (!TryRun(framework, action))
            throw new InvalidOperationException("cannot run native framework work outside the active framework thread");
    }

    public static async Task PrepareAndRunAsync<T>(IFramework framework, Func<CancellationToken, T> prepare, Action<T> apply,
        CancellationToken cancellationToken)
    {
        T prepared = await Task.Run(() => prepare(cancellationToken), cancellationToken).ConfigureAwait(false);
        await RunAsync(framework, () => apply(prepared), cancellationToken).ConfigureAwait(false);
    }

    public static async Task RunAsync(IFramework framework, Action action, CancellationToken cancellationToken = default)
    {
        ThrowIfDispatchCanceled(cancellationToken);
        if (framework.IsInFrameworkUpdateThread)
        {
            action();
            return;
        }

        await framework.RunOnTick(() =>
        {
            ThrowIfDispatchCanceled(cancellationToken);
            EnsureFrameworkThread(framework);
            action();
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public static async Task<T> RunAsync<T>(IFramework framework, Func<T> func, CancellationToken cancellationToken = default,
        int delayTicks = 0)
    {
        ThrowIfDispatchCanceled(cancellationToken);
        if (delayTicks == 0 && framework.IsInFrameworkUpdateThread)
        {
            return func();
        }

        return await framework.RunOnTick(() =>
        {
            ThrowIfDispatchCanceled(cancellationToken);
            EnsureFrameworkThread(framework);
            return func();
        }, delayTicks: delayTicks, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public static bool TryRun(IFramework framework, Action action)
        => TryRunAsync(framework, action).GetAwaiter().GetResult();

    public static async Task<bool> TryRunAsync(IFramework framework, Action action, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested || FrameworkUnloadUtility.IsGameFrameworkExiting())
            return false;

        if (framework.IsInFrameworkUpdateThread)
        {
            action();
            return true;
        }

        bool invoked = false;
        try
        {
            await framework.RunOnTick(() =>
            {
                if (cancellationToken.IsCancellationRequested || !framework.IsInFrameworkUpdateThread || FrameworkUnloadUtility.IsGameFrameworkExiting())
                    return;

                invoked = true;
                action();
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!invoked)
        {
            return false;
        }

        return invoked;
    }

    private static void ThrowIfDispatchCanceled(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (FrameworkUnloadUtility.IsGameFrameworkExiting())
            throw new OperationCanceledException("The game framework is exiting.", new CancellationToken(true));
    }

    private static void EnsureFrameworkThread(IFramework framework)
    {
        if (!framework.IsInFrameworkUpdateThread)
            throw new InvalidOperationException("cannot run framework work outside the active framework thread");
    }

    public static Task RunDuringShutdownAsync(IFramework framework, Action action)
    {
        if (framework.IsInFrameworkUpdateThread || FrameworkUnloadUtility.IsGameFrameworkExiting())
        {
            action();
            return Task.CompletedTask;
        }

        return framework.RunOnFrameworkThread(action);
    }

    public static void RunDuringShutdown(IFramework framework, Action action)
        => RunDuringShutdownAsync(framework, action).GetAwaiter().GetResult();
}
