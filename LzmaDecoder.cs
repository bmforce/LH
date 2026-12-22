namespace PythonTarFile.Compression;

// The probability model is shared by the LZMA encoder and decoder. LZMA2 owns reset boundaries.
internal sealed class LzmaModel
{
    private const int LiteralTreeSize = 0x300;
    internal readonly ushort[] IsMatch = new ushort[12 * 16];
    internal readonly ushort[] IsRep = new ushort[12];
    internal readonly ushort[] IsRep0 = new ushort[12];
    internal readonly ushort[] IsRep1 = new ushort[12];
    internal readonly ushort[] IsRep2 = new ushort[12];
    internal readonly ushort[] IsRep0Long = new ushort[12 * 16];
    internal readonly ushort[] DistanceSlots = new ushort[4 * 64];
    internal readonly ushort[] DistanceModels = new ushort[114];
    internal readonly ushort[] DistanceAlignment = new ushort[16];
    internal readonly LengthModel MatchLength = new();
    internal readonly LengthModel RepLength = new();
    private ushort[] literals = [];
    private int literalContext, literalPositionMask, literalPositionBits;
    internal int PosMask;
    internal int State;

    internal void SetProperties(int value)
    {
        if (value >= 225)
            throw new InvalidDataException("Invalid LZMA properties.");
        literalContext = value % 9;
        value /= 9;
        literalPositionBits = value % 5;
        if (literalContext + literalPositionBits > 4)
            throw new InvalidDataException("Invalid LZMA2 literal context.");
        literalPositionMask = (1 << literalPositionBits) - 1;
        PosMask = (1 << (value / 5)) - 1;
        literals = new ushort[LiteralTreeSize << (literalContext + literalPositionBits)];
        Reset();
    }

    internal void Reset()
    {
        foreach (var tree in new[] { IsMatch, IsRep, IsRep0, IsRep1, IsRep2, IsRep0Long,
                     DistanceSlots, DistanceModels, DistanceAlignment, literals })
            Array.Fill(tree, (ushort)1024);
        MatchLength.Reset();
        RepLength.Reset();
        State = 0;
    }

    internal Span<ushort> Literal(long position, byte previous)
    {
        int context = (((int)position & literalPositionMask) << literalContext) + (previous >> (8 - literalContext));
        return literals.AsSpan(LiteralTreeSize * context, LiteralTreeSize);
    }

    internal void AfterLiteral() => State = State < 4 ? 0 : State < 10 ? State - 3 : State - 6;
    internal void AfterMatch() => State = State < 7 ? 7 : 10;
    internal void AfterRep() => State = State < 7 ? 8 : 11;
    internal void AfterShortRep() => State = State < 7 ? 9 : 11;

    internal sealed class LengthModel
    {
        internal readonly ushort[] Choice = new ushort[2];
        internal readonly ushort[] Low = new ushort[16 * 8];
        internal readonly ushort[] Mid = new ushort[16 * 8];
        internal readonly ushort[] High = new ushort[256];

        internal void Reset()
        {
            Array.Fill(Choice, (ushort)1024);
            Array.Fill(Low, (ushort)1024);
            Array.Fill(Mid, (ushort)1024);
            Array.Fill(High, (ushort)1024);
        }
    }
}

internal ref struct LzmaRangeReader
{
    private readonly ReadOnlySpan<byte> input;
    private int cursor;
    private uint range;
    private uint code;

    internal LzmaRangeReader(ReadOnlySpan<byte> input)
    {
        if (input.Length < 5 || input[0] != 0)
            throw new InvalidDataException("Invalid LZMA range header.");
        this.input = input;
        cursor = 5;
        range = uint.MaxValue;
        code = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(input[1..5]);
    }

    internal bool Complete => code == 0 && cursor == input.Length;

    internal int Bit(ref ushort chance)
    {
        uint bound = (range >> 11) * chance;
        int bit;
        if (code < bound)
        {
            range = bound;
            chance += (ushort)((2048 - chance) >> 5);
            bit = 0;
        }
        else
        {
            range -= bound;
            code -= bound;
            chance -= (ushort)(chance >> 5);
            bit = 1;
        }
        Normalize();
        return bit;
    }

    internal uint Direct(int count)
    {
        uint value = 0;
        while (count-- > 0)
        {
            range >>= 1;
            value <<= 1;
            if (code >= range)
            {
                code -= range;
                value |= 1;
            }
            Normalize();
        }
        return value;
    }

    private void Normalize()
    {
        if (range >= 1u << 24)
            return;
        if (cursor == input.Length)
            throw new EndOfStreamException("Truncated LZMA range stream.");
        range <<= 8;
        code = (code << 8) | input[cursor++];
    }

    internal int Tree(Span<ushort> tree, int size)
    {
        int symbol = 1;
        while (symbol < size)
            symbol = (symbol << 1) | Bit(ref tree[symbol]);
        return symbol - size;
    }

    internal uint Reverse(Span<ushort> tree, int offset, int count)
    {
        int node = 1;
        uint value = 0;
        for (int i = 0; i < count; i++)
        {
            int bit = Bit(ref tree[offset + node]);
            node = (node << 1) | bit;
            value |= (uint)bit << i;
        }
        return value;
    }

    internal int Length(LzmaModel.LengthModel model, int position)
    {
        if (Bit(ref model.Choice[0]) == 0)
            return 2 + Tree(model.Low.AsSpan(position * 8, 8), 8);
        if (Bit(ref model.Choice[1]) == 0)
            return 10 + Tree(model.Mid.AsSpan(position * 8, 8), 8);
        return 18 + Tree(model.High, 256);
    }
}

