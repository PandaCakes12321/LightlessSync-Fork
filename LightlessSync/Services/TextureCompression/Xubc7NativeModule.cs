using ASCF;
using LightlessSync.API.Routes;
using LightlessSync.Utils;
using System.Buffers;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.TextureCompression;

using Library = TextureNativeLibrary<Xubc7NativeModule.Xubc7NativeBindings>;

internal static class Xubc7NativeModule
{
    private const int MaxNativeMipLevels = 16;
    private const int MaxTexMipLevels = 13;
    private const uint DefaultBc7TranscodeFlags = 0;
    private static readonly Library _library = new("xubc7_ldr.dll", static exports => new Xubc7NativeBindings(exports));

    public static void Initialize(string? pluginBaseDirectory) => _library.Initialize(pluginBaseDirectory);
    public static void Unload() => _library.Unload();
    public static bool IsAvailable(out string? failureReason) => _library.IsAvailable(out failureReason);

    public static unsafe bool TryTranscodeKtx2ToBc7(
        ReadOnlySpan<byte> ktx2,
        out Xubc7Bc7Buffer? buffer,
        out string? failureReason)
        => TryTranscodeKtx2ToBc7(ktx2, 0, out buffer, out failureReason);

    internal static bool SupportsPreservedTex
        => _library.IsAvailable(out _, static bindings => bindings.DecodePreservedTex is not null);

    internal static Xubc7DecoderCapabilities DecoderCapabilities
        => SupportsPreservedTex ? Xubc7DecoderCapabilities.PreservedTexV1 : Xubc7DecoderCapabilities.None;

    internal static unsafe bool TryWritePreservedTex(ReadOnlySpan<byte> archive, int fullSize, int firstMip, string path,
        string? expectedSourceHash, out string? hash, out string? failureReason)
    {
        hash = null;
        using var library = _library.TryAcquire(out failureReason);
        if (library is null)
            return false;
        var bindings = library.Bindings;
        if (bindings.DecodePreservedTex is not { } decode)
        {
            failureReason = "Native lossless XUBC7 decoding is unavailable.";
            return false;
        }

        int decodeMip = expectedSourceHash is not null ? 0 : firstMip;
        fixed (byte* bytes = archive)
        {
            if (decode((nint)bytes, (nuint)archive.Length, (nuint)fullSize, (uint)decodeMip,
                (nuint)TextureProcessingMemory.BudgetBytes, out nint output, out nuint size) != 1)
            {
                failureReason = bindings.GetLastErrorText();
                return false;
            }

            try
            {
                var texture = new ReadOnlySpan<byte>((void*)output, checked((int)size));
                string? fullBlake3 = null;
                if (expectedSourceHash is not null)
                {
                    if (Crypto.DetectAlgo(expectedSourceHash) == Crypto.HashAlgo.Blake3)
                        fullBlake3 = HashPreservedTex(texture);
                    string actualHash = fullBlake3 ?? Crypto.ComputeHash(texture, Crypto.HashAlgo.Sha1);
                    if (!string.Equals(actualHash, expectedSourceHash, StringComparison.OrdinalIgnoreCase))
                    {
                        failureReason = "Lossless XUBC7 source digest does not match the requested texture.";
                        return false;
                    }
                }

                using FileStream file = new(path, FileMode.Create, FileAccess.Write, FileShare.Read);
                if (decodeMip == firstMip)
                {
                    file.Write(texture);
                    hash = fullBlake3 ?? HashPreservedTex(texture);
                    return true;
                }

                hash = TexFileHelper.WriteCappedMipChain(file, texture, firstMip);
                if (hash is null)
                    failureReason = "Lossless XUBC7 could not write the retained mip chain.";
                return hash is not null;
            }
            finally
            {
                bindings.FreeBuffer(output);
            }
        }

        static string HashPreservedTex(ReadOnlySpan<byte> texture)
        {
            using var hasher = new AscfRawContentHasher(AscfRawHashAlgorithms.Blake3, preferNativeBlake3: true);
            hasher.AppendData(texture);
            return Crypto.GetHashHex(hasher, AscfRawHashAlgorithms.Blake3);
        }
    }

