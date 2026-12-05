using OtterTex;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace LightlessSync.Services.TextureCompression;

// The BC7F encoder uses these values in its native API.
internal enum TextureDirectColorLayout
{
    Rgba32 = 0,
    Bgra32 = 1,
    Bgrx32 = 2,
}

internal static class TextureDirectColorHelper
{
    public static bool IsDirect32BitFormat(DXGIFormat format)
        => TryGetDirect32BitLayout(format, out _);

    public static ScratchImage ConvertToRgba(ScratchImage source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Bc7FNativeModule.TryDecodeBc7(source, token) is { } decoded)
            return decoded;

        ScratchImage? rgba = null;
        try
        {
            source.GetRGBA(out rgba).ThrowIfError();
            return rgba;
        }
        catch
        {
            rgba?.Dispose();
            throw;
        }
    }

    public static bool TryGetDirect32BitLayout(DXGIFormat format, out TextureDirectColorLayout layout)
    {
        switch (format)
        {
            case DXGIFormat.R8G8B8A8UNorm:
                layout = TextureDirectColorLayout.Rgba32;
                return true;
            case DXGIFormat.B8G8R8A8UNorm:
                layout = TextureDirectColorLayout.Bgra32;
                return true;
            case DXGIFormat.B8G8R8X8UNorm:
                layout = TextureDirectColorLayout.Bgrx32;
                return true;
            default:
                layout = default;
                return false;
        }
    }

    internal static void ConvertBgrRow(ReadOnlySpan<uint> source, Span<uint> destination, TextureDirectColorLayout layout)
    {
        destination = destination[..source.Length];
        uint alpha = layout == TextureDirectColorLayout.Bgrx32 ? 0xFF000000u : 0;
        int x = 0;
        if (Ssse3.IsSupported)
        {
            var order = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
            var opaque = Vector128.Create(alpha);
            ref uint input = ref MemoryMarshal.GetReference(source);
            ref uint output = ref MemoryMarshal.GetReference(destination);
            for (; x <= source.Length - Vector128<uint>.Count; x += Vector128<uint>.Count)
            {
                var pixel = Vector128.LoadUnsafe(ref input, (uint)x);
                var rgba = Ssse3.Shuffle(pixel.AsByte(), order).AsUInt32() | opaque;
                rgba.StoreUnsafe(ref output, (uint)x);
            }
        }

        for (; x < source.Length; ++x)
        {
            uint pixel = source[x];
            destination[x] = alpha | (pixel & 0xFF00FF00u) | ((pixel & 0x00FF0000u) >> 16) | ((pixel & 0x000000FFu) << 16);
        }
    }
}
