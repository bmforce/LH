using System.Numerics;

namespace PythonTarFile.Compression;

internal static partial class Zstandard
{
    private static InvalidDataException Invalid(string field) => new($"Invalid Zstandard {field}.");

    private ref struct ForwardBits
    {
        private readonly ReadOnlySpan<byte> data;
        private int position;
        internal int Consumed => (position + 7) / 8;

        internal ForwardBits(ReadOnlySpan<byte> data) => this.data = data;

        internal uint Peek(int count)
        {
            if (count > data.Length * 8 - position)
                throw Invalid("FSE distribution");
            return ExtractBits(data, position, count);
        }

        internal uint Read(int count)
        {
            uint value = Peek(count);
            position += count;
            return value;
        }
    }

    private ref struct BackwardBits
    {
        private readonly ReadOnlySpan<byte> data;
        internal int Remaining { get; private set; }

        internal BackwardBits(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty || data[^1] == 0)
                throw Invalid("bitstream ending");
            this.data = data;
            Remaining = (data.Length - 1) * 8 + BitOperations.Log2(data[^1]);
        }

        internal uint Read(int count)
        {
            if (count > Remaining)
                throw Invalid("bitstream length");
            Remaining -= count;
            return ExtractBits(data, Remaining, count);
        }
    }

    private static uint ExtractBits(ReadOnlySpan<byte> data, int offset, int count)
    {
        if (count == 0)
            return 0;
        int first = offset >> 3, shift = offset & 7;
        int bytes = (shift + count + 7) >> 3;
        ulong word = 0;
        for (int i = 0; i < bytes; i++)
            word |= (ulong)data[first + i] << (8 * i);
        return (uint)((word >> shift) & ((1ul << count) - 1));
    }

    private readonly record struct FseEntry(int Symbol, int Bits, int Baseline);

    private sealed class FseTable
    {
        internal int Log { get; }
        private readonly FseEntry[] entries;

        internal FseTable(int symbol)
        {
            entries = [new(symbol, 0, 0)];
        }

        internal FseTable(ReadOnlySpan<int> weights, int log)
        {
            Log = log;
            int size = 1 << log;
            var symbols = new int[size];
            var next = new int[weights.Length];
            int high = size - 1;
            for (int symbol = 0; symbol < weights.Length; symbol++)
            {
                if (weights[symbol] == -1)
                {
                    symbols[high--] = symbol;
                    next[symbol] = 1;
                }
                else
                    next[symbol] = weights[symbol];
            }
            int stride = (size >> 1) + (size >> 3) + 3;
            int position = 0;
            for (int symbol = 0; symbol < weights.Length; symbol++)
            {
                for (int i = 0; i < weights[symbol]; i++)
                {
                    symbols[position] = symbol;
                    do { position = (position + stride) & (size - 1); }
                    while (position > high);
                }
            }
            if (position != 0)
                throw Invalid("FSE spread");
            entries = new FseEntry[size];
            for (int i = 0; i < size; i++)
            {
                int symbol = symbols[i];
                int state = next[symbol]++;
                int bits = log - BitOperations.Log2((uint)state);
                entries[i] = new FseEntry(symbol, bits, (state << bits) - size);
            }
        }

        internal FseEntry this[int index] => entries[index];

        internal static FseTable Read(ReadOnlySpan<byte> data, int maxSymbols, int maxLog, out int consumed)
        {
            var bits = new ForwardBits(data);
            int log = (int)bits.Read(4) + 5;
            if (log > maxLog)
                throw Invalid("FSE accuracy");
            var weights = new int[maxSymbols];
            int threshold = 1 << log;
            int remaining = threshold + 1;
            int count = 0, positive = 0;

            while (remaining > 1)
            {
                if (count >= weights.Length)
                    throw Invalid("FSE alphabet");
                int nBits = BitOperations.Log2((uint)threshold);
                int split = (threshold << 1) - 1 - remaining;
                int value = (int)bits.Peek(nBits);
                if (value < split)
                    bits.Read(nBits);
                else
                {
                    value = (int)bits.Read(nBits + 1);
                    if (value >= threshold)
                        value -= split;
                }

                int weight = value - 1;
                weights[count++] = weight;
                remaining -= Math.Abs(weight);
                if (weight != 0)
                    positive++;
                else
                {
                    int zeroes;
                    do
                    {
                        zeroes = (int)bits.Read(2);
                        count += zeroes;
                        if (count > maxSymbols)
                            throw Invalid("FSE zero run");
                    } while (zeroes == 3);
                }
                while (remaining < threshold && threshold > 1)
                    threshold >>= 1;
            }
            if (remaining != 1 || positive < 2)
                throw Invalid("FSE probabilities");
            consumed = bits.Consumed;
            return new FseTable(weights.AsSpan(0, count), log);
        }
    }

    private sealed class HuffmanTable
    {
        private readonly (byte Symbol, int Bits)[] codes;
        private readonly int depth;

        private HuffmanTable(ReadOnlySpan<byte> weights)
        {
            uint sum = 0;
            foreach (int value in weights)
            {
                if (value > 11)
                    throw Invalid("Huffman weight");
                if (value != 0)
                    sum += 1u << (value - 1);
            }
            if (sum == 0)
                throw Invalid("empty Huffman tree");
            depth = BitOperations.Log2(sum) + 1;
            uint remaining = (1u << depth) - sum;
            if (depth > 11 || !BitOperations.IsPow2(remaining))
                throw Invalid("Huffman tree");
            int last = BitOperations.Log2(remaining) + 1;
            codes = new (byte, int)[1 << depth];
            int index = 0;
            for (int value = 1; value <= depth; value++)
            {
                for (int symbol = 0; symbol < weights.Length; symbol++)
                    if (weights[symbol] == value)
                        Add(symbol);
                if (last == value)
                    Add(weights.Length);

                void Add(int symbol)
                {
                    int length = 1 << (value - 1);
                    if ((index & (length - 1)) != 0)
                        throw Invalid("Huffman alignment");
                    codes.AsSpan(index, length).Fill(((byte)symbol, depth + 1 - value));
                    index += length;
                }
            }
        }

        internal static HuffmanTable Read(ReadOnlySpan<byte> data, out int consumed)
        {
            if (data.IsEmpty)
                throw Invalid("Huffman header");
            int header = data[0];
            Span<byte> weights = stackalloc byte[255];
            int count;
            if (header >= 128)
            {
                count = header - 127;
                consumed = 1 + (count + 1) / 2;
                if (consumed > data.Length)
                    throw Invalid("Huffman weights");
                for (int i = 0; i < count; i++)
                    weights[i] = (byte)((data[1 + i / 2] >> (i % 2 == 0 ? 4 : 0)) & 15);
            }
            else
            {
                consumed = header + 1;
                if (consumed > data.Length)
                    throw Invalid("Huffman compressed weights");
                var frame = data[1..consumed];
                var table = FseTable.Read(frame, 12, 6, out int size);
                var bits = new BackwardBits(frame[size..]);
                int first = (int)bits.Read(table.Log);
                int second = (int)bits.Read(table.Log);
                count = 0;
                while (true)
                {
                    if (count >= weights.Length)
                        throw Invalid("Huffman weight count");
                    var entry = table[first];
                    weights[count++] = (byte)entry.Symbol;
                    if (entry.Bits > bits.Remaining)
                    {
                        if (count >= weights.Length)
                            throw Invalid("Huffman weight count");
                        weights[count++] = (byte)table[second].Symbol;
                        break;
                    }
                    (first, second) = (second, entry.Baseline + (int)bits.Read(entry.Bits));
                }
            }
            return new HuffmanTable(weights[..count]);
        }

        internal void Decode(ReadOnlySpan<byte> data, Span<byte> output)
        {
            var bits = new BackwardBits(data);
            int remaining = bits.Remaining;
            foreach (ref byte value in output)
            {
                int read = Math.Min(depth, remaining);
                uint prefix = ExtractBits(data, remaining - read, read) << (depth - read);
                var (symbol, length) = codes[prefix];
                if (length == 0 || length > remaining)
                    throw Invalid("Huffman stream");
                value = symbol;
                remaining -= length;
            }
            if (remaining != 0)
                throw Invalid("Huffman stream ending");
        }
    }
}
