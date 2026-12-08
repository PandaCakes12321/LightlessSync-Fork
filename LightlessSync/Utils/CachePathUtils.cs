using LightlessSync.FileCache;
using LightlessSync.Platform;
using Microsoft.Win32.SafeHandles;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LightlessSync.Utils;

public static partial class CachePathUtils
{
    internal static StringComparison LocalPathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    internal static StringComparer LocalPathComparer { get; } = StringComparer.FromComparison(LocalPathComparison);

    internal static string ResolveDirectory(string path, IPlatformPaths paths, IUnixCommandRunner commands)
    {
        if (!paths.SupportsUnix)
        {
            if (!TryResolvePath(path, out string canonical))
                throw new IOException("Could not resolve directory path");
            return canonical;
        }

        if (paths.ResolveUnixDirectory(path) is { } resolvedDirectory)
            return resolvedDirectory;

        UnixCommandResult result = commands.Run("/bin/sh",
            ["-c", "cd -P \"$1\" || exit\nprintf '%s\\000' \"$PWD\"", "lightless-realpath", paths.ToUnixPath(path)],
            timeout: TimeSpan.FromSeconds(5));
        result.EnsureSuccess();
        string resolved = result.StandardOutput;
        if (resolved.Length < 2 || resolved[0] != '/' || resolved[^1] != '\0'
            || resolved.AsSpan(0, resolved.Length - 1).Contains('\0'))
            throw new IOException("Invalid canonical directory path");
        return resolved[..^1];
    }

    internal static bool AreCanonicalPathsOverlapping(string first, string second, bool unix)
    {
        StringComparison comparison = unix ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        char separator = unix ? '/' : Path.DirectorySeparatorChar;
        return IsPathUnderCore(first, second, comparison, separator)
            || IsPathUnderCore(second, first, comparison, separator);
    }

