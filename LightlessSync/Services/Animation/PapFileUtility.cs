using System.Buffers;
using System.Buffers.Binary;

namespace LightlessSync.Services.Animation;

public static class PapFileUtility
{
    private const int TransientReadRetryCount = 4;
    private const int TransientReadRetryDelayMs = 150;
    private const int SharingViolationHResult = unchecked((int)0x80070020);
    private const int LockViolationHResult = unchecked((int)0x80070021);

    public static byte[]? ReadHavokBytesFromPap(string papPath)
        => TryReadHavokBytesFromPap(papPath, out var bytes, out _)
            ? bytes
            : null;

    public static bool TryReadHavokBytesFromPap(string papPath, out byte[]? havokBytes, out string failureReason)
        => TryReadHavokBytesFromPap(papPath, out havokBytes, out _, out failureReason);

    public static bool TryReadHavokBytesFromPap(string papPath, out byte[]? havokBytes, out PapFileLayout? papFileLayout, out string failureReason)
    {
        havokBytes = null;
        if (!TryReadHavokBufferFromPap(papPath, out PapHavokBuffer? buffer, out papFileLayout, out failureReason, pooled: false))
            return false;
        using (buffer)
            havokBytes = buffer!.Array;
        return true;
    }

    internal static bool TryReadHavokBufferFromPap(string papPath, out PapHavokBuffer? buffer,
        out PapFileLayout? papFileLayout, out string failureReason, bool pooled = true)
    {
        buffer = null;
        papFileLayout = null;
        failureReason = string.Empty;

        if (!TryOpenExistingPapReadStream(papPath, out var stream, out failureReason))
            return false;

        using (stream)
        {
            if (!TryReadPapLayout(stream, papPath, out var papLayout, out failureReason))
                return false;

            var sizeLong = (long)papLayout.FooterPosition - papLayout.HavokPosition;
            if (sizeLong <= 8 || sizeLong > AnimationGuardPolicy.MaximumPapBytes)
            {
                failureReason = $"Invalid HKX size {sizeLong}";
                return false;
            }

            stream.Position = papLayout.HavokPosition;
            using PapHavokBuffer bytes = pooled ? PapHavokBuffer.Rent((int)sizeLong) : PapHavokBuffer.Own(new byte[(int)sizeLong]);
            if (stream.ReadAtLeast(bytes.Memory.Span, (int)sizeLong, throwOnEndOfStream: false) != sizeLong)
            {
                failureReason = "HKX payload is truncated";
                return false;
            }

            buffer = bytes.Retain();
            papFileLayout = papLayout;
            return true;
        }
    }

    public static bool TryReadPapLayout(string papPath, out PapFileLayout papLayout, out string failureReason)
    {
        papLayout = null!;
        failureReason = string.Empty;

        if (!TryOpenExistingPapReadStream(papPath, out var stream, out failureReason))
            return false;

        using (stream)
            return TryReadPapLayout(stream, papPath, out papLayout, out failureReason);
    }

    private static bool TryReadPapLayout(
        Stream stream,
        string papPath,
        out PapFileLayout papLayout,
        out string failureReason)
    {
        papLayout = null!;
        failureReason = string.Empty;

        stream.Position = 0;
        Span<byte> bytes = stackalloc byte[PapFileHeader.Size];
        int read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        AnimationRejection? rejection = PapFileHeader.Read(bytes[..read], stream.Length, out PapFileHeader header);
        if (rejection != null)
        {
            failureReason = rejection.Reason;
            return false;
        }

        // find the highest Havok binding index referenced by any PAP entry
        var maxHavokBindingIndex = -1;
        Span<byte> entries = stackalloc byte[Math.Min(header.AnimationCount, 64) * PapFileHeader.EntrySize];
        int remainingEntries = header.AnimationCount;
        while (remainingEntries > 0)
        {
            int entryCount = Math.Min(remainingEntries, entries.Length / PapFileHeader.EntrySize);
            Span<byte> batch = entries[..(entryCount * PapFileHeader.EntrySize)];
            stream.ReadExactly(batch);
            for (int index = 0; index < entryCount; index++)
            {
                int offset = index * PapFileHeader.EntrySize + PapFileHeader.BindingIndexOffset;
                short havokIndex = BinaryPrimitives.ReadInt16LittleEndian(batch[offset..]);
                if (havokIndex > maxHavokBindingIndex)
                    maxHavokBindingIndex = havokIndex;
            }
            remainingEntries -= entryCount;
        }

        papLayout = new PapFileLayout(papPath, header.HavokOffset, header.FooterOffset, maxHavokBindingIndex)
        {
            SkeletonId = header.SkeletonId,
        };
        return true;
    }

    private static bool TryOpenExistingPapReadStream(string papPath, out FileStream stream, out string failureReason)
    {
        stream = null!;
        failureReason = string.Empty;

        if (string.IsNullOrWhiteSpace(papPath))
        {
            failureReason = "PAP path was empty";
            return false;
        }

        if (!File.Exists(papPath))
        {
            failureReason = "PAP file missing on disk";
            return false;
        }

        return TryOpenReadStreamWithRetry(papPath, out stream, out failureReason);
    }

