using OtterTex;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.TextureCompression;

using Library = TextureNativeLibrary<Bc7FNativeModule.Bc7FNativeBindings>;

internal static class Bc7FNativeModule
{
    private static readonly Library _library = new("bc7f.dll", static exports => new Bc7FNativeBindings(exports));

    public static void Initialize(string? pluginBaseDirectory) => _library.Initialize(pluginBaseDirectory);
    public static void Unload() => _library.Unload();
    public static bool IsAvailable(out string? failureReason) => _library.IsAvailable(out failureReason);
    public static Library.Lease? TryAcquireEncoder(out string? failureReason) => _library.TryAcquire(out failureReason);

    public static ScratchImage? TryDecodeBc7(ScratchImage source, CancellationToken token)
    {
        var meta = source.Meta;
        using var decoder = TryOpenDecoder(meta);
        if (decoder is not { } activeDecoder)
            return null;

        token.ThrowIfCancellationRequested();
        meta.Format = DXGIFormat.R8G8B8A8UNorm;
        var output = ScratchImage.Initialize(meta);
        try
        {
            for (int mip = 0; mip < meta.MipLevels; ++mip)
            {
                var input = source.GetImage(mip, 0, 0);
                activeDecoder.Decode(input, (0, input.Height), new ImageBuffer(output.GetImage(mip, 0, 0)), token);
            }

            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
        finally
        {
            GC.KeepAlive(source);
        }
    }

    internal static Decoder? TryOpenDecoder(in TexMeta meta)
    {
        if (meta.Format != DXGIFormat.BC7UNorm || !TextureCompressionCapabilities.IsSingleTexture2D(meta))
            return null;

        var library = _library.TryAcquire(out _, static bindings => bindings.DecodeImage2D is not null);
        return library is null ? null : new Decoder(library);
    }

    internal readonly struct Decoder(Library.Lease library) : IDisposable
    {
        internal void Decode(Image image, (int First, int Count) rows, in ImageBuffer destination, CancellationToken token)
        {
            var decode = library.Bindings.DecodeImage2D!;
            token.ThrowIfCancellationRequested();
            if (rows.First < 0 || rows.First % 4 != 0 || rows.Count <= 0 || rows.First > image.Height - rows.Count)
                throw new ArgumentOutOfRangeException(nameof(rows));

            var source = new ImageBuffer(image);
            int offset = checked(rows.First / 4 * image.RowPitch);
            source = source with { Pixels = source.Pixels + offset, SlicePitch = checked(source.SlicePitch - (uint)offset) };
            if (decode(checked((uint)image.Width), (uint)rows.Count, source, destination) == 0)
                throw new InvalidDataException("BC7 decoder rejected the texture dimensions or pixel buffer.");

            token.ThrowIfCancellationRequested();
        }

        public void Dispose() => library.Dispose();
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int LightlessBc7fGetVersionDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int LightlessBc7fEncodeImage2DDelegate(
        uint width,
        uint height,
        nint sourcePixels,
        uint sourceRowPitch,
        TextureDirectColorLayout sourceLayout,
        nint destinationPixels,
        uint destinationRowPitch,
        uint destinationSlicePitch);

    internal sealed class Bc7FNativeBindings
    {
        internal Bc7FNativeBindings(NativeTextureExports exports)
        {
            _ = exports.Get<LightlessBc7fGetVersionDelegate>("LightlessBc7f_GetVersion")();
            EncodeImage2D = exports.Get<LightlessBc7fEncodeImage2DDelegate>("LightlessBc7f_EncodeImage2D");
            CreateBgra = exports.Get<CreateBgraEncoderDelegate>("LightlessBc7f_CreateBgraEncoder");
            EncodePrefix = exports.Get<EncodeBgraPrefixDelegate>("LightlessBc7f_EncodeBgraPrefix");
            FreeBgra = exports.Get<FreeBgraEncoderDelegate>("LightlessBc7f_FreeBgraEncoder");
            EncodeAssisted = exports.GetOptional<EncodeBgraPrefixDelegate>("LightlessBc7f_EncodeAssistedBgraPrefix");
            DecodeImage2D = exports.GetOptional<DecodeImage2DDelegate>("LightlessBc7f_DecodeImage2D");
        }

        internal LightlessBc7fEncodeImage2DDelegate EncodeImage2D { get; }
        internal CreateBgraEncoderDelegate CreateBgra { get; }
        internal EncodeBgraPrefixDelegate EncodePrefix { get; }
        internal EncodeBgraPrefixDelegate? EncodeAssisted { get; }
        internal FreeBgraEncoderDelegate FreeBgra { get; }
        internal DecodeImage2DDelegate? DecodeImage2D { get; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct ImageBuffer(nint Pixels, uint RowPitch, uint SlicePitch)
    {
        internal ImageBuffer(Image image)
            : this(image.Pixels, checked((uint)image.RowPitch), checked((uint)image.SlicePitch)) { }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int DecodeImage2DDelegate(uint width, uint height, in ImageBuffer source, in ImageBuffer destination);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate nint CreateBgraEncoderDelegate(uint width, uint height);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int EncodeBgraPrefixDelegate(nint encoder, nint source, ulong availableBytes, nint output, ulong outputBytes);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void FreeBgraEncoderDelegate(nint encoder);
}
