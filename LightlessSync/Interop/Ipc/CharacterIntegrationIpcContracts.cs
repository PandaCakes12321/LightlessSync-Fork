using LightlessSync.Interop.Ipc.Framework;
using Pulsar.Api;

namespace LightlessSync.Interop.Ipc;

internal static class CharacterIntegrationIpcState
{
    public static bool IsMissingOrDisabled(IpcConnectionState state)
    {
        return state is IpcConnectionState.MissingPlugin or IpcConnectionState.PluginDisabled;
    }
}

// Capture methods return a complete value or throw when the plugin cannot provide one.
// Apply methods run synchronously on the framework thread after the caller validates the target.
internal interface ICharacterIntegrationIpc
{
    IpcConnectionState State { get; }
}

internal enum GlamourerReconcileResult
{
    Applied,
    Failed,

    /// <summary>
    /// Glamourer refused the change because another plugin (for example another sync plugin) holds the
    /// lock on this character. Retrying cannot succeed until that plugin lets go.
    /// </summary>
    LockedByOtherPlugin
}

internal interface IGlamourerCharacterIpc : ICharacterIntegrationIpc
{
    ValueTask<string> CaptureCustomizationAsync(nint address, CancellationToken cancellationToken);
    GlamourerReconcileResult ReconcileOnFrameworkThread(int objectIndex, string customization, Guid applicationId);
    bool TryRevertByObjectIndexOnFrameworkThread(int objectIndex, Guid applicationId);
    ValueTask<bool> TryRevertByNameAsync(string name, Guid applicationId);
}

internal interface ICustomizePlusCharacterIpc : ICharacterIntegrationIpc
{
    ValueTask<string> CaptureScaleAsync(nint address, CancellationToken cancellationToken);
    CustomizePlusMutationResult ReconcileOnFrameworkThread(int objectIndex, string scale, Guid? currentProfileId);
    ValueTask<bool> TryRevertByIdAsync(Guid profileId);
}

internal interface ISimpleHeelsCharacterIpc : ICharacterIntegrationIpc
{
    ValueTask<string> CaptureOffsetAsync(CancellationToken cancellationToken);
    bool TryApplyOnFrameworkThread(int objectIndex, string offset);
    bool TryRestoreOnFrameworkThread(int objectIndex);
}

internal interface IHonorificCharacterIpc : ICharacterIntegrationIpc
{
    ValueTask<string> CaptureTitleAsync(CancellationToken cancellationToken);
    bool TryApplyOnFrameworkThread(int objectIndex, string title);
    bool TryClearOnFrameworkThread(int objectIndex);
}

internal interface IMoodlesCharacterIpc : ICharacterIntegrationIpc
{
    ValueTask<string> CaptureStatusAsync(nint address, CancellationToken cancellationToken);
    string? GetStatusOnFrameworkThread(nint address);
    bool TrySetStatusOnFrameworkThread(nint address, string status);
}

internal interface IPetNamesCharacterIpc : ICharacterIntegrationIpc
{
    string CaptureNames();
    bool TryApplyOnFrameworkThread(string nonEmptyNames);
    bool TryClearOnFrameworkThread(int objectIndex);
}

internal interface IPulsarCharacterIpc : ICharacterIntegrationIpc
{
    PulsarPlayerData? CapturePlayerData();
    PulsarPlaybackHandle? TryApplyOnFrameworkThread(nint address, string currentPath, string? prefetchPath,
        string payload, PulsarPlaybackHandle? previous);
    bool TryClearOnFrameworkThread(nint address);
    ValueTask<bool> TryReleaseAsync(PulsarPlaybackHandle handle, CancellationToken cancellationToken);
}