    public static bool TryRewritePapWithHavokPayload(
        PapFileLayout sourcePapLayout,
        byte[] havokBytes,
        string outputPapPath,
        out string failureReason)
    {
        failureReason = string.Empty;

        if (sourcePapLayout is null)
        {
            failureReason = "PAP source layout was missing";
            return false;
        }

        if (havokBytes is not { Length: > 8 })
        {
            failureReason = "Rebuilt PAP HKX payload was empty";
            return false;
        }

        if (string.IsNullOrWhiteSpace(sourcePapLayout.SourcePath) || !File.Exists(sourcePapLayout.SourcePath))
        {
            failureReason = "PAP source file missing on disk";
            return false;
        }

        var havokPosition = sourcePapLayout.HavokPosition;
        var footerPosition = sourcePapLayout.FooterPosition;
        var footerMod = footerPosition % 4;
        string? pendingPath = null;

        try
        {
            string destination = Path.GetFullPath(outputPapPath);
            if (string.Equals(Path.GetFullPath(sourcePapLayout.SourcePath), destination, StringComparison.OrdinalIgnoreCase))
            {
                failureReason = "Rebuilt PAP must not replace its source file";
                return false;
            }
            string directory = Path.GetDirectoryName(destination)!;

            if (!TryOpenReadStreamWithRetry(sourcePapLayout.SourcePath, out var sourceStream, out failureReason))
                return false;

            using (sourceStream)
            {
                if (!TryReadPapLayout(sourceStream, sourcePapLayout.SourcePath, out var currentLayout, out failureReason))
                    return false;
                if (currentLayout != sourcePapLayout)
                {
                    failureReason = "PAP source layout changed before rebuilding";
                    return false;
                }

                long newFooterPosition = (long)havokPosition + havokBytes.Length;
                int padBytes = (int)((footerMod - newFooterPosition % 4 + 4) % 4);
                long timelinePosition = newFooterPosition + padBytes;
                if (timelinePosition + sourceStream.Length - footerPosition > AnimationGuardPolicy.MaximumPapBytes)
                {
                    failureReason = "Rebuilt PAP exceeds the validation byte budget";
                    return false;
                }

                sourceStream.Position = 0;

                Directory.CreateDirectory(directory);
                pendingPath = Path.Combine(directory, $".lightless-pap-{Guid.NewGuid():N}.tmp");
                using var outputStream = File.Open(pendingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var writer = new BinaryWriter(outputStream);

                CopyStreamRange(sourceStream, outputStream, havokPosition);
                writer.Write(havokBytes);

                for (var i = 0; i < padBytes; i++)
                    writer.Write((byte)0);

                sourceStream.Position = footerPosition;
                CopyStreamRange(sourceStream, outputStream, sourceStream.Length - footerPosition);
                writer.Flush();

                outputStream.Position = 22;
                writer.Write((int)timelinePosition);
                writer.Flush();
            }

            File.Move(pendingPath, destination, overwrite: true);
            pendingPath = null;
        }
        catch (Exception ex)
        {
            failureReason = $"Could not write rebuilt PAP file: {ex.GetType().Name}";
            return false;
        }
        finally
        {
            if (pendingPath != null)
            {
                try { File.Delete(pendingPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        return true;
    }

    public static bool TryOpenReadStreamWithRetry(string filePath, out FileStream stream, out string failureReason)
    {
        stream = null!;
        failureReason = string.Empty;

        for (var attempt = 1; attempt <= TransientReadRetryCount; attempt++)
        {
            try
            {
                stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return true;
            }
            catch (Exception ex) when (IsTransientFileAccessException(ex))
            {
                if (attempt < TransientReadRetryCount)
                {
                    Thread.Sleep(TransientReadRetryDelayMs);
                    continue;
                }

                failureReason = $"Could not open PAP file: {ex.GetType().Name}";
                return false;
            }
            catch (Exception ex)
            {
                failureReason = $"Could not open PAP file: {ex.GetType().Name}";
                return false;
            }
        }

        failureReason = "Could not open PAP file";
        return false;
    }

    public static bool IsTransientFileAccessException(Exception exception)
    {
        if (exception is IOException ioException)
        {
            var hResult = ioException.HResult;
            return hResult is SharingViolationHResult
                or LockViolationHResult
                || ioException is FileNotFoundException
                || ioException is DirectoryNotFoundException;
        }

        if (exception is UnauthorizedAccessException)
            return true;

        return exception.InnerException != null && IsTransientFileAccessException(exception.InnerException);
    }

    private static void CopyStreamRange(Stream source, Stream destination, long bytesToCopy)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (bytesToCopy > 0)
            {
                var readLength = (int)Math.Min(buffer.Length, bytesToCopy);
                var bytesRead = source.Read(buffer, 0, readLength);
                if (bytesRead <= 0)
                    throw new EndOfStreamException("Unexpected end of PAP stream during rewrite");

                destination.Write(buffer, 0, bytesRead);
                bytesToCopy -= bytesRead;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

}
