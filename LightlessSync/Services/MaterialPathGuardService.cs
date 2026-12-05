using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using InteropGenerator.Runtime;
using LightlessSync.Interop.NativeCode;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services
{
    /// <summary> rejects missing file names for materials before the game resolves the path </summary>
    internal sealed class MaterialPathGuardService(
        ILogger<MaterialPathGuardService> logger,
        IGameInteropProvider gameInteropProvider,
        ISigScanner sigScanner,
        IFramework framework) : IHostedService, IDisposable
    {
        private const string ResolveMtrlPathSignature = "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC 50 48 8B AC 24 ?? ?? ?? ?? 49 8B F0";
        private const string LoadMaterialsSignature = "40 53 55 41 56 48 81 EC 70 01 00 00";
        private const string UnloadModelSlotSignature = "48 89 5C 24 ?? 48 89 7C 24 ?? 41 56 48 83 EC 20 48 8B B9";
        private const uint FaceSlot = 11;
        private const long WarningIntervalMilliseconds = 30_000;

        private unsafe delegate nint LoadMaterialsDelegate(CharacterBase* drawObject, uint slotIndex);

        private Hook<CharacterBase.Delegates.ResolveMtrlPath>? _resolveMtrlPathHook;
        private Hook<LoadMaterialsDelegate>? _loadMaterialsHook;
        private unsafe delegate* unmanaged<CharacterBase*, uint, nint> _unloadModelSlot;
        private long _nextWarningTick;
        private long _nextFaceWarningTick;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await FrameworkThreadUtility.PrepareAndRunAsync(framework, ResolveAddresses, Install, cancellationToken)
                    .ConfigureAwait(false);
                logger.LogInformation("Enabled material filename safety check");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Material filename safety check could not be enabled");
            }
        }

        private (nint Resolve, nint Load, nint Unload) ResolveAddresses(CancellationToken token)
            => (sigScanner.ScanUniqueText(ResolveMtrlPathSignature, token),
                sigScanner.ScanUniqueText(LoadMaterialsSignature, token),
                sigScanner.ScanUniqueText(UnloadModelSlotSignature, token));

        private unsafe void Install((nint Resolve, nint Load, nint Unload) addresses)
        {
            try
            {
                _unloadModelSlot = (delegate* unmanaged<CharacterBase*, uint, nint>)addresses.Unload;
                _resolveMtrlPathHook = gameInteropProvider.HookFromAddress<CharacterBase.Delegates.ResolveMtrlPath>(
                    addresses.Resolve, ResolveMtrlPathDetour);
                _loadMaterialsHook = gameInteropProvider.HookFromAddress<LoadMaterialsDelegate>(addresses.Load, LoadMaterialsDetour);
                _loadMaterialsHook.Enable();
                _resolveMtrlPathHook.Enable();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            if (_resolveMtrlPathHook is { IsDisposed: false } hook)
                hook.Disable();
            if (_loadMaterialsHook is { IsDisposed: false } loadHook)
                loadHook.Disable();
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            _resolveMtrlPathHook?.Dispose();
            _loadMaterialsHook?.Dispose();
        }

        private unsafe nint LoadMaterialsDetour(CharacterBase* drawObject, uint slotIndex)
        {
            nint result;
            bool unloadFace;
            using (FaceMaterialLoadScope? scope = slotIndex == FaceSlot ? FaceMaterialLoadScope.Enter(drawObject) : null)
            {
                result = _loadMaterialsHook!.OriginalDisposeSafe(drawObject, slotIndex);
                unloadFace = scope?.ShouldUnloadFace == true;
            }

            if (!unloadFace)
                return result;

            // face rendering scans all materials without null checks so we wait before the loader finishes using the model pointer before unloading.
            _unloadModelSlot(drawObject, slotIndex);
            if (TryBeginWarning(ref _nextFaceWarningTick))
                logger.LogWarning("Removed face model because a material filename was missing (drawObject=0x{drawObject:X})", (nuint)drawObject);
            return nint.Zero;
        }

        internal unsafe CStringPointer ResolveMtrlPathDetour(
            CharacterBase* drawObject,
            byte* pathBuffer,
            nuint pathBufferSize,
            uint slotIndex,
            byte* materialFileName)
        {
            if (materialFileName != null)
                return _resolveMtrlPathHook!.OriginalDisposeSafe(drawObject, pathBuffer, pathBufferSize, slotIndex, materialFileName);

            FaceMaterialLoadScope.Reject(drawObject, slotIndex);
            if (TryBeginWarning(ref _nextWarningTick))
                logger.LogWarning(
                    "Skipped material resolution because its filename was missing (drawObject=0x{drawObject:X}, slotIndex={slotIndex})",
                    (nuint)drawObject, slotIndex);

            // the games loader clears pending material state when it's resolution returns a null.
            return default;
        }

        private static bool TryBeginWarning(ref long nextWarningTick)
        {
            long now = Environment.TickCount64;
            long next = Volatile.Read(ref nextWarningTick);
            return now >= next && Interlocked.CompareExchange(ref nextWarningTick, now + WarningIntervalMilliseconds, next) == next;
        }

        internal sealed unsafe class FaceMaterialLoadScope : IDisposable
        {
            [ThreadStatic] private static FaceMaterialLoadScope? _current;
            private readonly FaceMaterialLoadScope? _previous;
            private readonly nint _character;
            private bool _rejected;

            private FaceMaterialLoadScope(CharacterBase* drawObject)
            {
                _previous = _current;
                _character = (nint)drawObject;
            }

            public static FaceMaterialLoadScope Enter(CharacterBase* drawObject)
            {
                FaceMaterialLoadScope load = new(drawObject);
                _current = load;
                return load;
            }

            public bool ShouldUnloadFace => _rejected;

            public static void Reject(CharacterBase* drawObject, uint slotIndex)
            {
                if (slotIndex != FaceSlot || _current == null || _current._character != (nint)drawObject)
                    return;

                FaceMaterialLoadScope outermost = _current;
                for (FaceMaterialLoadScope? load = _current._previous; load != null; load = load._previous)
                {
                    if (load._character == (nint)drawObject)
                        outermost = load;
                }
                outermost._rejected = true;
            }

            public void Dispose()
                => Exit(this);

            private static void Exit(FaceMaterialLoadScope load)
                => _current = load._previous;
        }
    }
}