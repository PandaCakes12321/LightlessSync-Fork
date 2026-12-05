using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LightlessSync.Utils;

internal static partial class FileTimestamps
{
    /// <summary> Sets file times with one attribute handle on Windows, including Wine. </summary>
    /// <remarks> The creation and write times may be local or UTC, matching the FileInfo setters. </remarks>
    internal static void Set(string path, DateTime creationTime, DateTime lastAccessTimeUtc, DateTime lastWriteTime)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetCreationTime(path, creationTime);
            File.SetLastAccessTimeUtc(path, lastAccessTimeUtc);
            File.SetLastWriteTime(path, lastWriteTime);
            return;
        }

        long creation = creationTime.ToFileTimeUtc();
        long access = lastAccessTimeUtc.ToFileTimeUtc();
        long write = lastWriteTime.ToFileTimeUtc();

        using var handle = WindowsFilePath.OpenAttributeHandle(path, WindowsFilePath.AttributeAccess.Write, openReparsePoint: true);
        if (handle.IsInvalid)
        {
            throw new IOException("Could not open file timestamps.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        if (!SetFileTime(handle, in creation, in access, in write))
        {
            throw new IOException("Could not set file timestamps.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileTime(SafeFileHandle handle, in long creation, in long access, in long write);
}
