namespace LightlessSync.Interop.NativeCode;

internal readonly record struct ExecutableBytePatch(
    string Name,
    nint Address,
    byte OriginalValue,
    byte ReplacementValue);

internal sealed class ExecutableBytePatchTransaction(
    IReadOnlyList<ExecutableBytePatch> patches,
    Func<nint, byte> readByte,
    Action<nint, byte> writeByte)
{
    private readonly bool[] _attemptedWrites = new bool[patches.Count];

    public bool IsInstalled { get; private set; }
    public bool RequiresRestoration { get; private set; }

    public void Install()
    {
        if (IsInstalled)
            throw new InvalidOperationException("The executable byte patches are already installed");
        if (RequiresRestoration)
            throw new InvalidOperationException("The executable byte patches still require restoration");

        foreach (var patch in patches)
        {
            var current = readByte(patch.Address);
            if (current != patch.OriginalValue)
                throw UnexpectedByte(patch, patch.OriginalValue, current);
        }

        RequiresRestoration = true;
        try
        {
            for (var index = 0; index < patches.Count; index++)
            {
                var patch = patches[index];
                var current = readByte(patch.Address);
                if (current != patch.OriginalValue)
                    throw UnexpectedByte(patch, patch.OriginalValue, current);

                _attemptedWrites[index] = true;
                writeByte(patch.Address, patch.ReplacementValue);
                current = readByte(patch.Address);
                if (current != patch.ReplacementValue)
                    throw UnexpectedByte(patch, patch.ReplacementValue, current);
            }

            IsInstalled = true;
        }
        catch (Exception installException)
        {
            try
            {
                _ = RestoreOwnedBytes();
                RequiresRestoration = false;
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Executable byte patch installation and rollback both failed",
                    installException,
                    rollbackException);
            }

            throw;
        }
    }

    public int Uninstall()
    {
        if (!RequiresRestoration)
            return 0;

        var conflicts = RestoreOwnedBytes();
        IsInstalled = false;
        RequiresRestoration = false;
        return conflicts;
    }

    private int RestoreOwnedBytes()
    {
        var conflicts = 0;
        List<Exception>? failures = null;
        for (var index = 0; index < patches.Count; index++)
        {
            if (!_attemptedWrites[index])
                continue;

            var patch = patches[index];
            try
            {
                var current = readByte(patch.Address);
                if (current == patch.ReplacementValue)
                {
                    writeByte(patch.Address, patch.OriginalValue);
                    current = readByte(patch.Address);
                    if (current != patch.OriginalValue)
                        throw UnexpectedByte(patch, patch.OriginalValue, current);
                }
                else if (current != patch.OriginalValue)
                {
                    conflicts++;
                }

                _attemptedWrites[index] = false;
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
        }

        if (failures is not null)
            throw new AggregateException("Could not restore executable byte patches", failures);

        return conflicts;
    }

    private static InvalidOperationException UnexpectedByte(
        ExecutableBytePatch patch,
        byte expected,
        byte actual)
        => new($"{patch.Name} at 0x{patch.Address:X} contained 0x{actual:X2}; expected 0x{expected:X2}");
}
