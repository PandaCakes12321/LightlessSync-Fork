using Microsoft.Win32.SafeHandles;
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
        => CreateFile(EnsureExtendedPrefix(Path.GetFullPath(path)), access, FileShare.ReadWrite | FileShare.Delete, 0,
            FileMode.Open, openReparsePoint ? OpenReparsePoint : 0, 0);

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
    private static partial SafeFileHandle CreateFile(string path, AttributeAccess access, FileShare share, nint security,
        FileMode disposition, uint flags, nint template);
}
