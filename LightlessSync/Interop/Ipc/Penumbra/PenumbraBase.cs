using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;

namespace LightlessSync.Interop.Ipc.Penumbra;

public abstract class PenumbraBase(IpcServiceBase owner, DalamudUtilService dalamudUtil)
    : IpcInteropBase(owner)
{
    protected DalamudUtilService DalamudUtil { get; } = dalamudUtil;
}
