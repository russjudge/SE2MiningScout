namespace SE2MiningScout;

/// <summary>
/// Recolours the game's own GPS marker icon (a coloured hexagon round a white pin) to a marker's colour: the rim
/// becomes exactly that colour, the inside a darker shade of it, and the pin stays white. The game draws a marker's
/// icon as it is - only the name, the distance and the off-screen arrow take the marker's colour - so the colour has to
/// be in the picture itself. Plain bytes: the icon is an uncompressed RGBA DDS texture with its mip levels, straight
/// (not premultiplied) alpha; every level is recoloured pixel by pixel.
/// </summary>
internal static class MarkerTint
{
    /// <summary>"DDS ", the 124-byte header and the 20-byte DX10 header.</summary>
    private const int HeaderSize = 148;
    private const int Rgba8 = 28, Rgba8Srgb = 29;

    /// <summary>The recoloured copy, or null (with why) if the icon isn't one this knows how to recolour.</summary>
    public static byte[]? Recolour(byte[] dds, byte red, byte green, byte blue, out string why)
    {
        why = "";
        if (dds.Length < HeaderSize || dds[0] != 'D' || dds[1] != 'D' || dds[2] != 'S' || dds[3] != ' ')
        {
            why = "it isn't a DDS texture";
            return null;
        }
        if (dds[84] != 'D' || dds[85] != 'X' || dds[86] != '1' || dds[87] != '0')
        {
            why = "it isn't a DX10 DDS texture";
            return null;
        }
        int format = BitConverter.ToInt32(dds, 128);
        if (format != Rgba8 && format != Rgba8Srgb)
        {
            why = $"its pixel format is {format}, not plain RGBA";
            return null;
        }
        int height = BitConverter.ToInt32(dds, 12), width = BitConverter.ToInt32(dds, 16);
        long top = (long)width * height * 4;
        if (width <= 0 || height <= 0 || dds.Length < HeaderSize + top || (dds.Length - HeaderSize) % 4 != 0)
        {
            why = $"its size ({width} x {height}, {dds.Length} bytes) doesn't add up";
            return null;
        }

        // The stock colour, from the full-size level: how saturated it is (the same all over: the rim and the inside are
        // one colour at two brightnesses) and how bright the rim is (the brightest of it).
        var saturations = new int[101];
        var values = new int[256];
        int coloured = 0;
        for (long i = HeaderSize; i < HeaderSize + top; i += 4)
        {
            if (dds[i + 3] < 250)
                continue;
            int max = Math.Max(dds[i], Math.Max(dds[i + 1], dds[i + 2])), min = Math.Min(dds[i], Math.Min(dds[i + 1], dds[i + 2]));
            if (max == 0 || (max - min) * 10 < max * 3)
                continue; // the white pin, or near enough
            saturations[(max - min) * 100 / max]++;
            values[max]++;
            coloured++;
        }
        if (coloured < 100)
        {
            why = "it has no coloured part to recolour";
            return null;
        }
        double saturation = Percentile(saturations, coloured, 0.5) / 100.0;
        double rim = Percentile(values, coloured, 0.97) / 255.0;

        var output = (byte[])dds.Clone();
        double r = red / 255.0, g = green / 255.0, b = blue / 255.0;
        for (int i = HeaderSize; i + 3 < output.Length; i += 4)
        {
            if (output[i + 3] == 0)
                continue;
            double max = Math.Max(output[i], Math.Max(output[i + 1], output[i + 2])) / 255.0;
            double min = Math.Min(output[i], Math.Min(output[i + 1], output[i + 2])) / 255.0;
            // Each pixel is the stock colour (at some brightness) mixed with white: split it into the two.
            double tint = Math.Min((max - min) / saturation, 1);
            double white = Math.Clamp(max - tint, 0, 1);
            tint = Math.Min(tint, 1 - white);
            output[i] = Channel(tint * r / rim + white);
            output[i + 1] = Channel(tint * g / rim + white);
            output[i + 2] = Channel(tint * b / rim + white);
        }
        return output;
    }

    private static byte Channel(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);

    /// <summary>The bucket below which this share of the counted pixels falls.</summary>
    private static int Percentile(int[] histogram, int total, double share)
    {
        long seen = 0;
        for (int i = 0; i < histogram.Length; i++)
        {
            seen += histogram[i];
            if (seen >= total * share)
                return Math.Max(i, 1);
        }
        return histogram.Length - 1;
    }
}
