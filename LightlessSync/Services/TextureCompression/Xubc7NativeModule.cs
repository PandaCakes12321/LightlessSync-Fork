using System.Runtime.InteropServices;

namespace LightlessSync.Services.TextureCompression;

internal static class Xubc7NativeModule
{
    private const int MaxNativeMipLevels = 16;
    private const int MaxTexMipLevels = 13;
    private const uint DefaultBc7TranscodeFlags = 0;
    private static readonly Lock StateLock = new();
    private static Xubc7NativeBindings? _bindings;
    private static string? _failureReason;
    private static string? _candidatePath;
    private static nint _libraryHandle;
    private static bool _initialized;

    public static void Initialize(string? pluginBaseDirectory)
    {
        lock (StateLock)
        {
            if (_initialized)
            {
                return;
            }

            _initialized = true;
            _candidatePath = ResolveCandidatePath(pluginBaseDirectory);
            TryLoadBindings(_candidatePath, out _bindings, out _failureReason);
        }
    }

    public static bool TryGetBindings(out Xubc7NativeBindings bindings, out string? failureReason)
    {
        lock (StateLock)
        {
            if (!_initialized)
            {
                _initialized = true;
                _candidatePath = ResolveCandidatePath(null);
                TryLoadBindings(_candidatePath, out _bindings, out _failureReason);
            }

            if (_bindings is null)
            {
                bindings = null!;
                failureReason = _failureReason;
                return false;
            }

            bindings = _bindings;
            failureReason = null;
            return true;
        }
    }

    public static void Unload()
    {
        lock (StateLock)
        {
            _bindings = null;
            _failureReason = null;
            _candidatePath = null;
            _initialized = false;

            if (_libraryHandle == 0)
            {
                return;
            }

            NativeLibrary.Free(_libraryHandle);
            _libraryHandle = 0;
        }
    }

    public static unsafe bool TryTranscodeKtx2ToBc7(
        ReadOnlySpan<byte> ktx2,
        out Xubc7Bc7Buffer? buffer,
        out string? failureReason)
        => TryTranscodeKtx2ToBc7(ktx2, 0, out buffer, out failureReason);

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

        if (!TryGetBindings(out var nativeBindings, out failureReason))
        {
            return false;
        }

        var levels = CreateLevelBuffer();
        var info = Xubc7Bc7Info.Create();
        nint outputData = 0;
        UIntPtr outputSize = UIntPtr.Zero;