    internal static bool IsDirectoryWritable(string path)
    {
        try
        {
            using FileStream probe = new(Path.Combine(path, Path.GetRandomFileName()),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool IsCacheManagedPath(string? path, string? cacheFolder)
        => IsPathUnder(path, cacheFolder);

    public static bool IsCacheMutationAllowed(
        string? path,
        string? cacheFolder,
        string? disallowedRoot)
    {
        if (!TryResolveMutationPath(path, cacheFolder, out _, out var resolvedCacheFolder))
        {
            // not inside lightless cache directory
            return false;
        }

        if (string.IsNullOrWhiteSpace(disallowedRoot))
        {
            // no penumbra dir configured
            return true;
        }

        if (!TryResolvePath(disallowedRoot, out string resolvedDisallowedRoot))
            return false;

        return !IsPathUnder(resolvedCacheFolder, resolvedDisallowedRoot)
            && !IsPathUnder(resolvedDisallowedRoot, resolvedCacheFolder);
    }

    public static bool TryResolveMutationPath(
        string? path,
        string? cacheFolder,
        out string resolvedPath,
        out string resolvedCacheFolder)
    {
        resolvedPath = string.Empty;
        resolvedCacheFolder = string.Empty;

        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(cacheFolder))
        {
            return false;
        }

        try
        {
            var normalizedPath = NormalizePath(path);
            var normalizedCacheFolder = NormalizePath(cacheFolder);
            if (!IsPathUnderCore(normalizedPath, normalizedCacheFolder))
            {
                return false;
            }

            if (HasReparsePointUnderRoot(normalizedPath, normalizedCacheFolder))
            {
                return false;
            }

            if (!TryGetResolvedPath(normalizedPath, out string candidatePath))
            {
                return false;
            }

            if (!TryGetResolvedPath(normalizedCacheFolder, out string candidateRoot))
            {
                return false;
            }

            if (!IsPathUnderCore(candidatePath, candidateRoot)) return false;
            resolvedPath = candidatePath;
            resolvedCacheFolder = candidateRoot;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool TryResolvePath(string? path, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return TryGetResolvedPath(NormalizePath(path), out resolvedPath);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool IsPathUnder(string? path, string? directory)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        try
        {
            string fullPath = Path.TrimEndingDirectorySeparator(NormalizePath(path));
            string fullDirectory = Path.TrimEndingDirectorySeparator(NormalizePath(directory));
            return IsPathUnderCore(fullPath, fullDirectory);
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizePath(string path)
        => Path.GetFullPath(path)
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

    private static bool IsPathUnderCore(string fullPath, string fullDirectory)
        => IsPathUnderCore(fullPath, fullDirectory, LocalPathComparison, Path.DirectorySeparatorChar);

    private static bool IsPathUnderCore(string fullPath, string fullDirectory, StringComparison comparison, char separator)
    {
        ReadOnlySpan<char> path = fullPath.AsSpan().TrimEnd(separator);
        ReadOnlySpan<char> directory = fullDirectory.AsSpan().TrimEnd(separator);
        return path.Equals(directory, comparison)
            || (path.Length > directory.Length && path[directory.Length] == separator && path.StartsWith(directory, comparison));
    }

    private static bool HasReparsePointUnderRoot(string fullPath, string fullRoot)
    {
        if (!IsPathUnderCore(fullPath, fullRoot))
        {
            return true;
        }

        var relativePath = Path.GetRelativePath(fullRoot, fullPath);
        if (string.Equals(relativePath, ".", StringComparison.Ordinal))
        {
            return false;
        }

        var segments = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        var current = fullRoot;
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
                catch (FileNotFoundException) { break; }
                catch (DirectoryNotFoundException) { break; }
                continue;
            }
            uint attributes = GetFileAttributesW(WindowsFilePath.EnsureExtendedPrefix(current));
            if (attributes == uint.MaxValue)
            {
                if (Marshal.GetLastPInvokeError() is ErrorFileNotFound or ErrorPathNotFound)
                {
                    break;
                }
                return true;
            }

            if ((attributes & (uint)FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetResolvedPath(string fullPath, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (TryGetFinalPath(fullPath, out resolvedPath))
        {
            return true;
        }

        return TryResolveFromNearestExistingAncestor(fullPath, out resolvedPath);
    }

    private static bool TryResolveFromNearestExistingAncestor(string fullPath, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        string current = Path.TrimEndingDirectorySeparator(fullPath);
        if (string.IsNullOrWhiteSpace(current))
        {
            return false;
        }

        var pendingSegments = new Stack<string>();
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (TryGetFinalPath(current, out var resolvedAncestor))
            {
                var combinedPath = resolvedAncestor;
                while (pendingSegments.Count > 0)
                {
                    combinedPath = Path.Combine(combinedPath, pendingSegments.Pop());
                }

                resolvedPath = NormalizePath(combinedPath);
                return true;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            var leaf = Path.GetFileName(current);
            if (!string.IsNullOrWhiteSpace(leaf))
            {
                pendingSegments.Push(leaf);
            }

            current = parent;
        }

        return false;
    }

    private static unsafe bool TryGetFinalPath(string fullPath, out string finalPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            finalPath = PlatformPaths.ResolveExistingUnixPath(fullPath) ?? string.Empty;
            return finalPath.Length != 0;
        }

        finalPath = string.Empty;
        using var handle = WindowsFilePath.OpenExisting(fullPath, FileReadAttributes, SharedFileAccess, FileFlagBackupSemantics);
        if (handle.IsInvalid)
        {
            return false;
        }

        Span<char> buffer = stackalloc char[512];
        char[]? rented = null;
        try
        {
            uint length;
            while (true)
            {
                fixed (char* destination = buffer)
                    length = GetFinalPathNameByHandleW(handle, destination, (uint)buffer.Length, 0);
                if (length == 0)
                    return false;
                if (length < buffer.Length)
                    break;

                char[] replacement = ArrayPool<char>.Shared.Rent(checked((int)length));
                if (rented is not null)
                    ArrayPool<char>.Shared.Return(rented);
                rented = replacement;
                buffer = rented;
            }

            ReadOnlySpan<char> path = buffer[..(int)length];
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                finalPath = NormalizePath(string.Concat(@"\\", path[8..]));
            else
                finalPath = NormalizePath(new string(path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) ? path[4..] : path));
            return true;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    internal static async Task<string?> ReplaceStagedFileAsync(string stagingPath, string destinationPath,
        int attempts, TimeSpan retryDelay, CancellationToken token, bool clearReadOnly = false,
        FileGenerationSnapshot? expectedDestination = null, Func<SafeFileHandle, bool>? validateStage = null)
    {
        bool isWindows = OperatingSystem.IsWindows();
        bool retryAfterProbe = true;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (expectedDestination is not { } expected)
                {
                    File.Move(stagingPath, destinationPath, overwrite: true);
                    return null;
                }

                if (!isWindows)
                    throw new PlatformNotSupportedException("Verified file replacement requires Windows file handles.");
                return ReplaceVerifiedStagedFile(stagingPath, destinationPath, expected, validateStage);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                int error = ex.HResult & 0xFFFF;
                if (error == ErrorAccessDenied && isWindows)
                {
                    token.ThrowIfCancellationRequested();
                    if (clearReadOnly && expectedDestination is null)
                    {
                        clearReadOnly = false;
                        if (TryClearReadOnly(destinationPath))
                            continue;
                    }

                    int destinationError = ProbeDeleteAccess(destinationPath,
                        expectedDestination is null ? FileShare.None : FileShare.Read);
                    if (destinationError is not (0 or ErrorFileNotFound or ErrorPathNotFound or ErrorSharingViolation or ErrorLockViolation))
                        throw;
                    int sourceError = ProbeDeleteAccess(stagingPath);
                    if (sourceError is not (0 or ErrorSharingViolation or ErrorLockViolation))
                        throw;

                    if (sourceError == 0 && destinationError is 0 or ErrorFileNotFound or ErrorPathNotFound)
                    {
                        if (!retryAfterProbe)
                            throw;
                        retryAfterProbe = false;
                        continue;
                    }
                }
                else if (error is not (ErrorSharingViolation or ErrorLockViolation))
                {
                    throw;
                }

                if (--attempts <= 0)
                    throw;

                await Task.Delay(retryDelay, token).ConfigureAwait(false);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? ReplaceVerifiedStagedFile(string stagingPath, string destinationPath,
        FileGenerationSnapshot expected, Func<SafeFileHandle, bool>? validateStage)
    {
        using var staged = WindowsFilePath.OpenForRename(stagingPath);
        if ((File.GetAttributes(staged) & FileAttributes.ReparsePoint) != 0 || validateStage?.Invoke(staged) == false)
            throw new IOException($"The staged file is invalid at '{stagingPath}'.");

        using var original = WindowsFilePath.OpenForRename(destinationPath);
        if ((File.GetAttributes(original) & FileAttributes.ReparsePoint) != 0 || !expected.IsCurrent(original))
            throw new IOException("The source changed before the replacement was published.");

        string backupPath = $"{destinationPath}.{Guid.NewGuid():N}.bak";
        var destinationRename = WindowsFilePath.CreateRenameInfo(destinationPath);
        int backupError = WindowsFilePath.RenameWithoutReplacing(original, WindowsFilePath.CreateRenameInfo(backupPath));
        if (backupError != 0)
            throw WindowsFilePath.CreateIOException(backupPath, backupError);

        int publishError = WindowsFilePath.RenameWithoutReplacing(staged, destinationRename);
        if (publishError != 0)
        {
            int restoreError = WindowsFilePath.RenameWithoutReplacing(original, destinationRename);
            var failure = WindowsFilePath.CreateIOException(destinationPath, publishError);
            if (restoreError == 0)
                throw new IOException($"Could not publish '{destinationPath}'. The original was restored.", failure);

            throw new IOException($"Could not publish '{destinationPath}'. The original is saved at '{backupPath}'.",
                new AggregateException(failure, WindowsFilePath.CreateIOException(destinationPath, restoreError)));
        }

        return WindowsFilePath.TryDeleteRenamedFile(original) ? null : backupPath;
    }

    [SupportedOSPlatform("windows")]
    private static int ProbeDeleteAccess(string path, FileShare share = FileShare.None)
    {
        const uint deleteAccess = 0x00010000;
        using var handle = WindowsFilePath.OpenExisting(path, deleteAccess, share, SecuritySqosPresent);
        return handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
    }

    private static bool TryClearReadOnly(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReadOnly | FileAttributes.Directory)) != FileAttributes.ReadOnly)
                return false;
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static SafeFileHandle? OpenExistingForRead(string path)
        => OpenExistingForRead(path, out _);

    internal static SafeFileHandle? OpenExistingForRead(string path, out bool missing)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var existing = File.OpenHandle(path, FileMode.Open, FileAccess.Read, SharedFileAccess);
                missing = false;
                return existing;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                missing = true;
                return null;
            }
        }

        const uint genericRead = 0x80000000;
        var handle = WindowsFilePath.OpenExisting(path, genericRead, SharedFileAccess, SecuritySqosPresent);
        if (!handle.IsInvalid)
        {
            missing = false;
            return handle;
        }

        missing = Marshal.GetLastPInvokeError() is ErrorFileNotFound or ErrorPathNotFound;
        handle.Dispose();
        return null;
    }

    private const uint FileReadAttributes = 0x0080;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const FileShare SharedFileAccess = FileShare.ReadWrite | FileShare.Delete;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint SecuritySqosPresent = 0x00100000;

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFileAttributesW(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern unsafe uint GetFinalPathNameByHandleW(
        SafeFileHandle fileHandle,
        char* filePath,
        uint filePathSize,
        uint flags);
}
