using System.Buffers.Binary;
using System.Numerics;

namespace QwenTtsStudio;

internal sealed class WaveformPeaks
{
    internal readonly record struct Peak(short Min, short Max)
    {
        public static Peak Empty => new(short.MaxValue, short.MinValue);
        public Peak Merge(Peak other) => new(Math.Min(Min, other.Min), Math.Max(Max, other.Max));
        public Peak Include(short sample) => new(Math.Min(Min, sample), Math.Max(Max, sample));
    }

    private readonly Peak[] tree;
    private int Buckets => tree.Length / 2;
    public int Bytes => tree.Length * 4;

    private WaveformPeaks(int buckets) => tree = new Peak[buckets * 2];

    public Peak[] CreateOverview()
    {
        var count = Math.Min(Buckets, 16);
        return tree.AsSpan(count, count).ToArray();
    }

    public static Peak ReadOverview(Peak[] overview, double start, double end)
    {
        var left = Math.Clamp((int)(start * overview.Length), 0, overview.Length - 1);
        var right = Math.Clamp((int)Math.Ceiling(end * overview.Length), left + 1, overview.Length);
        var result = Peak.Empty;
        for (var bucket = left; bucket < right; bucket++) result = result.Merge(overview[bucket]);
        return result;
    }

    public Peak ReadRange(double start, double end)
    {
        var left = Math.Clamp((int)(start * Buckets), 0, Buckets - 1);
        var right = Math.Clamp((int)Math.Ceiling(end * Buckets), left + 1, Buckets);
        var result = Peak.Empty;
        for (left += Buckets, right += Buckets; left < right; left /= 2, right /= 2)
        {
            if ((left & 1) != 0) result = result.Merge(tree[left++]);
            if ((right & 1) != 0) result = result.Merge(tree[--right]);
        }
        return result;
    }

    public static WaveformPeaks? Read(ReadOnlySpan<byte> wav)
    {
        if (wav.Length < 12 || !wav[..4].SequenceEqual("RIFF"u8) || !wav[8..12].SequenceEqual("WAVE"u8))
            return null;

        ReadOnlySpan<byte> format = default, audio = default;
        for (var offset = 12; offset + 8 <= wav.Length;)
        {
            var length = BinaryPrimitives.ReadUInt32LittleEndian(wav[(offset + 4)..]);
            if (length > wav.Length - offset - 8) return null;
            if (wav.Slice(offset, 4).SequenceEqual("fmt "u8)) format = wav.Slice(offset + 8, (int)length);
            if (wav.Slice(offset, 4).SequenceEqual("data"u8)) audio = wav.Slice(offset + 8, (int)length);
            if (format.Length >= 16 && !audio.IsEmpty) break;
            offset += 8 + (int)length + ((int)length & 1);
        }
        if (format.Length < 16 || audio.IsEmpty) return null;

        var encoding = BinaryPrimitives.ReadUInt16LittleEndian(format);
        if (encoding == 0xfffe && format.Length >= 40)
            encoding = BinaryPrimitives.ReadUInt16LittleEndian(format[24..]);
        var channels = BinaryPrimitives.ReadUInt16LittleEndian(format[2..]);
        var rate = BinaryPrimitives.ReadUInt32LittleEndian(format[4..]);
        var alignment = BinaryPrimitives.ReadUInt16LittleEndian(format[12..]);
        var bits = BinaryPrimitives.ReadUInt16LittleEndian(format[14..]);
        if (channels == 0 || rate == 0 || alignment == 0 || channels * (bits / 8) > alignment ||
            !(encoding == 1 && bits is 8 or 16 or 24 or 32 || encoding == 3 && bits is 32 or 64)) return null;

        var frames = audio.Length / alignment;
        if (frames == 0) return null;
        var target = (uint)Math.Clamp((long)Math.Ceiling(frames * 320.0 / rate), 1, 16_384);
        var buckets = (int)Math.Min(BitOperations.RoundUpToPowerOf2(target), 1u << BitOperations.Log2((uint)frames));
        var peaks = new WaveformPeaks(buckets);
        var bytes = bits / 8;
        var end = 0;
        for (var bucket = 0; bucket < buckets; bucket++)
        {
            var start = end;
            end = (int)((long)(bucket + 1) * frames / buckets) * alignment;
            var peak = Peak.Empty;
            if (encoding == 1 && bits == 16 && channels * bytes == alignment)
            {
                for (var i = start; i < end; i += 2)
                    peak = peak.Include(BinaryPrimitives.ReadInt16LittleEndian(audio[i..]));
            }
            else
            {
                for (var frame = start; frame < end; frame += alignment)
                    for (var channel = 0; channel < channels; channel++)
                        peak = peak.Include(ReadSample(audio[(frame + channel * bytes)..], encoding, bits));
            }
            peaks.tree[buckets + bucket] = peak;
        }
        for (var node = buckets - 1; node > 0; node--)
            peaks.tree[node] = peaks.tree[2 * node].Merge(peaks.tree[2 * node + 1]);
        return peaks;
    }

    private static short ReadSample(ReadOnlySpan<byte> audio, int encoding, int bits)
    {
        if (encoding == 3)
        {
            var value = bits == 32 ? BinaryPrimitives.ReadSingleLittleEndian(audio) : BinaryPrimitives.ReadDoubleLittleEndian(audio);
            return double.IsFinite(value) ? (short)(Math.Clamp(value, -1, 1) * short.MaxValue) : (short)0;
        }
        return bits switch
        {
            8 => (short)((audio[0] - 128) << 8),
            16 => BinaryPrimitives.ReadInt16LittleEndian(audio),
            24 => BinaryPrimitives.ReadInt16LittleEndian(audio[1..]),
            _ => BinaryPrimitives.ReadInt16LittleEndian(audio[2..])
        };
    }
}
