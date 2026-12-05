using System.Diagnostics;

namespace LightlessSync.Utils;

internal static class BrowserLauncher
{
    public static Task OpenAsync(Uri uri, CancellationToken cancellationToken)
        => OpenAsync(uri, Process.Start, cancellationToken);

    internal static Task OpenAsync(Uri uri, Func<ProcessStartInfo, Process?> start, CancellationToken cancellationToken)
    {
        if (!uri.IsAbsoluteUri || (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)))
            throw new ArgumentException("Browser links must be absolute HTTP or HTTPS URLs.", nameof(uri));
        cancellationToken.ThrowIfCancellationRequested();

        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread thread = new(() =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using Process? process = start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true, Verb = "open" });
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }) { IsBackground = true, Name = "Lightless browser launch" };
        if (OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(cancellationToken);
    }
}