internal sealed class LzmaDecoder(CodecWindow window)
{
    private readonly LzmaModel model = new();
    private uint rep0, rep1, rep2, rep3;

    internal void Reset(int? properties = null)
    {
        if (properties.HasValue)
            model.SetProperties(properties.Value);
        else
            model.Reset();
        rep0 = rep1 = rep2 = rep3 = 0;
    }

    internal void Decode(ReadOnlySpan<byte> compressed, Span<byte> output)
    {
        var range = new LzmaRangeReader(compressed);
        int pos = 0;
        while (pos < output.Length)
        {
            long produced = window.Produced;
            int positionState = (int)produced & model.PosMask;
            int stateIndex = model.State * 16 + positionState;
            if (range.Bit(ref model.IsMatch[stateIndex]) == 0)
            {
                var tree = model.Literal(produced, produced == 0 ? (byte)0 : window.Back(1));
                int value = 1;
                if (model.State >= 7)
                {
                    int matchByte = window.Back((long)rep0 + 1);
                    while (value < 256)
                    {
                        int match = (matchByte >> 7) & 1;
                        matchByte <<= 1;
                        int bit = range.Bit(ref tree[((1 + match) << 8) + value]);
                        value = (value << 1) | bit;
                        if (match != bit)
                            break;
                    }
                }
                while (value < 256)
                    value = (value << 1) | range.Bit(ref tree[value]);
                output[pos++] = (byte)value;
                window.Add((byte)value);
                model.AfterLiteral();
                continue;
            }

            int length;
            if (range.Bit(ref model.IsRep[model.State]) == 0)
            {
                (rep1, rep2, rep3) = (rep0, rep1, rep2);
                length = range.Length(model.MatchLength, positionState);
                int lengthState = Math.Min(length - 2, 3);
                int slot = range.Tree(model.DistanceSlots.AsSpan(lengthState * 64, 64), 64);
                rep0 = (uint)slot;
                if (slot >= 4)
                {
                    int bits = (slot >> 1) - 1;
                    rep0 = (uint)(2 | (slot & 1)) << bits;
                    rep0 += slot < 14
                        ? range.Reverse(model.DistanceModels, (int)rep0 - slot - 1, bits)
                        : (range.Direct(bits - 4) << 4) + range.Reverse(model.DistanceAlignment, 0, 4);
                }
                model.AfterMatch();
            }
            else
            {
                int choice = range.Bit(ref model.IsRep0[model.State]);
                if (choice == 0 && range.Bit(ref model.IsRep0Long[stateIndex]) == 0)
                {
                    length = 1;
                    model.AfterShortRep();
                }
                else
                {
                    if (choice != 0)
                        RotateRepeatDistance(ref range);
                    length = range.Length(model.RepLength, positionState);
                    model.AfterRep();
                }
            }
            if (length > output.Length - pos)
                throw new InvalidDataException("LZMA match exceeds its chunk.");
            for (int i = 0; i < length; i++)
            {
                byte value = window.Back((long)rep0 + 1);
                output[pos++] = value;
                window.Add(value);
            }
        }
        if (!range.Complete)
            throw new InvalidDataException("Invalid LZMA range termination.");
    }

    private void RotateRepeatDistance(ref LzmaRangeReader range)
    {
        uint distance;
        if (range.Bit(ref model.IsRep1[model.State]) == 0)
            distance = rep1;
        else if (range.Bit(ref model.IsRep2[model.State]) == 0)
        {
            distance = rep2;
            rep2 = rep1;
        }
        else
        {
            distance = rep3;
            (rep2, rep3) = (rep1, rep2);
        }
        (rep0, rep1) = (distance, rep0);
    }
}
