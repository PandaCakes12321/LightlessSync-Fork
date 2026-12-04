using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LightlessSync.Services.TextureCompression;

/// <summary> Loads a texture codec and retains its exports for the lifetime of each native operation. </summary>
internal sealed class TextureNativeLibrary<TBindings>(string fileName, Func<NativeTextureExports, TBindings> bind)
    where TBindings : class
{
    private readonly Lock _sync = new();
    private LoadedLibrary? _library;
    private string? _failureReason;
    private LoadState _state;

    private enum LoadState : byte
    {
        Initial,
        Initialized,
        Unloaded,
    }

    internal void Initialize(string? baseDirectory)
    {
        lock (_sync)
        {
            if (_state != LoadState.Initialized)
                LoadLocked(baseDirectory);
        }
    }

    internal bool IsAvailable(out string? failureReason, Func<TBindings, bool>? supported = null)
    {
        lock (_sync)
            return GetSupportedLibraryLocked(out failureReason, supported) is not null;
    }

    /// <summary> Keeps the bound exports usable until the returned lease is disposed. </summary>
    internal Lease? TryAcquire(out string? failureReason, Func<TBindings, bool>? supported = null)
    {
        lock (_sync)
            return GetSupportedLibraryLocked(out failureReason, supported) is { } library ? new Lease(library) : null;
    }

    internal void Unload()
    {
        lock (_sync)
        {
            _state = LoadState.Unloaded;
            _failureReason = null;
            _library?.Dispose();
            _library = null;
        }
    }

    private LoadedLibrary? GetSupportedLibraryLocked(out string? failureReason, Func<TBindings, bool>? supported)
    {
        if (_state == LoadState.Initial)
            LoadLocked(null);

        failureReason = _failureReason;
        return _library is { } library && (supported is null || supported(library.Bindings)) ? library : null;
    }

    private void LoadLocked(string? baseDirectory)
    {
        _state = LoadState.Initialized;
        if (string.IsNullOrWhiteSpace(baseDirectory))
            baseDirectory = Path.GetDirectoryName(typeof(TextureNativeLibrary<TBindings>).Assembly.Location);
        var path = Path.Combine(string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory, fileName);
        if (!File.Exists(path))
        {
            _failureReason = $"Unable to load {fileName}. Checked: {path}";
            return;
        }

        nint handle = 0;
        try
        {
            handle = NativeLibrary.Load(path);
            _library = new LoadedLibrary(handle, bind(new NativeTextureExports(handle)));
            handle = 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or FileLoadException)
        {
            _failureReason = $"Unable to load {fileName}. Checked: {path}. Failure: {ex.Message}";
        }
        catch (EntryPointNotFoundException ex)
        {
            _failureReason = $"Unable to bind {fileName} exports. Checked: {path}. Failure: {ex.Message}";
        }
        finally
        {
            if (handle != 0)
                NativeLibrary.Free(handle);
        }
    }

    internal sealed class LoadedLibrary : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal LoadedLibrary(nint module, TBindings bindings) : base(ownsHandle: true)
        {
            SetHandle(module);
            Bindings = bindings;
        }

        internal TBindings Bindings { get; }

        protected override bool ReleaseHandle()
        {
            NativeLibrary.Free(handle);
            return true;
        }
    }

    internal sealed class Lease : IDisposable
    {
        private LoadedLibrary? _library;

        internal Lease(LoadedLibrary library)
        {
            bool acquired = false;
            library.DangerousAddRef(ref acquired);
            _library = library;
        }

        internal TBindings Bindings => _library?.Bindings ?? throw new ObjectDisposedException(nameof(Lease));

        public void Dispose() => Interlocked.Exchange(ref _library, null)?.DangerousRelease();
    }
}

internal readonly struct NativeTextureExports(nint library)
{
    internal T Get<T>(string name) where T : Delegate
        => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

    internal T? GetOptional<T>(string name) where T : Delegate
        => NativeLibrary.TryGetExport(library, name, out nint address)
            ? Marshal.GetDelegateForFunctionPointer<T>(address)
            : null;
}
