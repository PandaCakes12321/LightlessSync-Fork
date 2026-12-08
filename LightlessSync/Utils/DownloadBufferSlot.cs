namespace LightlessSync.Utils;

internal readonly record struct DownloadBufferSlot(byte[]? Buffer, long ReturnedAt, bool InUse = false)
{
    // a reserved spool slot stays occupied while the reader owns its buffer
    internal static readonly DownloadBufferSlot Reserved = new(null, 0, InUse: true);

    internal static void TrimIdle(Span<DownloadBufferSlot> slots, long expiredCutoff, long surplusCutoff, bool keepSecond)
    {
        int largest = -1;
        int secondLargest = -1;
        for (int i = 0; i < slots.Length; i++)
        {
            ref DownloadBufferSlot slot = ref slots[i];
            if (slot.InUse || slot.Buffer is not { } buffer)
                continue;

            if (slot.ReturnedAt <= expiredCutoff)
            {
                slot = default;
                continue;
            }

            int surplus = i;
            if (largest < 0 || buffer.Length > slots[largest].Buffer!.Length)
            {
                surplus = keepSecond ? secondLargest : largest;
                secondLargest = largest;
                largest = i;
            }
            else if (keepSecond && (secondLargest < 0 || buffer.Length > slots[secondLargest].Buffer!.Length))
            {
                surplus = secondLargest;
                secondLargest = i;
            }

            if (surplus >= 0 && slots[surplus].ReturnedAt <= surplusCutoff)
                slots[surplus] = default;
        }
    }
}