    public static unsafe bool TryTranscodeKtx2ToBc7(
        ReadOnlySpan<byte> ktx2,
        int firstMip,
        out Xubc7Bc7Buffer? buffer,
        out string? failureReason)
    {
        buffer = null;
        failureReason = null;

        if (ktx2.Length == 0 || firstMip is < 0 or >= MaxTexMipLevels)
        {
            failureReason = "Invalid XUBC7 input or mip range.";
            return false;
        }

        var library = _library.TryAcquire(out failureReason);
        if (library is null)
            return false;

        var nativeBindings = library.Bindings;
        nint outputData = 0;

        try
        {
            var levels = CreateLevelBuffer();
            var info = Xubc7Bc7Info.Create();
            UIntPtr outputSize;
            int result;
            fixed (byte* ktx2Data = ktx2)
            {
                result = nativeBindings.TranscodeKtx2ToBc7(
                    ktx2Data,
                    (UIntPtr)ktx2.Length,
                    (uint)firstMip,
                    DefaultBc7TranscodeFlags,
                    out outputData,
                    out outputSize,
                    ref info,
                    levels,
                    (uint)levels.Length);
            }

            if (result == 0)
            {
                failureReason = nativeBindings.GetLastErrorText();
                return false;
            }

            if (outputData == 0 || outputSize == UIntPtr.Zero)
            {
                failureReason = "XUBC7 BC7 transcode returned an empty output.";
                return false;
            }

            if (!TryCreateBc7Image(
                    outputData,
                    outputSize,
                    info,
                    levels,
                    nativeBindings.FreeBuffer,
                    out buffer,
                    out failureReason,
                    library))
            {
                return false;
            }

            outputData = 0;
            library = null;
            return true;
        }
        finally
        {
            try
            {
                if (outputData != 0)
                    nativeBindings.FreeBuffer(outputData);
            }
            finally
            {
                library?.Dispose();
            }
        }
    }

    private static Xubc7Bc7Level[] CreateLevelBuffer()
    {
        var levels = new Xubc7Bc7Level[MaxNativeMipLevels];
        var structSize = (uint)Marshal.SizeOf<Xubc7Bc7Level>();
        for (var i = 0; i < levels.Length; i++)
        {
            levels[i].StructSize = structSize;
        }

        return levels;
    }

    private static bool TryCreateBc7Image(
        nint outputData,
        UIntPtr outputSize,
        Xubc7Bc7Info info,
        Xubc7Bc7Level[] levels,
        LightlessXubc7FreeBufferDelegate freeBuffer,
        out Xubc7Bc7Buffer? buffer,
        out string? failureReason,
        Library.Lease? library = null)
    {
        buffer = null;
        failureReason = null;

        if (info.Width == 0 || info.Height == 0 || info.LevelCount == 0 || info.LevelCount > MaxTexMipLevels)
        {
            failureReason = "XUBC7 BC7 transcode returned invalid texture dimensions.";
            return false;
        }

        if (info.Width > ushort.MaxValue || info.Height > ushort.MaxValue)
        {
            failureReason = "XUBC7 BC7 transcode returned a texture larger than TEX supports.";
            return false;
        }

        var outputBytes = outputSize.ToUInt64();
        if (outputBytes > int.MaxValue)
        {
            failureReason = "XUBC7 BC7 output is too large.";
            return false;
        }

        if (info.OutputBytes != outputBytes)
        {
            failureReason = "XUBC7 BC7 output size metadata is invalid.";
            return false;
        }

        if (!ValidateNativeLevelLayout(info, levels, outputBytes, out failureReason))
        {
            return false;
        }

        buffer = new Xubc7Bc7Buffer(
            outputData,
            checked((int)outputBytes),
            checked((ushort)info.Width),
            checked((ushort)info.Height),
            levels,
            checked((int)info.LevelCount),
            freeBuffer,
            library);
        return true;
    }