        try
        {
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
                    out failureReason))
            {
                return false;
            }

            outputData = 0;
            return true;
        }
        finally
        {
            if (outputData != 0)
            {
                nativeBindings.FreeBuffer(outputData);
            }
        }
    }

    private static string ResolveCandidatePath(string? pluginBaseDirectory)
    {
        var baseDirectory = !string.IsNullOrWhiteSpace(pluginBaseDirectory)
            ? pluginBaseDirectory
            : Path.GetDirectoryName(typeof(TextureCompressionService).Assembly.Location);

        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            baseDirectory = AppContext.BaseDirectory;
        }

        return Path.Combine(baseDirectory!, "xubc7_ldr.dll");
    }

    private static bool TryLoadBindings(
        string candidatePath,
        out Xubc7NativeBindings? bindings,
        out string? failureReason)
    {
        if (!File.Exists(candidatePath))
        {
            bindings = null;
            failureReason = $"Unable to load xubc7_ldr.dll. Checked: {candidatePath}";
            return false;
        }

        nint libraryHandle;
        try
        {
            libraryHandle = NativeLibrary.Load(candidatePath);
        }
        catch (Exception ex)
        {
            bindings = null;
            failureReason = $"Unable to load xubc7_ldr.dll. Checked: {candidatePath}. Failure: {ex.Message}";
            return false;
        }

        try
        {
            bindings = new Xubc7NativeBindings(libraryHandle);
            _libraryHandle = libraryHandle;
            failureReason = null;
            return true;
        }
        catch (Exception ex)
        {
            NativeLibrary.Free(libraryHandle);
            bindings = null;
            failureReason = $"Unable to bind xubc7_ldr.dll exports. Checked: {candidatePath}. Failure: {ex.Message}";
            return false;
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
        out string? failureReason)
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
            freeBuffer);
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
        internal Xubc7NativeBindings(nint library)
        {
            TranscodeKtx2ToBc7 = Export<LightlessXubc7TranscodeKtx2ToBc7Delegate>("LightlessXubc7_TranscodeKtx2MipRangeToBc7");
            FreeBuffer = Export<LightlessXubc7FreeBufferDelegate>("LightlessXubc7_FreeBuffer");
            GetLastError = Export<LightlessXubc7GetLastErrorDelegate>("LightlessXubc7_GetLastError");
            CreateDecoder = Export<LightlessXubc7CreateBc7DecoderDelegate>("LightlessXubc7_CreateBc7Decoder");
            DecodePrefix = Export<LightlessXubc7DecodeBc7PrefixDelegate>("LightlessXubc7_DecodeBc7Prefix");
            if (NativeLibrary.TryGetExport(library, "LightlessXubc7_DecodeBc7PrefixAssisted", out nint assisted))
                DecodePrefixAssisted = Marshal.GetDelegateForFunctionPointer<LightlessXubc7DecodeBc7PrefixDelegate>(assisted);
            FreeDecoder = Export<LightlessXubc7FreeBufferDelegate>("LightlessXubc7_FreeBc7Decoder");
            _ = Export<LightlessXubc7GetVersionDelegate>("LightlessXubc7_GetVersion")();

            T Export<T>(string name) where T : Delegate
                => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));
        }

        internal LightlessXubc7TranscodeKtx2ToBc7Delegate TranscodeKtx2ToBc7 { get; }
        internal LightlessXubc7FreeBufferDelegate FreeBuffer { get; }
        internal LightlessXubc7GetLastErrorDelegate GetLastError { get; }
        internal LightlessXubc7CreateBc7DecoderDelegate CreateDecoder { get; }
        internal LightlessXubc7DecodeBc7PrefixDelegate DecodePrefix { get; }
        internal LightlessXubc7DecodeBc7PrefixDelegate? DecodePrefixAssisted { get; }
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
        private readonly Xubc7NativeBindings _native;
        private readonly int _inputLength;
        private readonly int _inputCapacity;
        private readonly int _firstMip;
        private readonly byte* _input;
        private int _availableBytes;
        private nint _decoder;
        private Xubc7Bc7Buffer? _output;
        private bool _complete;
        private bool _disposed;

        internal StreamingDecoder(int inputLength, int firstMip, int? prefixLength = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inputLength);
            ArgumentOutOfRangeException.ThrowIfNegative(firstMip);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(firstMip, MaxTexMipLevels);
            if (!TryGetBindings(out _native, out string? reason))
                throw new InvalidDataException(reason);
            _inputLength = inputLength;
            _inputCapacity = prefixLength ?? inputLength;
            if (_inputCapacity is <= 0 || _inputCapacity > inputLength)
                throw new ArgumentOutOfRangeException(nameof(prefixLength));
            _firstMip = firstMip;
            _input = (byte*)NativeMemory.Alloc((nuint)_inputCapacity);
        }

        internal Xubc7Bc7Buffer Output => _complete && !_disposed && _output is not null
            ? _output : throw new InvalidDataException("XUBC7 mip decoding is incomplete.");

        internal bool CanAssist => !_complete && _native.DecodePrefixAssisted is not null
            && _output is { } output && Math.Max(output.Width, output.Height) >= 2048;

        internal void Append(ReadOnlySpan<byte> bytes, bool assist = false)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (bytes.Length > _inputCapacity - _availableBytes)
                throw new InvalidDataException("XUBC7 input exceeded its declared length.");
            if (_complete)
            {
                _availableBytes += bytes.Length;
                return;
            }
            bytes.CopyTo(new Span<byte>(_input + _availableBytes, bytes.Length));
            _availableBytes += bytes.Length;
            if (_decoder == 0)
            {
                Xubc7Bc7Level[] levels = CreateLevelBuffer();
                Xubc7Bc7Info info = Xubc7Bc7Info.Create();
                int created = _native.CreateDecoder((nint)_input, (nuint)_inputLength,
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
            _complete = result == 2;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_decoder != 0)
                _native.FreeDecoder(_decoder);
            _output?.Dispose();
            NativeMemory.Free(_input);
        }
    }

    internal sealed class Xubc7Bc7Buffer : IDisposable
    {
        private readonly Xubc7Bc7Level[] _levels;
        private readonly LightlessXubc7FreeBufferDelegate _freeBuffer;
        private nint _data;

        internal Xubc7Bc7Buffer(
            nint data,
            int length,
            ushort width,
            ushort height,
            Xubc7Bc7Level[] levels,
            int mipCount,
            LightlessXubc7FreeBufferDelegate freeBuffer)
        {
            _data = data;
            Length = length;
            Width = width;
            Height = height;
            _levels = levels;
            MipCount = mipCount;
            _freeBuffer = freeBuffer;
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
            if (data != 0)
                _freeBuffer(data);
        }
    }
}
