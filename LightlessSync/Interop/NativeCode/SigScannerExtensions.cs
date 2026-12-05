using Dalamud.Plugin.Services;

namespace LightlessSync.Interop.NativeCode;

internal static class SigScannerExtensions
{
    public static nint ScanUniqueText(this ISigScanner scanner, string signature, CancellationToken cancellationToken)
    {
        using var matches = scanner.ScanAllText(signature, cancellationToken).GetEnumerator();
        nint? address = matches.MoveNext() ? matches.Current : null;
        bool ambiguous = address.HasValue && matches.MoveNext();
        cancellationToken.ThrowIfCancellationRequested();
        if (ambiguous)
            throw new InvalidOperationException($"Multiple matches for signature '{signature}'");
        return address ?? throw new InvalidOperationException($"No match for signature '{signature}'");
    }
}
