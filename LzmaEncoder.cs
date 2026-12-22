using System.Numerics;

namespace PythonTarFile.Compression;

internal sealed class LzmaRangeWriter(Stream output)
{
    private uint range = uint.MaxValue;
    private ulong low;
    private byte cache;
    private uint pending = 1;

    internal void Bit(ref ushort chance, int bit)
    {
        uint bound = (range >> 11) * chance;
        if (bit == 0)
        {
            range = bound;
            chance += (ushort)((2048 - chance) >> 5);
        }
        else
        {
            low += bound;
            range -= bound;
            chance -= (ushort)(chance >> 5);
        }
        Normalize();
    }

    internal void Direct(uint value, int count)
    {
        while (count-- > 0)
        {
            range >>= 1;
            if (((value >> count) & 1) != 0)
                low += range;
            Normalize();
        }
    }

    private void Normalize()
    {
        if (range < 1u << 24)
        {
            range <<= 8;
            ShiftLow();
        }
    }

    private void ShiftLow()
    {
        uint head = (uint)low;
        uint carry = (uint)(low >> 32);
        if (head < 0xff000000 || carry != 0)
        {
            byte item = cache;
            do
            {
                output.WriteByte((byte)(item + carry));
                item = 255;
            } while (--pending != 0);
            cache = (byte)(head >> 24);
        }
        pending++;
        low = head << 8;
    }

    internal void Finish()
    {
        for (int i = 0; i < 5; i++)
            ShiftLow();
    }

    internal void Tree(Span<ushort> tree, int bits, int value)
    {
        int node = 1;
        while (bits-- > 0)
        {
            int bit = (value >> bits) & 1;
            Bit(ref tree[node], bit);
            node = (node << 1) | bit;
        }
    }

    internal void Reverse(Span<ushort> tree, int offset, int count, uint value)
    {
        int node = 1;
        for (int i = 0; i < count; i++)
        {
            int bit = (int)((value >> i) & 1);
            Bit(ref tree[offset + node], bit);
            node = (node << 1) | bit;
        }
    }

    internal void Length(LzmaModel.LengthModel model, int position, int value)
    {
        value -= 2;
        Bit(ref model.Choice[0], value < 8 ? 0 : 1);
        if (value < 8)
        {
            Tree(model.Low.AsSpan(position * 8, 8), 3, value);
            return;
        }
        Bit(ref model.Choice[1], value < 16 ? 0 : 1);
        if (value < 16)
            Tree(model.Mid.AsSpan(position * 8, 8), 3, value - 8);
        else
            Tree(model.High, 8, value - 16);
    }
}

internal static class LzmaEncoder
{
    internal const byte Properties = 0x5d;

    internal static byte[] Encode(ReadOnlySpan<byte> data)
    {
        using var compressed = new MemoryStream();
        var range = new LzmaRangeWriter(compressed);
        var model = new LzmaModel();
        model.SetProperties(Properties);
        var previousAt = new int[8192];
        Array.Fill(previousAt, -1);
        uint distance = 0;

        for (int position = 0; position < data.Length;)
        {
            int count = 0, start = -1;
            if (position + 2 < data.Length)
            {
                int hash = Hash(data[position..]);
                start = previousAt[hash];
                previousAt[hash] = position;
                if (start >= 0)
                {
                    int limit = Math.Min(273, data.Length - position);
                    while (count < limit && data[start + count] == data[position + count])
                        count++;
                }
            }

            int positionState = position & model.PosMask;
            int stateIndex = model.State * 16 + positionState;
            if (count >= 3)
            {
                range.Bit(ref model.IsMatch[stateIndex], 1);
                range.Bit(ref model.IsRep[model.State], 0);
                range.Length(model.MatchLength, positionState, count);
                distance = (uint)(position - start - 1);
                EncodeDistance(range, model, distance, Math.Min(count - 2, 3));
                model.AfterMatch();
                for (int i = 1; i < count && position + i + 2 < data.Length; i++)
                    previousAt[Hash(data[(position + i)..])] = position + i;
                position += count;
            }
            else
            {
                range.Bit(ref model.IsMatch[stateIndex], 0);
                var tree = model.Literal(position, position == 0 ? (byte)0 : data[position - 1]);
                int literal = data[position];
                if (model.State < 7)
                    range.Tree(tree, 8, literal);
                else
                    MatchedLiteral(range, tree, literal, data[position - (int)distance - 1]);
                model.AfterLiteral();
                position++;
            }
        }
        range.Finish();
        return compressed.ToArray();
    }

    private static int Hash(ReadOnlySpan<byte> data) => ((data[0] * 257 + data[1]) * 257 + data[2]) & 8191;

    private static void EncodeDistance(LzmaRangeWriter range, LzmaModel model, uint distance, int state)
    {
        int top = BitOperations.Log2(distance);
        int slot = distance < 4 ? (int)distance : (top << 1) + (int)((distance >> (top - 1)) & 1);
        range.Tree(model.DistanceSlots.AsSpan(state * 64, 64), 6, slot);
        if (slot < 4)
            return;
        int bits = (slot >> 1) - 1;
        uint first = (uint)(2 | (slot & 1)) << bits;
        uint suffix = distance - first;
        if (slot < 14)
            range.Reverse(model.DistanceModels, (int)first - slot - 1, bits, suffix);
        else
        {
            range.Direct(suffix >> 4, bits - 4);
            range.Reverse(model.DistanceAlignment, 0, 4, suffix);
        }
    }

    private static void MatchedLiteral(LzmaRangeWriter range, Span<ushort> tree, int literal, int matchByte)
    {
        int node = 1;
        bool matched = true;
        for (int i = 7; i >= 0; i--)
        {
            int bit = (literal >> i) & 1;
            int match = (matchByte >> i) & 1;
            int context = matched ? (1 + match) << 8 : 0;
            range.Bit(ref tree[context + node], bit);
            matched &= match == bit;
            node = (node << 1) | bit;
        }
    }
}
