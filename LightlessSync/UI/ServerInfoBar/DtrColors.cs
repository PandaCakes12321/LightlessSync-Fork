using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Utility;

namespace LightlessSync.UI;

public readonly record struct DtrColors(uint Foreground = default, uint Glow = default)
{
    internal DtrColors SwapChannels() => new(Swap(Foreground), Swap(Glow));
    private static uint Swap(uint color) => ((color & 0xFFu) << 16) | (color & 0xFF00u) | ((color >> 16) & 0xFFu);

    internal SeString Format(string text)
    {
        if (this == default)
            return text;

        using var builder = new RentedSeStringBuilder();
        if (Foreground != 0)
            builder.PushColorRgba(Foreground);
        if (Glow != 0)
            builder.PushEdgeColorRgba(Glow);
        builder.Append(text);
        if (Glow != 0)
            builder.PopEdgeColor();
        if (Foreground != 0)
            builder.PopColor();
        return SeString.Parse(builder.GetViewAsSpan());
    }
}
