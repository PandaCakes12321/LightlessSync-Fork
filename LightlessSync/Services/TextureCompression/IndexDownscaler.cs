using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using OtterTex;
using SixLabors.ImageSharp.PixelFormats;

// 
// Index upscaler code (converted/reversed for downscaling purposes) provided by Ny
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

internal static unsafe class IndexDownscaler
{
    private const int BytesPerPixel = sizeof(uint);
    private const int MaterialIndexShift = 4;
    private const uint MaterialIndexRounding = 1u << (MaterialIndexShift - 1);
    // Both reduction kernels consume whole bands of BC7 block rows.
    private const int Bc7BandRows = 32;

    public static ScratchImage DownscaleToScratch(
        ScratchImage source,
        (int Width, int Height) target,
        int blockMultiple,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var meta = source.Meta;
        try
        {
            if (TextureDirectColorHelper.TryGetDirect32BitLayout(meta.Format, out var layout))
                return DownscaleToScratch(GetPixels(source, layout), target, blockMultiple);

            if (meta.Width > target.Width || meta.Height > target.Height)
            {
                using var decoder = Bc7FNativeModule.TryOpenDecoder(meta);
                if (decoder is { } activeDecoder)
                    return DownscaleBc7(source.GetImage(0, 0, 0), target, blockMultiple, activeDecoder, token);
            }

            using var rgba = TextureDirectColorHelper.ConvertToRgba(source, token);
            return DownscaleToScratch(GetPixels(rgba), target, blockMultiple);
        }
        finally
        {
            GC.KeepAlive(source);
        }
    }

    public static ScratchImage DownscaleToScratch(
        ReadOnlySpan<byte> sourcePixels,
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        int blockMultiple)
    {
        var requiredLength = checked(sourceWidth * sourceHeight * BytesPerPixel);
        if (sourcePixels.Length < requiredLength)
        {
            throw new InvalidOperationException($"Index texture buffer shorter than expected ({sourcePixels.Length} < {requiredLength}).");
        }

        fixed (byte* source = sourcePixels)
        {
            return DownscaleToScratch(
                new PixelBuffer(source, sourceWidth * BytesPerPixel, sourceWidth, sourceHeight, TextureDirectColorLayout.Rgba32),
                (targetWidth, targetHeight),
                blockMultiple);
        }
    }

    public static ScratchImage DownscaleToScratch(
        nint sourcePixels,
        int sourceRowPitch,
        DXGIFormat sourceFormat,
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        int blockMultiple)
    {
        if (sourcePixels == nint.Zero
            || sourceWidth <= 0
            || sourceHeight <= 0
            || sourceRowPitch < checked(sourceWidth * BytesPerPixel)
            || !TextureDirectColorHelper.TryGetDirect32BitLayout(sourceFormat, out var layout))
        {
            throw new InvalidOperationException($"Cannot read direct 32 bit index source format {sourceFormat}.");
        }

        return DownscaleToScratch(
            new PixelBuffer((byte*)sourcePixels, sourceRowPitch, sourceWidth, sourceHeight, layout),
            (targetWidth, targetHeight),
            blockMultiple);
    }

