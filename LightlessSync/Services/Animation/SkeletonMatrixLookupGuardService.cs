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
            await FrameworkThreadUtility.PrepareAndRunAsync(framework, ResolveAddresses, Install, cancellationToken)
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
        _ = ReadBranchDisplacement(match, definition.Name, "missing handle", definition.MissingHandleBranchOffset,
            0x74, definition.IdentityBlockOffset, readByte);
        NativeExecutableCodeMemory.ValidateInstructions(match + definition.NullBlockOffset, [0x33, 0xC0], readByte);
        NativeExecutableCodeMemory.ValidateInstructions(match + definition.IdentityBlockOffset, [0x48, 0x8D, 0x05], readByte);
        byte originalDisplacement = ReadBranchDisplacement(match, definition.Name, "out of range", definition.RangeBranchOffset,
            0x76, definition.NullBlockOffset, readByte);

        var displacementAddress = match + definition.RangeBranchOffset + 1;
        var replacementDisplacement = checked(definition.IdentityBlockOffset - definition.RangeBranchOffset - 2);
        if (replacementDisplacement is < sbyte.MinValue or > sbyte.MaxValue)
            throw new InvalidOperationException($"{definition.Name} identity branch target is out of range");

        return new ExecutableBytePatch(
            definition.Name,
            displacementAddress,
            originalDisplacement,
            unchecked((byte)(sbyte)replacementDisplacement));
    }

    private nint[] ResolveAddresses(CancellationToken cancellationToken)
        => PatchDefinitions.Select(definition => sigScanner.ScanUniqueText(definition.Signature, cancellationToken)).ToArray();

    private void Install(nint[] addresses)
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            var patches = new ExecutableBytePatch[addresses.Length];
            for (int i = 0; i < addresses.Length; ++i)
                patches[i] = ResolvePatch(addresses[i], PatchDefinitions[i], NativeExecutableCodeMemory.ReadByte);
            var transaction = new ExecutableBytePatchTransaction(patches,
                NativeExecutableCodeMemory.ReadByte, NativeExecutableCodeMemory.WriteByte);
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

    private static byte ReadBranchDisplacement(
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

        byte displacement = readByte(branchAddress + 1);
        var actualTarget = branchOffset + 2 + unchecked((sbyte)displacement);
        if (actualTarget != targetOffset)
        {
            throw new InvalidOperationException(
                $"{name} {branchName} branch targeted +0x{actualTarget:X}; expected +0x{targetOffset:X}");
        }
        return displacement;
    }

    internal readonly record struct LookupPatchDefinition(
        string Name,
        string Signature,
        int MissingHandleBranchOffset,
        int RangeBranchOffset,
        int NullBlockOffset,
        int IdentityBlockOffset);
}
