using System.Runtime.InteropServices;

namespace LightlessSync.Platform
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct IoStatusBlock
    {
        public nint Status;
        public nuint Information;
    }
}
