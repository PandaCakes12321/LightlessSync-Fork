using Iced.Intel;

namespace LightlessSync.Interop.NativeCode;

internal static class NativeInstructionDecoder
{
    public static Instruction[] Decode(byte[] bytes, ulong address = 0)
    {
        var decoder = Decoder.Create(64, bytes, address);
        List<Instruction> instructions = [];
        while (decoder.IP < address + (ulong)bytes.Length)
        {
            decoder.Decode(out Instruction instruction);
            if (instruction.IsInvalid)
                throw new InvalidOperationException($"Invalid executable instruction at 0x{instruction.IP:X}");
            instructions.Add(instruction);
        }
        return instructions.ToArray();
    }
}
