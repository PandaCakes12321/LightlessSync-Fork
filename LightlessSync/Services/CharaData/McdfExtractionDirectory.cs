using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Buffers.Binary;
using System.Globalization;

namespace LightlessSync.Services.CharaData;

internal sealed class McdfExtractionDirectory : IDisposable
{
    private const char DirectoryPrefix = 'm';
    private const string FileExtension = ".tmp";
    private const string OwnershipMarker = ".lightless-mcdf";
    private const int OwnershipMarkerSize = sizeof(int) + sizeof(long);
    private readonly ILogger _logger;
    private bool _collectionOwnsFiles;

    internal McdfExtractionDirectory(string cacheFolder, ILogger logger)
    {
        DirectoryPath = Directory.CreateDirectory(Path.Combine(cacheFolder, $"{DirectoryPrefix}{Guid.NewGuid():N}")).FullName;
        _logger = logger;
        Span<byte> owner = stackalloc byte[OwnershipMarkerSize];
        BinaryPrimitives.WriteInt32LittleEndian(owner, HostProcessIdentity.Current.Id);
        BinaryPrimitives.WriteInt64LittleEndian(owner[sizeof(int)..], HostProcessIdentity.Current.StartedAtUtc.Ticks);
        using var marker = new FileStream(Path.Combine(DirectoryPath, OwnershipMarker), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, bufferSize: 1);
        marker.Write(owner);
    }

    internal string DirectoryPath { get; }

    internal string GetFilePath(int index)
        => Path.Combine(DirectoryPath, index.ToString("x", CultureInfo.InvariantCulture) + FileExtension);

    internal void TransferToCollection()
    {
        _collectionOwnsFiles = true;
    }

    public void Dispose()
    {
        if (!_collectionOwnsFiles)
            TryDelete(DirectoryPath, _logger);
    }

    internal static void ReclaimAbandoned(string cacheFolder, ILogger logger, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(cacheFolder) || !Directory.Exists(cacheFolder))
            return;

        try
        {
            foreach (string path in Directory.EnumerateDirectories(Path.GetFullPath(cacheFolder), $"{DirectoryPrefix}*"))
            {
                token.ThrowIfCancellationRequested();
                TryDelete(path, logger, abandonedOnly: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            logger.LogWarning(ex, "Could not scan for abandoned MCDF extractions in {Path}", cacheFolder);
        }
    }

    internal static bool TryDelete(string path, ILogger logger, bool abandonedOnly = false)
    {
        try
        {
            string name = Path.GetFileName(path);
            if (!Path.IsPathFullyQualified(path) || name.Length != 33 || name[0] != DirectoryPrefix
                || !Guid.TryParseExact(name.AsSpan(1), "N", out _))
            {
                return true;
            }

            var directory = new DirectoryInfo(path);
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            {
                logger.LogWarning("Ignoring invalid MCDF extraction directory {Path}", path);
                return true;
            }
            string marker = Path.Combine(path, OwnershipMarker);
            if ((File.GetAttributes(marker) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || !TryReadOwner(marker, out HostProcessIdentity owner))
            {
                logger.LogWarning("Ignoring unowned MCDF extraction directory {Path}", path);
                return true;
            }
            if ((abandonedOnly || !owner.IsCurrent) && owner.IsRunning())
                return false;

            bool hasOtherContents = false;
            foreach (FileSystemInfo entry in directory.EnumerateFileSystemInfos())
            {
                if (string.Equals(entry.Name, OwnershipMarker, StringComparison.Ordinal))
                    continue;

                if (entry is FileInfo file && file.Extension.Equals(FileExtension, StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(Path.GetFileNameWithoutExtension(file.Name), NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out int index) && index >= 0)
                {
                    file.Delete();
                }
                else
                {
                    hasOtherContents = true;
                }
            }

            if (hasOtherContents)
                return false;

            File.Delete(marker);
            directory.Delete();
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            logger.LogWarning(ex, "Could not remove MCDF extraction directory {Path}", path);
            return false;
        }
    }

    private static bool TryReadOwner(string marker, out HostProcessIdentity owner)
    {
        owner = default;
        using var stream = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: 1);
        if (stream.Length != OwnershipMarkerSize)
            return false;

        Span<byte> contents = stackalloc byte[OwnershipMarkerSize];
        stream.ReadExactly(contents);
        int id = BinaryPrimitives.ReadInt32LittleEndian(contents);
        long startTicks = BinaryPrimitives.ReadInt64LittleEndian(contents[sizeof(int)..]);
        if (id <= 0 || startTicks < 0 || startTicks > DateTime.MaxValue.Ticks)
            return false;

        owner = new(id, new DateTime(startTicks, DateTimeKind.Utc));
        return true;
    }
}
