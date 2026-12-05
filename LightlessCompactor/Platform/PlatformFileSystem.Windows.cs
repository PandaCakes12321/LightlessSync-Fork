using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LightlessSync.Platform
{
    public sealed unsafe partial class PlatformFileSystem
    {
        private static SafeFileHandle OpenWindowsPath(string path)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Windows filesystem queries require Windows");
            string fullPath = RequireAbsolutePath(path);
            if (fullPath.Length >= 260 && !fullPath.StartsWith(@"\\?\", StringComparison.Ordinal)
                && !fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                fullPath = fullPath.StartsWith(@"\\", StringComparison.Ordinal)
                    ? @"\\?\UNC\" + fullPath[2..]
                    : @"\\?\" + fullPath;
            }

            SafeFileHandle handle = CreateFile(fullPath, 0, (uint)(FileShare.Read | FileShare.Write | FileShare.Delete),
                0, 3, 0x02000000, 0);
            if (!handle.IsInvalid)
                return handle;
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(error);
        }

        private static FilesystemType ReadWindowsType(SafeFileHandle handle)
        {
            WindowsFileSystemAttributes attributes = default;
            IoStatusBlock ioStatus = default;
            CheckVolumeQuery(NtQueryVolumeInformationFile(handle, &ioStatus, &attributes,
                (uint)sizeof(WindowsFileSystemAttributes), FileSystemInformationClass.Attributes));
            uint length = attributes.NameLength;
            if (length == 0 || length > 128 || (length & 1) != 0 || ioStatus.Information < 12 + length)
                throw new IOException("Filesystem query returned an invalid name");
            ReadOnlySpan<char> name = new(attributes.Name, (int)length / sizeof(char));
            return name.Equals("NTFS", StringComparison.OrdinalIgnoreCase) ? FilesystemType.NTFS : ParseType(name.ToString());
        }

        private static long? ReadWindowsFileSize(SafeFileHandle handle)
        {
            WindowsFileSystemSize volume = default;
            IoStatusBlock ioStatus = default;
            CheckVolumeQuery(NtQueryVolumeInformationFile(handle, &ioStatus, &volume,
                (uint)sizeof(WindowsFileSystemSize), FileSystemInformationClass.Size));
            if (ioStatus.Information < (nuint)sizeof(WindowsFileSystemSize))
                throw new IOException("Filesystem query returned an incomplete allocation unit");
            int unit = checked((int)(volume.SectorsPerAllocationUnit * (long)volume.BytesPerSector));
            if (unit <= 0)
                return null;

            WindowsFileCompressionInfo compression = default;
            if (!GetFileInformationByHandleEx(handle, 8, &compression, (uint)sizeof(WindowsFileCompressionInfo)))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (compression.Size < 0)
                throw new IOException("Filesystem query returned a negative compressed size");

            return checked(((compression.Size + unit - 1) / unit) * unit);
        }

        private static void CheckVolumeQuery(int status)
        {
            if (status != 0)
                throw new IOException($"Filesystem query failed with NTSTATUS 0x{status:X8}");
        }

        private enum FileSystemInformationClass
        {
            Size = 3,
            Attributes = 5,
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowsFileSystemAttributes
        {
            public uint Attributes;
            public int MaximumComponentNameLength;
            public uint NameLength;
            public fixed char Name[64];
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowsFileSystemSize
        {
            public long TotalAllocationUnits;
            public long AvailableAllocationUnits;
            public uint SectorsPerAllocationUnit;
            public uint BytesPerSector;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowsFileCompressionInfo
        {
            public long Size;
            public ushort Format;
            public byte CompressionUnitShift;
            public byte ChunkShift;
            public byte ClusterShift;
            public fixed byte Reserved[3];
        }

        [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial SafeFileHandle CreateFile(string path, uint access, uint sharing, nint securityAttributes,
            uint creationDisposition, uint flags, nint templateFile);

        [LibraryImport("ntdll.dll")]
        private static partial int NtQueryVolumeInformationFile(SafeFileHandle handle, IoStatusBlock* ioStatus,
            void* information, uint length, FileSystemInformationClass informationClass);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
            void* information, uint length);
    }
}
