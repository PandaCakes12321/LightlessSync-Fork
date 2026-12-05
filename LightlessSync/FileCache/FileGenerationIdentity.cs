using LightlessSync.Utils;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace LightlessSync.FileCache;

internal sealed record FileGenerationIdentity(
    ulong VolumeSerialNumber,
    ulong FileIdLow,
    ulong FileIdHigh,
    long ChangeTime)
{
    public bool IsValid
        => VolumeSerialNumber != 0
            && (FileIdLow != 0 || FileIdHigh != 0)
            && ChangeTime > 0;
}

internal readonly record struct FileGenerationSnapshot(
    FileGenerationIdentity? Identity,
    long LastModifiedTicks,
    long Length)
{
    public static FileGenerationSnapshot Read(SafeFileHandle handle)
        => FileGenerationIdentityReader.TryRead(handle, out var snapshot) ? snapshot : ReadMetadata(handle);

    public static FileGenerationSnapshot Read(string path, bool preferAttributeAccess = false)
        => FileGenerationIdentityReader.TryRead(path, out var snapshot, preferAttributeAccess: preferAttributeAccess)
            ? snapshot : ReadMetadata(new FileInfo(path));

    public static FileGenerationSnapshot ReadMetadata(SafeFileHandle handle)
        => new(null, File.GetLastWriteTimeUtc(handle).Ticks, RandomAccess.GetLength(handle));

    public static FileGenerationSnapshot ReadMetadata(FileInfo file)
    {
        if ((file.Attributes & FileAttributes.ReparsePoint) == 0)
            return new(null, file.LastWriteTimeUtc.Ticks, file.Length);

        using var target = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return ReadMetadata(target);
    }

    public bool IsCurrent(string path, bool preferAttributeAccess = false)
    {
        var found = Identity is null
            ? FileCacheHashService.TryReadFileMetadata(new FileInfo(path), out var current)
            : FileGenerationIdentityReader.TryRead(path, out current, Identity, preferAttributeAccess);
        return found && this == current;
    }

    public bool IsCurrent(SafeFileHandle handle)
        => Identity is null
            ? this == ReadMetadata(handle)
            : FileGenerationIdentityReader.TryRead(handle, out var current, Identity) && this == current;
}

internal static partial class FileGenerationIdentityReader
{
    private enum FileInfoByHandleClass
    {
        Basic = 0,
        Standard = 1,
        Id = 18,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    public static bool TryRead(string filePath, out FileGenerationSnapshot snapshot,
        FileGenerationIdentity? previousIdentity = null, bool preferAttributeAccess = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            snapshot = default;
            return false;
        }

        try
        {
            if (preferAttributeAccess)
            {
                using var attributes = WindowsFilePath.OpenAttributeHandle(filePath, WindowsFilePath.AttributeAccess.Read);
                if (TryRead(attributes, out snapshot, previousIdentity))
                    return true;
            }

            using var handle = File.OpenHandle(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.SequentialScan);
            return TryRead(handle, out snapshot, previousIdentity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            snapshot = default;
            return false;
        }
    }

    public static bool TryRead(SafeFileHandle handle, out FileGenerationSnapshot snapshot, FileGenerationIdentity? previousIdentity = null)
    {
        snapshot = default;
        try
        {
            if (!OperatingSystem.IsWindows() || handle.IsInvalid
                || !GetFileBasicInfo(handle, FileInfoByHandleClass.Basic, out var basic, (uint)Marshal.SizeOf<FileBasicInfo>())
                || !GetFileStandardInfo(handle, FileInfoByHandleClass.Standard, out var standard, (uint)Marshal.SizeOf<FileStandardInfo>())
                || !GetFileIdInfo(handle, FileInfoByHandleClass.Id, out var id, (uint)Marshal.SizeOf<FileIdInfo>()))
            {
                return false;
            }

            FileGenerationIdentity identity = previousIdentity is not null
                && previousIdentity.VolumeSerialNumber == id.VolumeSerialNumber
                && previousIdentity.FileIdLow == id.FileIdLow
                && previousIdentity.FileIdHigh == id.FileIdHigh
                && previousIdentity.ChangeTime == basic.ChangeTime
                    ? previousIdentity
                    : new FileGenerationIdentity(id.VolumeSerialNumber, id.FileIdLow, id.FileIdHigh, basic.ChangeTime);
            if (!identity.IsValid || standard.EndOfFile < 0)
            {
                return false;
            }

            snapshot = new FileGenerationSnapshot(
                identity,
                DateTime.FromFileTimeUtc(basic.LastWriteTime).Ticks,
                standard.EndOfFile);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileBasicInfo(
        SafeFileHandle handle,
        FileInfoByHandleClass fileInformationClass,
        out FileBasicInfo fileInformation,
        uint bufferSize);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileStandardInfo(
        SafeFileHandle handle,
        FileInfoByHandleClass fileInformationClass,
        out FileStandardInfo fileInformation,
        uint bufferSize);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileIdInfo(
        SafeFileHandle handle,
        FileInfoByHandleClass fileInformationClass,
        out FileIdInfo fileInformation,
        uint bufferSize);
}