    private static ScratchImage DownscaleToScratch(
        PixelBuffer source,
        (int Width, int Height) target,
        int blockMultiple)
    {
        uint* currentOwner = null;
        ScratchImage? output = null;
        var current = source;

        try
        {
            while (current.Width > target.Width || current.Height > target.Height)
            {
                var (size, combined) = GetNextPass((current.Width, current.Height), target, blockMultiple);
                if (size == target)
                {
                    output = CreateRgbaImage(size);
                    DownscalePixels(current, GetPixels(output), combined);
                    return output;
                }

                int nextPitch = checked(size.Width * BytesPerPixel);
                var nextOwner = (uint*)NativeMemory.Alloc((nuint)checked(size.Width * size.Height), BytesPerPixel);
                // Every reduction selects a source pixel. Keep its layout until the final write.
                var next = new PixelBuffer((byte*)nextOwner, nextPitch, size.Width, size.Height, current.Layout);
                try
                {
                    DownscalePixels(current, next);
                }
                catch
                {
                    NativeMemory.Free(nextOwner);
                    throw;
                }

                NativeMemory.Free(currentOwner);
                currentOwner = nextOwner;
                current = next;
            }

            if (current.TryGetContiguousRgba(out ReadOnlySpan<byte> pixels))
            {
                var scratch = ScratchImage.FromRGBA(pixels, current.Width, current.Height, out var creationInfo);
                return scratch.ThrowIfError(creationInfo);
            }

            _ = checked(current.Width * current.Height);
            output = CreateRgbaImage((current.Width, current.Height));
            CopyPixels(current, GetPixels(output));
            return output;
        }
        catch
        {
            output?.Dispose();
            throw;
        }
        finally
        {
            NativeMemory.Free(currentOwner);
        }
    }

    private static ScratchImage DownscaleBc7(
        Image source,
        (int Width, int Height) target,
        int blockMultiple,
        Bc7FNativeModule.Decoder decoder,
        CancellationToken token)
    {
        var (size, combined) = GetNextPass((source.Width, source.Height), target, blockMultiple);
        ScratchImage? first = CreateRgbaImage(size);
        try
        {
            var destination = GetPixels(first);
            DownscaleBc7Bands(source, destination, combined, decoder, token);
            if (size != target)
                return DownscaleToScratch(destination, target, blockMultiple);

            var result = first;
            first = null;
            return result;
        }
        finally
        {
            first?.Dispose();
        }
    }

    private static void DownscaleBc7Bands(
        Image source,
        PixelBuffer destination,
        bool combined,
        Bc7FNativeModule.Decoder decoder,
        CancellationToken token)
    {
        int rowPitch = checked(source.Width * BytesPerPixel);
        int capacity = checked(rowPitch * Math.Min(Bc7BandRows, source.Height));
        var pixels = (byte*)NativeMemory.Alloc((nuint)capacity);
        try
        {
            var decoded = new Bc7FNativeModule.ImageBuffer((nint)pixels, (uint)rowPitch, (uint)capacity);
            int scale = combined ? 4 : 2;
            int y = 0;
            while (y < destination.Height)
            {
                int firstRow = y * scale;
                int rows = Math.Min(Bc7BandRows, source.Height - firstRow);
                decoder.Decode(source, (firstRow, rows), decoded, token);
                var band = new PixelBuffer(pixels, rowPitch, source.Width, rows, TextureDirectColorLayout.Rgba32);

                // The last band also handles output rows clamped to the last source row.
                int remaining = destination.Height - y;
                int outputRows = firstRow + rows == source.Height ? remaining : Math.Min(remaining, rows / scale);
                DownscalePixels(band, destination.SliceRows(y, outputRows), combined);
                y += outputRows;
            }
        }
        finally
        {
            NativeMemory.Free(pixels);
        }
    }

    private static ((int Width, int Height) Size, bool Combined) GetNextPass(
        (int Width, int Height) source,
        (int Width, int Height) target,
        int blockMultiple)
    {
        var half = (Width: source.Width / 2, Height: source.Height / 2);
        bool combine = half.Width == (long)target.Width * 2 && half.Height == (long)target.Height * 2
            && target.Width >= blockMultiple && target.Height >= blockMultiple;
        return combine
            ? (target, true)
            : ((Math.Max(half.Width, Math.Max(target.Width, blockMultiple)),
                Math.Max(half.Height, Math.Max(target.Height, blockMultiple))), false);
    }

    private static ScratchImage CreateRgbaImage((int Width, int Height) size)
        => ScratchImage.Initialize2D(DXGIFormat.R8G8B8A8UNorm, size.Width, size.Height, 1, 1);

