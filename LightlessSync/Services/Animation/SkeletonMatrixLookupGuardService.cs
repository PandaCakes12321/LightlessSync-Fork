using Dalamud.Plugin.Services;
using LightlessSync.Interop.NativeCode;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Animation;

internal sealed class SkeletonMatrixLookupGuardService(
    ILogger<SkeletonMatrixLookupGuardService> logger,
    ISigScanner sigScanner,
    IFramework framework) : IHostedService, IDisposable
{
    private const string CommonLookupSignature = "76 ?? 8B C3 48 C1 E0 06";
    private const string PartialLookupSignature = "76 ?? 48 8B C7 48 C1 E0 06";

    private static readonly LookupPatchDefinition[] PatchDefinitions =
    [
        new("common skeleton lookup", CommonLookupSignature, -8, 0, 17, 21),
        new("partial skeleton lookup", PartialLookupSignature, -8, 0, 18, 22),
    ];

    private readonly Lock _lifecycleLock = new();
    private ExecutableBytePatchTransaction? _transaction;
    private bool _disposed;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var patches = ResolvePatches(cancellationToken);
            var transaction = new ExecutableBytePatchTransaction(
                patches,
                NativeExecutableCodeMemory.ReadByte,
                NativeExecutableCodeMemory.WriteByte);

            await FrameworkThreadUtility.RunAsync(framework, () => Install(transaction), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            bool restorationRequired;
            lock (_lifecycleLock)
                restorationRequired = _transaction?.RequiresRestoration == true;

            if (restorationRequired)
            {
                logger.LogError(ex,
                    "Skeleton matrix lookup safety check failed and still requires native-byte restoration");
                throw;
            }

            logger.LogWarning(ex, "Skeleton matrix lookup safety check could not be enabled");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
        => FrameworkThreadUtility.RunDuringShutdownAsync(framework, Uninstall);

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            _disposed = true;
        }

        try
        {
            FrameworkThreadUtility.RunDuringShutdown(framework, Uninstall);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not remove the skeleton matrix lookup safety check during disposal");
        }
    }

    internal static ExecutableBytePatch ResolvePatch(
        nint match,
        LookupPatchDefinition definition,
        Func<nint, byte> readByte)
    {
        ValidateBranchTarget(match, definition.Name, "missing handle", definition.MissingHandleBranchOffset,
            0x74, definition.IdentityBlockOffset, readByte);
        NativeExecutableCodeMemory.ValidateInstructions(match + definition.NullBlockOffset, [0x33, 0xC0], readByte);
        NativeExecutableCodeMemory.ValidateInstructions(match + definition.IdentityBlockOffset, [0x48, 0x8D, 0x05], readByte);
        ValidateBranchTarget(match, definition.Name, "out of range", definition.RangeBranchOffset,
            0x76, definition.NullBlockOffset, readByte);

        var displacementAddress = match + definition.RangeBranchOffset + 1;
        var replacementDisplacement = checked(definition.IdentityBlockOffset - definition.RangeBranchOffset - 2);
        if (replacementDisplacement is < sbyte.MinValue or > sbyte.MaxValue)
            throw new InvalidOperationException($"{definition.Name} identity branch target is out of range");

        return new ExecutableBytePatch(
            definition.Name,
            displacementAddress,
            readByte(displacementAddress),
            unchecked((byte)(sbyte)replacementDisplacement));
    }

    private IReadOnlyList<ExecutableBytePatch> ResolvePatches(CancellationToken cancellationToken)
    {
        var patches = new List<ExecutableBytePatch>(PatchDefinitions.Length);
        foreach (var definition in PatchDefinitions)
        {
            var matches = sigScanner.ScanAllText(definition.Signature, cancellationToken).ToArray();
            if (matches.Length != 1)
            {
                throw new InvalidOperationException(
                    $"{definition.Name} signature returned {matches.Length} matches; expected exactly one");
            }

            patches.Add(ResolvePatch(matches[0], definition, NativeExecutableCodeMemory.ReadByte));
        }

        return patches;
    }

    private void Install(ExecutableBytePatchTransaction transaction)
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            _transaction = transaction;
            try
            {
                transaction.Install();
            }
            catch
            {
                if (!transaction.RequiresRestoration)
                    _transaction = null;
                throw;
            }
        }

        logger.LogInformation("Enabled skeleton inverse matrix fallback for {count} native lookup sites",
            PatchDefinitions.Length);
    }

    private void Uninstall()
    {
        int conflicts;
        lock (_lifecycleLock)
        {
            if (_transaction is null)
                return;

            conflicts = _transaction.Uninstall();
            _transaction = null;
        }

        if (conflicts == 0)
        {
            logger.LogInformation("Removed skeleton inverse matrix fallback");
        }
        else
        {
            logger.LogWarning(
                "Removed skeleton inverse matrix fallback with {count} externally changed bytes left untouched",
                conflicts);
        }
    }

    private static void ValidateBranchTarget(
        nint match,
        string name,
        string branchName,
        int branchOffset,
        byte opcode,
        int targetOffset,
        Func<nint, byte> readByte)
    {
        var branchAddress = match + branchOffset;
        var actualOpcode = readByte(branchAddress);
        if (actualOpcode != opcode)
        {
            throw new InvalidOperationException(
                $"{name} {branchName} branch contained opcode 0x{actualOpcode:X2}; expected 0x{opcode:X2}");
        }

        var displacement = unchecked((sbyte)readByte(branchAddress + 1));
        var actualTarget = branchOffset + 2 + displacement;
        if (actualTarget != targetOffset)
        {
            throw new InvalidOperationException(
                $"{name} {branchName} branch targeted +0x{actualTarget:X}; expected +0x{targetOffset:X}");
        }
    }

    internal readonly record struct LookupPatchDefinition(
        string Name,
        string Signature,
        int MissingHandleBranchOffset,
        int RangeBranchOffset,
        int NullBlockOffset,
        int IdentityBlockOffset);
}
