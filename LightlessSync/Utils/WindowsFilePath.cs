using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LightlessSync.Utils;

internal static partial class WindowsFilePath
{
    internal enum AttributeAccess : uint
    {
        Read = 0x80,
        Write = 0x100,
    }

    private const uint OpenReparsePoint = 0x00200000;

    /// <summary> Opens an existing file for attribute access while sharing reads, writes and deletion. </summary>
    [SupportedOSPlatform("windows")]
    internal static SafeFileHandle OpenAttributeHandle(string path, AttributeAccess access, bool openReparsePoint = false)
        => OpenExisting(path, (uint)access, FileShare.ReadWrite | FileShare.Delete, openReparsePoint ? OpenReparsePoint : 0);

    [SupportedOSPlatform("windows")]
    internal static SafeFileHandle OpenExisting(string path, uint access, FileShare share, uint flags)
        => CreateFile(EnsureExtendedPrefix(Path.GetFullPath(path)), access, share, 0, FileMode.Open, flags, 0);

    [SupportedOSPlatform("windows")]
    internal static SafeFileHandle OpenForRename(string path)
    {
        const uint readAndDelete = 0x80010000;
        var handle = OpenExisting(path, readAndDelete, FileShare.Read, OpenReparsePoint);
        if (!handle.IsInvalid)
            return handle;

        int error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw CreateIOException(path, error);
    }

    internal static byte[] CreateRenameInfo(string path)
    {
        var name = MemoryMarshal.AsBytes(EnsureExtendedPrefix(Path.GetFullPath(path)).AsSpan());
        int nameOffset = 2 * IntPtr.Size + sizeof(uint);
        // FILE_RENAME_INFO starts with zero for ReplaceIfExists, followed by an aligned null directory handle.
        byte[] buffer = new byte[nameOffset + name.Length + sizeof(char)];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(nameOffset - sizeof(uint)), name.Length);
        name.CopyTo(buffer.AsSpan(nameOffset));
        return buffer;
    }

    [SupportedOSPlatform("windows")]
    internal static int RenameWithoutReplacing(SafeFileHandle handle, ReadOnlySpan<byte> renameInfo)
    {
        const int fileRenameInfo = 3;
        return SetFileInformationByHandle(handle, fileRenameInfo, renameInfo, renameInfo.Length) ? 0 : Marshal.GetLastPInvokeError();
    }

    [SupportedOSPlatform("windows")]
    internal static bool TryDeleteRenamedFile(SafeFileHandle handle)
    {
        const int fileDispositionInformationEx = 64;
        const uint delete = 0x01;
        const uint posixSemantics = 0x02;
        const uint ignoreReadOnly = 0x10;
        uint flags = delete | posixSemantics | ignoreReadOnly;
        // Wine 9 supports this NT operation even though its Win32 wrapper rejects the extended class.
        return NtSetInformationFile(handle, out _, in flags, sizeof(uint), fileDispositionInformationEx) == 0;
    }

    internal static IOException CreateIOException(string path, int error)
        => new($"{new Win32Exception(error).Message} '{path}'", unchecked((int)0x80070000) | error);

    /// <summary> Adds a Windows extended prefix when a full path needs one for native file APIs. </summary>
    internal static string EnsureExtendedPrefix(string fullPath)
    {
        if ((fullPath.Length < 260 && !fullPath.EndsWith(' ') && !fullPath.EndsWith('.'))
            || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal)
            || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal)
            || fullPath.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fullPath[2..]
            : @"\\?\" + fullPath;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string path, uint access, FileShare share, nint security,
        FileMode disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ReadOnlySpan<byte> info, int size);

    [LibraryImport("ntdll.dll")]
    private static partial int NtSetInformationFile(SafeFileHandle handle, out IoStatusBlock status, in uint flags,
        uint size, int informationClass);

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public nint Status;
        public nuint Information;
    }
}
