using Microsoft.Win32.SafeHandles;
using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace LightlessSync.Platform
{
    public sealed unsafe partial class PlatformPaths
    {
        private static readonly UTF8Encoding UnixPathEncoding = new(false, true);
        private const int WineFileUnixNameInformation = 1000;
        private const int StatusBufferOverflow = unchecked((int)0x80000005);
        private const int StatusInvalidInfoClass = unchecked((int)0xC0000003);

        /// <inheritdoc />
        public string? ResolveUnixDirectory(string processPath)
        {
            ValidatePath(processPath);
            RequireUnix();
            if (!Path.IsPathFullyQualified(processPath))
                throw new ArgumentException("An absolute process path is required", nameof(processPath));
            if (!Directory.Exists(processPath))
                throw new DirectoryNotFoundException($"Directory is unavailable: {processPath}");

            if (IsWine)
                return ResolveWineDirectory(Path.GetFullPath(processPath));

            return ResolveExistingUnixPath(processPath)
                ?? throw new DirectoryNotFoundException($"Directory is unavailable: {processPath}");
        }

        public static string? ResolveExistingUnixPath(string path)
        {
            ValidatePath(path);
            _ = UnixPathEncoding.GetByteCount(path);
            nint result = RealPath(path, 0);
            if (result == 0)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == 2 && new FileInfo(path).LinkTarget is null)
                    return null;
                throw new IOException("Could not resolve the Unix path", new Win32Exception(error));
            }
            try
            {
                return ValidateUnixDirectory(UnixPathEncoding.GetString(
                    MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)result)));
            }
            finally
            {
                Free(result);
            }
        }

        private static string? ResolveWineDirectory(string path)
        {
            using SafeFileHandle handle = OpenDirectory(path, 0x80, (uint)(FileShare.ReadWrite | FileShare.Delete),
                0, 3, 0x02000000, 0);
            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            Span<byte> buffer = stackalloc byte[512];
            byte[]? rented = null;
            try
            {
                while (true)
                {
                    int status;
                    IoStatusBlock io;
                    fixed (byte* destination = buffer)
                        status = NtQueryInformationFile(handle, out io, destination, (uint)buffer.Length, WineFileUnixNameInformation);
                    // Wine 9/10 do not expose the physical name query, keep their existing strict resolver.
                    if (status == StatusInvalidInfoClass)
                        return null;
                    if (status == StatusBufferOverflow)
                    {
                        uint length = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
                        if (io.Information != sizeof(uint) || length > int.MaxValue - sizeof(uint)
                            || length <= buffer.Length - sizeof(uint))
                            throw new IOException("Wine returned an invalid directory name length");
                        int required = sizeof(uint) + (int)length;
                        byte[] replacement = ArrayPool<byte>.Shared.Rent(required);
                        if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
                        buffer = rented = replacement;
                        continue;
                    }
                    if (status != 0)
                        throw new IOException($"Wine directory query failed with NTSTATUS 0x{status:X8}");

                    ReadOnlySpan<byte> name = ReadWineDirectoryName(buffer, io.Information);
                    fixed (byte* source = name)
                        return ValidateUnixDirectory(DecodeUnixPath(source, name.Length));
                }
            }
            finally
            {
                if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
            }
        }

        internal static ReadOnlySpan<byte> ReadWineDirectoryName(ReadOnlySpan<byte> buffer, nuint bytesReturned)
        {
            if (bytesReturned < sizeof(uint) || bytesReturned > (nuint)buffer.Length)
                throw new IOException("Wine returned an invalid directory name buffer");
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            if (length == 0 || length > bytesReturned - sizeof(uint))
                throw new IOException("Wine returned an invalid directory name length");
            return buffer.Slice(sizeof(uint), checked((int)length));
        }

        internal static string ValidateUnixDirectory(string path)
        {
            if (path.Length == 0 || path[0] != '/' || path.StartsWith("//", StringComparison.Ordinal) || path.Contains('\0'))
                throw new IOException("Invalid canonical directory path");
            return path.Length > 1 ? path.TrimEnd('/') : path;
        }

        [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial SafeFileHandle OpenDirectory(string path, uint access, uint sharing, nint securityAttributes,
            uint creationDisposition, uint flags, nint templateFile);

        [LibraryImport("ntdll.dll")]
        private static partial int NtQueryInformationFile(SafeFileHandle handle, out IoStatusBlock ioStatus,
            void* information, uint length, int informationClass);

        [LibraryImport("libc", EntryPoint = "realpath", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial nint RealPath(string path, nint resolved);

        [LibraryImport("libc", EntryPoint = "free")]
        private static partial void Free(nint allocation);
    }
}