    private static PixelBuffer GetPixels(ScratchImage scratch, TextureDirectColorLayout layout = TextureDirectColorLayout.Rgba32)
    {
        var image = scratch.GetImage(0, 0, 0);
        return new PixelBuffer((byte*)image.Pixels, image.RowPitch, image.Width, image.Height, layout);
    }

    private static void DownscalePixels(PixelBuffer source, PixelBuffer destination, bool combined = false)
    {
        if (combined)
        {
            DownscaleFinalTwoPasses(source, destination);
            return;
        }

        int completeBlocks = Math.Min(destination.Width, source.Width / 2);
        int redShift = source.RedShift;
        bool convert = source.Layout != destination.Layout;
        for (int y = 0; y < destination.Height; ++y)
        {
            int topY = Math.Min(source.Height - 1, y * 2);
            ReadOnlySpan<uint> top = source.GetRow(topY);
            ReadOnlySpan<uint> bottom = source.GetRow(Math.Min(source.Height - 1, topY + 1));
            Span<uint> row = destination.GetRow(y);
            int x = 0;
            if (Avx2.IsSupported)
            {
                ref uint output = ref MemoryMarshal.GetReference(row);
                for (; x <= completeBlocks - Vector128<uint>.Count; x += Vector128<uint>.Count)
                    ReadFourIndexBlocks(top, bottom, x * 2, redShift).StoreUnsafe(ref output, (uint)x);
            }

            for (; x < completeBlocks; ++x)
                row[x] = ReadIndexBlock(top, bottom, x * 2, redShift);

            // Blocks past the right edge select the last pixel of the bottom row.
            if (completeBlocks < row.Length)
                row[completeBlocks..].Fill(bottom[^1]);
            if (convert)
                TextureDirectColorHelper.ConvertBgrRow(row, row, source.Layout);
        }
    }

    private static void DownscaleFinalTwoPasses(PixelBuffer source, PixelBuffer destination)
    {
        int redShift = source.RedShift;
        bool convert = source.Layout != destination.Layout;
        for (int y = 0; y < destination.Height; ++y)
        {
            int srcY = y * 4;
            ReadOnlySpan<uint> first = source.GetRow(srcY);
            ReadOnlySpan<uint> second = source.GetRow(srcY + 1);
            ReadOnlySpan<uint> third = source.GetRow(srcY + 2);
            ReadOnlySpan<uint> fourth = source.GetRow(srcY + 3);
            Span<uint> row = destination.GetRow(y);
            int x = 0;
            if (Avx2.IsSupported)
            {
                ref uint output = ref MemoryMarshal.GetReference(row);
                for (; x <= row.Length - Vector128<uint>.Count; x += Vector128<uint>.Count)
                {
                    int srcX = x * 4;
                    var top = ReadEightIndexBlocks(first, second, srcX, redShift);
                    var bottom = ReadEightIndexBlocks(third, fourth, srcX, redShift);
                    ReduceFourBlocks(top, bottom, redShift).StoreUnsafe(ref output, (uint)x);
                }
            }

            for (; x < row.Length; ++x)
            {
                int srcX = x * 4;
                row[x] = SelectIndexPixel(
                    ReadIndexBlock(first, second, srcX, redShift),
                    ReadIndexBlock(first, second, srcX + 2, redShift),
                    ReadIndexBlock(third, fourth, srcX, redShift),
                    ReadIndexBlock(third, fourth, srcX + 2, redShift), redShift);
            }

            if (convert)
                TextureDirectColorHelper.ConvertBgrRow(row, row, source.Layout);
        }
    }

    private static void CopyPixels(PixelBuffer source, PixelBuffer destination)
    {
        bool convert = source.Layout != destination.Layout;
        for (int y = 0; y < source.Height; ++y)
        {
            ReadOnlySpan<uint> input = source.GetRow(y);
            Span<uint> output = destination.GetRow(y);
            if (convert)
                TextureDirectColorHelper.ConvertBgrRow(input, output, source.Layout);
            else
                input.CopyTo(output);
        }
    }

