using Iced.Intel;
using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace LightlessSync.Interop.NativeCode;

internal static partial class NativeExecutableCodeMemory
{
    private const uint PageExecuteReadWrite = 0x40;
    private const int PermissionRestoreAttempts = 3;
    private static readonly nint CurrentProcessPseudoHandle = new(-1);

    public static int GetUnwindRangeLength(nint address)
    {
        nint entry = RtlLookupFunctionEntry((ulong)address, out ulong imageBase, 0);
        if (entry == 0)
            throw new InvalidOperationException("Could not locate the native function's executable range");
        ulong begin = imageBase + unchecked((uint)Marshal.ReadInt32(entry));
        ulong end = imageBase + unchecked((uint)Marshal.ReadInt32(entry + sizeof(uint)));
        if ((ulong)address < begin || (ulong)address >= end)
            throw new InvalidOperationException("Native function range does not contain the requested instruction");
        return checked((int)(end - (ulong)address));
    }

    public static Instruction[] ReadInstructions(nint address, nint sectionStart, int sectionLength)
        => ReadInstructions(address, sectionStart, sectionLength, sectionStart);

    public static Instruction[] ReadInstructions(nint address, nint sectionStart, int sectionLength, nint sourceSectionStart)
    {
        nint end = sectionStart + sectionLength;
        if (sectionLength <= 0 || address < sectionStart || address >= end)
            throw new InvalidOperationException("Native code address is outside the executable section");
        int length = GetUnwindRangeLength(address);
        if (length > end - address)
            throw new InvalidOperationException("Native unwind range extends beyond the executable section");
        byte[] bytes = new byte[length];
        Marshal.Copy(sourceSectionStart + (address - sectionStart), bytes, 0, length);
        return NativeInstructionDecoder.Decode(bytes, (ulong)address);
    }

    public static byte ReadByte(nint address)
        => Marshal.ReadByte(address);

    public static void ValidateInstructions(nint address, ReadOnlySpan<byte> expected, Func<nint, byte> read)
    {
        for (int i = 0; i < expected.Length; ++i)
            if (read(address + i) != expected[i])
                throw new InvalidOperationException($"Executable instructions changed at 0x{address + i:X}");
    }

    public static void WriteByte(nint address, byte value)
    {
        if (VirtualProtect(address, 1, PageExecuteReadWrite, out var originalProtection) == 0)
            throw Win32Failure("change executable memory protection");

        Exception? writeFailure = null;
        try
        {
            Marshal.WriteByte(address, value);
            if (FlushInstructionCache(CurrentProcessPseudoHandle, address, 1) == 0)
                throw Win32Failure("flush the instruction cache");
        }
        catch (Exception ex)
        {
            writeFailure = ex;
        }

        Exception? restoreFailure = null;
        for (var attempt = 0; attempt < PermissionRestoreAttempts; attempt++)
        {
            if (VirtualProtect(address, 1, originalProtection, out _) != 0)
            {
                restoreFailure = null;
                break;
            }

            restoreFailure = Win32Failure("restore executable memory protection");
        }

        if (writeFailure is not null && restoreFailure is not null)
            throw new AggregateException(writeFailure, restoreFailure);
        if (restoreFailure is not null)
            throw restoreFailure;
        if (writeFailure is not null)
            ExceptionDispatchInfo.Capture(writeFailure).Throw();
    }

    private static Win32Exception Win32Failure(string operation)
        => new(Marshal.GetLastWin32Error(), $"Could not {operation}");

    [LibraryImport("kernel32.dll")]
    private static partial nint RtlLookupFunctionEntry(ulong controlPc, out ulong imageBase, nint historyTable);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int VirtualProtect(nint address, nuint size, uint newProtection, out uint oldProtection);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int FlushInstructionCache(nint process, nint address, nuint size);
}
