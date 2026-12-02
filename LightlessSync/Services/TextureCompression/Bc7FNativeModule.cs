using System.Runtime.InteropServices;

namespace LightlessSync.Services.TextureCompression;

internal static class Bc7FNativeModule
{
    private static readonly Lock _stateLock = new();
    private static Bc7FNativeBindings? _bindings;
    private static string? _failureReason;
    private static string? _candidatePath;
    private static nint _libraryHandle;
    private static bool _initialized;

    public static void Initialize(string? pluginBaseDirectory)
    {
        lock (_stateLock)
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

    public static bool TryGetBindings(out Bc7FNativeBindings bindings, out string? failureReason)
    {
        lock (_stateLock)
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
        lock (_stateLock)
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

    private static string ResolveCandidatePath(string? pluginBaseDirectory)
    {
        var baseDirectory = !string.IsNullOrWhiteSpace(pluginBaseDirectory)
            ? pluginBaseDirectory
            : Path.GetDirectoryName(typeof(TextureCompressionService).Assembly.Location);

        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            baseDirectory = AppContext.BaseDirectory;
        }

        return Path.Combine(baseDirectory!, "bc7f.dll");
    }

    private static bool TryLoadBindings(
        string candidatePath,
        out Bc7FNativeBindings? bindings,
        out string? failureReason)
    {
        if (!File.Exists(candidatePath))
        {
            bindings = null;
            failureReason = $"Unable to load bc7f.dll. Checked: {candidatePath}";
            return false;
        }

        nint libraryHandle;
        try
        {
            libraryHandle = NativeLibrary.Load(candidatePath);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
        {
            bindings = null;
            failureReason = $"Unable to load bc7f.dll. Checked: {candidatePath}. Failure: {ex.Message}";
            return false;
        }

        try
        {
            var getVersion = Marshal.GetDelegateForFunctionPointer<LightlessBc7fGetVersionDelegate>(
                NativeLibrary.GetExport(libraryHandle, "LightlessBc7f_GetVersion"));
            var encodeImage2D = Marshal.GetDelegateForFunctionPointer<LightlessBc7fEncodeImage2DDelegate>(
                NativeLibrary.GetExport(libraryHandle, "LightlessBc7f_EncodeImage2D"));

            _ = getVersion();
            bindings = new Bc7FNativeBindings(encodeImage2D,
                Marshal.GetDelegateForFunctionPointer<CreateBgraEncoderDelegate>(NativeLibrary.GetExport(libraryHandle, "LightlessBc7f_CreateBgraEncoder")),
                Marshal.GetDelegateForFunctionPointer<EncodeBgraPrefixDelegate>(NativeLibrary.GetExport(libraryHandle, "LightlessBc7f_EncodeBgraPrefix")),
                Marshal.GetDelegateForFunctionPointer<FreeBgraEncoderDelegate>(NativeLibrary.GetExport(libraryHandle, "LightlessBc7f_FreeBgraEncoder")),
                NativeLibrary.TryGetExport(libraryHandle, "LightlessBc7f_EncodeAssistedBgraPrefix", out nint assisted)
                    ? Marshal.GetDelegateForFunctionPointer<EncodeBgraPrefixDelegate>(assisted) : null);
            _libraryHandle = libraryHandle;
            failureReason = null;
            return true;
        }
        catch (EntryPointNotFoundException ex)
        {
            NativeLibrary.Free(libraryHandle);
            bindings = null;
            failureReason = $"Unable to bind bc7f.dll exports. Checked: {candidatePath}. Failure: {ex.Message}";
            return false;
        }
        catch
        {
            NativeLibrary.Free(libraryHandle);
            throw;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int LightlessBc7fGetVersionDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int LightlessBc7fEncodeImage2DDelegate(
        uint width,
        uint height,
        nint sourcePixels,
        uint sourceRowPitch,
        int sourceLayout,
        nint destinationPixels,
        uint destinationRowPitch,
        uint destinationSlicePitch);

    internal sealed class Bc7FNativeBindings
    {
        internal Bc7FNativeBindings(
            LightlessBc7fEncodeImage2DDelegate encodeImage2D,
            CreateBgraEncoderDelegate createBgra,
            EncodeBgraPrefixDelegate encodePrefix,
            FreeBgraEncoderDelegate freeBgra,
            EncodeBgraPrefixDelegate? encodeAssisted)
        {
            EncodeImage2D = encodeImage2D;
            CreateBgra = createBgra;
            EncodePrefix = encodePrefix;
            FreeBgra = freeBgra;
            EncodeAssisted = encodeAssisted;
        }

        internal LightlessBc7fEncodeImage2DDelegate EncodeImage2D { get; }
        internal CreateBgraEncoderDelegate CreateBgra { get; }
        internal EncodeBgraPrefixDelegate EncodePrefix { get; }
        internal EncodeBgraPrefixDelegate? EncodeAssisted { get; }
        internal FreeBgraEncoderDelegate FreeBgra { get; }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate nint CreateBgraEncoderDelegate(uint width, uint height);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int EncodeBgraPrefixDelegate(nint encoder, nint source, ulong availableBytes, nint output, ulong outputBytes);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void FreeBgraEncoderDelegate(nint encoder);
}
