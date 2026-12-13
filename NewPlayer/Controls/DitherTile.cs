namespace NewPlayer.Controls;

internal static class DitherTile
{
    public const int Side = 128;

    // Premultiplied BGRA. At a background level of 64, alpha 6 and RGB 0..3
    // give roughly +/-1.5 levels of monochrome noise without a color cast.
    public static byte[] Create()
    {
        var samples = new byte[Side * Side];
        new Random(781).NextBytes(samples);
        int At(int x, int y) => samples[(y & (Side - 1)) * Side + (x & (Side - 1))];

        var pixels = new byte[samples.Length * 4];
        for (int y = 0, i = 0; y < Side; y++)
        for (int x = 0; x < Side; x++, i += 4)
        {
            // Subtract the local average across tile boundaries to suppress visible clumps.
            int high = 4 * At(x, y) - At(x - 1, y) - At(x + 1, y) - At(x, y - 1) - At(x, y + 1);
            byte level = (byte)Math.Clamp((high + 512) >> 8, 0, 3);
            pixels[i] = pixels[i + 1] = pixels[i + 2] = level;
            pixels[i + 3] = 6;
        }
        return pixels;
    }
}