    private static bool ValidateNativeLevelLayout(
        Xubc7Bc7Info info,
        Xubc7Bc7Level[] levels,
        ulong outputBytes,
        out string? failureReason)
    {
        failureReason = null;
        if (info.LevelCount > (uint)levels.Length)
        {
            failureReason = "XUBC7 BC7 transcode returned too many mip levels.";
            return false;
        }

        var levelCount = checked((int)info.LevelCount);
        var expectedOffset = 0UL;
        for (var i = 0; i < levelCount; i++)
        {
            var level = levels[i];
            var expectedWidth = info.Width >> i;
            var expectedHeight = info.Height >> i;
            if (expectedWidth == 0)
            {
                expectedWidth = 1;
            }

            if (expectedHeight == 0)
            {
                expectedHeight = 1;
            }

            var expectedRowPitch = checked(((expectedWidth + 3) / 4) * 16);
            var expectedSlicePitch = checked(expectedRowPitch * ((expectedHeight + 3) / 4));
            if (level.Width != expectedWidth
                || level.Height != expectedHeight
                || level.RowPitch != expectedRowPitch
                || level.SlicePitch != expectedSlicePitch
                || level.Offset != expectedOffset
                || expectedOffset + level.SlicePitch > outputBytes)
            {
                failureReason = "XUBC7 BC7 transcode returned invalid mip layout.";
                return false;
            }

            expectedOffset += level.SlicePitch;
        }

        if (expectedOffset != outputBytes)
        {
            failureReason = "XUBC7 BC7 mip layout does not cover the full output.";
            return false;
        }

        return true;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int LightlessXubc7GetVersionDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal unsafe delegate int LightlessXubc7TranscodeKtx2ToBc7Delegate(
        byte* ktx2Data,
        UIntPtr ktx2Size,
        uint firstMip,
        uint flags,
        out nint outputData,
        out UIntPtr outputSize,
        ref Xubc7Bc7Info info,
        [In, Out] Xubc7Bc7Level[] levels,
        uint maxLevels);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int LightlessXubc7CreateBc7DecoderDelegate(
        nint ktx2Data, nuint ktx2Size, nuint availableBytes, uint firstMip, uint flags,
        out nint decoder, out nint outputData, out nuint outputSize, ref Xubc7Bc7Info info,
        [In, Out] Xubc7Bc7Level[] levels, uint maxLevels);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int LightlessXubc7DecodeBc7PrefixDelegate(nint decoder, nuint availableBytes);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int DecodePreservedTexDelegate(nint prefix, nuint available, nuint fullSize,
        uint firstMip, nuint maxOutput, out nint output, out nuint outputSize);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void LightlessXubc7FreeBufferDelegate(nint buffer);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate nint LightlessXubc7GetLastErrorDelegate();

    [StructLayout(LayoutKind.Sequential)]
    internal struct Xubc7Bc7Level
    {
        public uint StructSize;
        public uint Width;
        public uint Height;
        public uint RowPitch;
        public uint SlicePitch;
        public uint Offset;
        public uint Reserved0;
        public uint Reserved1;
        public uint Reserved2;
        public uint Reserved3;
        public uint Reserved4;
        public uint Reserved5;
        public uint Reserved6;
        public uint Reserved7;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Xubc7Bc7Info
    {
        public uint StructSize;
        public uint Width;
        public uint Height;
        public uint LevelCount;
        public ulong OutputBytes;
        public uint HasAlpha;
        public uint IsSrgb;
        public uint BasisFormat;
        public uint Reserved0;
        public uint Reserved1;
        public uint Reserved2;
        public uint Reserved3;
        public uint Reserved4;
        public uint Reserved5;
        public uint Reserved6;
        public uint Reserved7;

        public static Xubc7Bc7Info Create()
            => new()
            {
                StructSize = (uint)Marshal.SizeOf<Xubc7Bc7Info>(),
            };
    }

    internal sealed class Xubc7NativeBindings
    {
        internal Xubc7NativeBindings(NativeTextureExports exports)
        {
            TranscodeKtx2ToBc7 = exports.Get<LightlessXubc7TranscodeKtx2ToBc7Delegate>("LightlessXubc7_TranscodeKtx2MipRangeToBc7");
            FreeBuffer = exports.Get<LightlessXubc7FreeBufferDelegate>("LightlessXubc7_FreeBuffer");
            GetLastError = exports.Get<LightlessXubc7GetLastErrorDelegate>("LightlessXubc7_GetLastError");
            CreateDecoder = exports.Get<LightlessXubc7CreateBc7DecoderDelegate>("LightlessXubc7_CreateBc7Decoder");
            DecodePrefix = exports.Get<LightlessXubc7DecodeBc7PrefixDelegate>("LightlessXubc7_DecodeBc7Prefix");
            DecodePrefixAssisted = exports.GetOptional<LightlessXubc7DecodeBc7PrefixDelegate>("LightlessXubc7_DecodeBc7PrefixAssisted");
            DecodePreservedTex = exports.GetOptional<DecodePreservedTexDelegate>("LightlessXubc7_DecodePreservedTex2D");
            FreeDecoder = exports.Get<LightlessXubc7FreeBufferDelegate>("LightlessXubc7_FreeBc7Decoder");
            _ = exports.Get<LightlessXubc7GetVersionDelegate>("LightlessXubc7_GetVersion")();
        }

        internal LightlessXubc7TranscodeKtx2ToBc7Delegate TranscodeKtx2ToBc7 { get; }
        internal LightlessXubc7FreeBufferDelegate FreeBuffer { get; }
        internal LightlessXubc7GetLastErrorDelegate GetLastError { get; }
        internal LightlessXubc7CreateBc7DecoderDelegate CreateDecoder { get; }
        internal LightlessXubc7DecodeBc7PrefixDelegate DecodePrefix { get; }
        internal LightlessXubc7DecodeBc7PrefixDelegate? DecodePrefixAssisted { get; }
        internal DecodePreservedTexDelegate? DecodePreservedTex { get; }
        internal LightlessXubc7FreeBufferDelegate FreeDecoder { get; }

        internal string GetLastErrorText()
        {
            var pointer = GetLastError();
            return pointer == 0
                ? "XUBC7 native transcode failed."
                : Marshal.PtrToStringUTF8(pointer) ?? "XUBC7 native transcode failed.";
        }
    }

    internal sealed unsafe class StreamingDecoder : IDisposable
    {
        private readonly Library.Lease _lease;
        private readonly Xubc7NativeBindings _native;
        private readonly int _inputLength;
        private readonly int _inputCapacity;
        private readonly int _firstMip;
        private byte* _input;
        private MemoryHandle _pinnedInput;
        private int _availableBytes;
        private nint _decoder;
        private Xubc7Bc7Buffer? _output;
        private bool _disposed;

        internal StreamingDecoder(int inputLength, int firstMip, int? prefixLength = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inputLength);
            ArgumentOutOfRangeException.ThrowIfNegative(firstMip);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(firstMip, MaxTexMipLevels);
            _inputLength = inputLength;
            _inputCapacity = prefixLength ?? inputLength;
            if (_inputCapacity is <= 0 || _inputCapacity > inputLength)
                throw new ArgumentOutOfRangeException(nameof(prefixLength));
            _firstMip = firstMip;
            _lease = _library.TryAcquire(out string? reason) ?? throw new InvalidDataException(reason);
            _native = _lease.Bindings;
        }

        internal bool IsComplete { get; private set; }

        internal Xubc7Bc7Buffer Output => IsComplete && !_disposed && _output is not null
            ? _output : throw new InvalidDataException("XUBC7 mip decoding is incomplete.");

        internal bool CanAssist => !IsComplete && _native.DecodePrefixAssisted is not null
            && _output is { } output && Math.Max(output.Width, output.Height) >= 2048;

        internal int? Append(ReadOnlySpan<byte> bytes, bool assist = false, Memory<byte> workspace = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (bytes.Length > _inputCapacity - _availableBytes)
                throw new InvalidDataException("XUBC7 input exceeded its declared length.");
            if (IsComplete)
            {
                _availableBytes += bytes.Length;
                return null;
            }
            if (_input == null && bytes.Length == _inputCapacity)
            {
                fixed (byte* input = bytes)
                {
                    try
                    {
                        _availableBytes = bytes.Length;
                        Decode(input, assist);
                        return Output.Length;
                    }
                    finally
                    {
                        ReleaseInput();
                    }
                }
            }

            if (_input == null)
            {
                if (workspace.IsEmpty)
                    _input = (byte*)NativeMemory.Alloc((nuint)_inputCapacity);
                else
                {
                    _pinnedInput = workspace[.._inputCapacity].Pin();
                    _input = (byte*)_pinnedInput.Pointer;
                }
            }
            bytes.CopyTo(new Span<byte>(_input + _availableBytes, bytes.Length));
            _availableBytes += bytes.Length;
            Decode(_input, assist);
            if (!IsComplete)
                return null;

            ReleaseInput();
            return Output.Length;
        }

        private void Decode(byte* input, bool assist)
        {
            if (_decoder == 0)
            {
                Xubc7Bc7Level[] levels = CreateLevelBuffer();
                Xubc7Bc7Info info = Xubc7Bc7Info.Create();
                int created = _native.CreateDecoder((nint)input, (nuint)_inputLength,
                    (nuint)_availableBytes, (uint)_firstMip, DefaultBc7TranscodeFlags, out _decoder,
                    out nint data, out nuint size, ref info, levels, (uint)levels.Length);
                if (created == 2)
                    return;
                if (created == 0)
                    throw new InvalidDataException(_native.GetLastErrorText());
                if (!TryCreateBc7Image(data, size, info, levels, _native.FreeBuffer, out _output, out string? reason))
                {
                    _native.FreeDecoder(_decoder);
                    _decoder = 0;
                    _native.FreeBuffer(data);
                    throw new InvalidDataException(reason);
                }
            }

            var decode = assist ? _native.DecodePrefixAssisted ?? _native.DecodePrefix : _native.DecodePrefix;
            int result = decode(_decoder, (nuint)_availableBytes);
            if (result == 0)
                throw new InvalidDataException(_native.GetLastErrorText());

            IsComplete = result == 2;
        }

        private void ReleaseInput()
        {
            if (_decoder != 0)
            {
                _native.FreeDecoder(_decoder);
                _decoder = 0;
            }
            if (_pinnedInput.Pointer != null)
                _pinnedInput.Dispose();
            else
                NativeMemory.Free(_input);
            _input = null;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            try
            {
                ReleaseInput();
                _output?.Dispose();
            }
            finally
            {
                _lease.Dispose();
            }
        }
    }

    internal sealed class Xubc7Bc7Buffer : IDisposable
    {
        private readonly Xubc7Bc7Level[] _levels;
        private readonly LightlessXubc7FreeBufferDelegate _freeBuffer;
        private readonly Library.Lease? _lease;
        private nint _data;

        internal Xubc7Bc7Buffer(
            nint data,
            int length,
            ushort width,
            ushort height,
            Xubc7Bc7Level[] levels,
            int mipCount,
            LightlessXubc7FreeBufferDelegate freeBuffer,
            Library.Lease? lease = null)
        {
            _data = data;
            Length = length;
            Width = width;
            Height = height;
            _levels = levels;
            MipCount = mipCount;
            _freeBuffer = freeBuffer;
            _lease = lease;
        }

        public int Length { get; }
        public ushort Width { get; }
        public ushort Height { get; }
        public int MipCount { get; }

        public unsafe ReadOnlySpan<byte> Pixels
        {
            get
            {
                ObjectDisposedException.ThrowIf(_data == 0, this);
                return new ReadOnlySpan<byte>((void*)_data, Length);
            }
        }

        public uint GetMipOffset(int index)
        {
            ObjectDisposedException.ThrowIf(_data == 0, this);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, MipCount);
            return _levels[index].Offset;
        }

        public void Dispose()
        {
            var data = Interlocked.Exchange(ref _data, 0);
            if (data == 0)
                return;

            try
            {
                _freeBuffer(data);
            }
            finally
            {
                _lease?.Dispose();
            }
        }
    }
}
