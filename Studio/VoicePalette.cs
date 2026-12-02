using System.Buffers.Binary;
using System.Security.Cryptography;
using Windows.UI;

namespace QwenTtsStudio;

internal static class VoicePalette
{
    private static readonly double[] Lightness = [0.82, 0.76, 0.88];
    internal static readonly Color Unassigned = Color.FromArgb(255, 164, 170, 182);

    public static Dictionary<Guid, Color> Create(IEnumerable<Guid> ids)
    {
        var result = new Dictionary<Guid, Color>();
        foreach (var id in ids.Distinct().Order())
        {
            var hash = SHA256.HashData(id.ToByteArray());
            var hue = BinaryPrimitives.ReadUInt32LittleEndian(hash) * (360.0 / (uint.MaxValue + 1.0));
            var saturation = 0.52 + hash[4] / 255.0 * 0.14;
            var best = Unassigned;
            var bestDistance = -1;
            for (var index = 0; index < 144; index++)
            {
                var candidate = SoftColor((hue + index * 137.507764) % 360, saturation,
                    Lightness[(index / 24) % Lightness.Length]);
                var distance = Distance(candidate, Unassigned);
                foreach (var used in result.Values)
                    distance = Math.Min(distance, Distance(candidate, used));
                if (distance > bestDistance)
                {
                    best = candidate;
                    bestDistance = distance;
                }
                if (distance >= 7_000) break;
            }
            if (bestDistance <= 0)
            {
                // Preserve uniqueness even if a large collection has exhausted the preferred shades.
                var used = result.Values.ToHashSet();
                for (var seed = (int)BinaryPrimitives.ReadUInt16LittleEndian(hash.AsSpan(5)); ; seed++)
                {
                    var value = seed % (90 * 90 * 90);
                    best = Color.FromArgb(255, (byte)(154 + value % 90), (byte)(154 + value / 90 % 90), (byte)(154 + value / 8100));
                    if (best != Unassigned && !used.Contains(best)) break;
                }
            }
            result[id] = best;
        }
        return result;
    }

    private static int Distance(Color left, Color right)
    {
        var red = left.R - right.R;
        var green = left.G - right.G;
        var blue = left.B - right.B;
        return 2 * red * red + 4 * green * green + 3 * blue * blue;
    }

    private static Color SoftColor(double hue, double saturation, double lightness)
    {
        var chroma = (1 - Math.Abs(2 * lightness - 1)) * saturation;
        var sector = hue / 60;
        var intermediate = chroma * (1 - Math.Abs(sector % 2 - 1));
        var (red, green, blue) = ((int)sector) switch
        {
            0 => (chroma, intermediate, 0.0),
            1 => (intermediate, chroma, 0.0),
            2 => (0.0, chroma, intermediate),
            3 => (0.0, intermediate, chroma),
            4 => (intermediate, 0.0, chroma),
            _ => (chroma, 0.0, intermediate)
        };
        var offset = lightness - chroma / 2;
        byte Channel(double value) => (byte)Math.Round((value + offset) * 255);
        return Color.FromArgb(255, Channel(red), Channel(green), Channel(blue));
    }
}