    private static Vector256<uint> ReadEightIndexBlocks(ReadOnlySpan<uint> top, ReadOnlySpan<uint> bottom, int x, int redShift)
        => Vector256.Create(ReadFourIndexBlocks(top, bottom, x, redShift), ReadFourIndexBlocks(top, bottom, x + Vector256<uint>.Count, redShift));

    private static Vector128<uint> ReadFourIndexBlocks(ReadOnlySpan<uint> top, ReadOnlySpan<uint> bottom, int x, int redShift)
        => ReduceFourBlocks(
            Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(top), (uint)x),
            Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(bottom), (uint)x), redShift);

    private static Vector128<uint> ReduceFourBlocks(Vector256<uint> top, Vector256<uint> bottom, int redShift)
    {
        var topIndex = QuantizeRed(top, redShift);
        var bottomIndex = QuantizeRed(bottom, redShift);
        // Compare diagonals in adjacent lanes. Even lanes select the bottom pixel of each block.
        const byte swapAdjacent = 0xB1;
        var matches = Vector256.Equals(bottomIndex, Avx2.Shuffle(topIndex.AsInt32(), swapAdjacent).AsUInt32());
        var chooseRight = Avx2.AndNot(matches, Avx2.Shuffle(matches.AsInt32(), swapAdjacent).AsUInt32());
        var right = Avx2.Shuffle(bottom.AsInt32(), swapAdjacent).AsUInt32();
        var selected = Vector256.ConditionalSelect(chooseRight, right, bottom);
        return Avx2.PermuteVar8x32(selected.AsInt32(), Vector256.Create(0, 2, 4, 6, 0, 0, 0, 0)).GetLower().AsUInt32();
    }

    private static Vector256<uint> QuantizeRed(Vector256<uint> pixels, int redShift)
    {
        var red = (pixels >> redShift) & Vector256.Create((uint)byte.MaxValue);
        return (red + Vector256.Create(MaterialIndexRounding)) >> MaterialIndexShift;
    }

    private static uint ReadIndexBlock(ReadOnlySpan<uint> top, ReadOnlySpan<uint> bottom, int x, int redShift)
        => SelectIndexPixel(top[x], top[x + 1], bottom[x], bottom[x + 1], redShift);

    internal static Rgba32 DownscaleIndexBlock(Rgba32 topLeft, Rgba32 topRight, Rgba32 bottomLeft, Rgba32 bottomRight, int redShift = 0)
        => new(SelectIndexPixel(topLeft.PackedValue, topRight.PackedValue, bottomLeft.PackedValue, bottomRight.PackedValue, redShift));

    private static uint SelectIndexPixel(uint topLeft, uint topRight, uint bottomLeft, uint bottomRight, int redShift)
        => QuantizeRed(bottomRight, redShift) == QuantizeRed(topLeft, redShift)
            && QuantizeRed(bottomLeft, redShift) != QuantizeRed(topRight, redShift)
            ? bottomRight : bottomLeft;

    private static uint QuantizeRed(uint pixel, int redShift)
        => (((pixel >> redShift) & byte.MaxValue) + MaterialIndexRounding) >> MaterialIndexShift;

    private readonly ref struct PixelBuffer(byte* pixels, int rowPitch, int width, int height, TextureDirectColorLayout layout)
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public TextureDirectColorLayout Layout { get; } = layout;
        public int RedShift => Layout == TextureDirectColorLayout.Rgba32 ? 0 : 16;
        public Span<uint> GetRow(int row) => new(pixels + (nint)row * rowPitch, Width);
        public PixelBuffer SliceRows(int start, int count) => new(pixels + (nint)start * rowPitch, rowPitch, Width, count, Layout);

        public bool TryGetContiguousRgba(out ReadOnlySpan<byte> data)
        {
            bool contiguous = Layout == TextureDirectColorLayout.Rgba32 && rowPitch == Width * BytesPerPixel;
            data = contiguous ? new(pixels, checked(Width * Height * BytesPerPixel)) : default;
            return contiguous;
        }
    }
}
