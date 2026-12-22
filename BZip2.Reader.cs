using System.Numerics;

namespace PythonTarFile.Compression;

internal static partial class BZip2
{
    private const uint BlockMagic1 = 0x314159;
    private const uint BlockMagic2 = 0x265359;
    private const uint EndMagic1 = 0x177245;
    private const uint EndMagic2 = 0x385090;
    private const int GroupSize = 50;
    private static readonly uint[] CrcTable = CreateCrcTable();

    private static uint[] CreateCrcTable()
    {
        var result = new uint[256];
        for (int i = 0; i < result.Length; i++)
        {
            uint crc = (uint)i << 24;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc << 1) ^ ((crc & 0x80000000) != 0 ? 0x04c11db7u : 0);
            result[i] = crc;
        }
        return result;
    }

    private static InvalidDataException Invalid(string field) => new($"Invalid BZip2 {field}.");
    private static uint UpdateCrc(uint crc, byte value) => (crc << 8) ^ CrcTable[(crc >> 24) ^ value];

    private sealed class BitReader(Stream source)
    {
        private uint bits;
        private int buffered;

        internal int Read(int count)
        {
            while (buffered < count)
            {
                bits = (bits << 8) | (uint)CodecIo.Byte(source);
                buffered += 8;
            }
            buffered -= count;
            return (int)((bits >> buffered) & ((1u << count) - 1));
        }

        internal uint ReadUInt32() => ((uint)Read(16) << 16) | (uint)Read(16);
        internal void Align() => buffered = 0;
    }

    private sealed class BitWriter(Stream output)
    {
        private ulong bits;
        private int buffered;

        internal void Write(int count, uint value)
        {
            bits = (bits << count) | value;
            buffered += count;
            while (buffered >= 8)
            {
                buffered -= 8;
                output.WriteByte((byte)(bits >> buffered));
            }
        }

        internal void Align()
        {
            if (buffered != 0)
                Write(8 - buffered, 0);
        }
    }

    private sealed class Huffman
    {
        private const int MaxBits = 20;
        private readonly int[] counts = new int[MaxBits + 1];
        private readonly int[] firstCode = new int[MaxBits + 1];
        private readonly int[] firstSymbol = new int[MaxBits + 1];
        private readonly int[] ordered;
        private readonly int maxLength;
        internal int[] Codes { get; }

        internal Huffman(int[] lengths)
        {
            foreach (int length in lengths)
            {
                if (length is < 1 or > MaxBits)
                    throw Invalid("Huffman length");
                counts[length]++;
                maxLength = Math.Max(maxLength, length);
            }
            for (int length = 1; length <= maxLength; length++)
            {
                firstCode[length] = (firstCode[length - 1] + counts[length - 1]) << 1;
                firstSymbol[length] = firstSymbol[length - 1] + counts[length - 1];
                if (firstCode[length] + counts[length] > (1 << length))
                    throw Invalid("Huffman tree");
            }
            ordered = new int[lengths.Length];
            Codes = new int[lengths.Length];
            var next = new int[maxLength + 1];
            for (int symbol = 0; symbol < lengths.Length; symbol++)
            {
                int length = lengths[symbol];
                ordered[firstSymbol[length] + next[length]] = symbol;
                Codes[symbol] = firstCode[length] + next[length]++;
            }
        }

        internal int Read(BitReader reader)
        {
            int code = 0;
            for (int length = 1; length <= maxLength; length++)
            {
                code = (code << 1) | reader.Read(1);
                int index = code - firstCode[length];
                if ((uint)index < counts[length])
                    return ordered[firstSymbol[length] + index];
            }
            throw Invalid("Huffman symbol");
        }
    }

    internal sealed class Reader(Stream source) : DecoderStream
    {
        private readonly BitReader reader = new(source);
        private int capacity;
        private uint combinedCrc, expectedCrc, crc;
        private byte[] block = [];
        private int[] next = [];
        private int index, remaining, run, repeated, randomRemaining, randomIndex;
        private byte previous;
        private bool randomized, started, ended, inBlock;

        protected override int Decode(Span<byte> output)
        {
            int count = 0;
            while (count < output.Length && !ended)
            {
                if (repeated > 0)
                {
                    int length = Math.Min(repeated, output.Length - count);
                    output.Slice(count, length).Fill(previous);
                    for (int i = 0; i < length; i++)
                        crc = UpdateCrc(crc, previous);
                    count += length;
                    repeated -= length;
                    continue;
                }
                if (remaining > 0)
                {
                    byte value = NextByte();
                    run = value == previous ? run + 1 : 1;
                    previous = value;
                    output[count++] = value;
                    crc = UpdateCrc(crc, value);
                    if (run == 4)
                    {
                        if (remaining == 0)
                            throw Invalid("run");
                        repeated = NextByte();
                        run = 0;
                    }
                    continue;
                }
                if (inBlock)
                {
                    if (~crc != expectedCrc)
                        throw Invalid("block checksum");
                    combinedCrc = BitOperations.RotateLeft(combinedCrc, 1) ^ expectedCrc;
                    inBlock = false;
                }
                ReadBlock();
            }
            return count;
        }

        private byte NextByte()
        {
            byte value = block[index];
            index = next[index];
            remaining--;
            if (randomized)
            {
                if (randomRemaining == 0)
                {
                    randomRemaining = RandomNumbers[randomIndex];
                    randomIndex = (randomIndex + 1) & 511;
                }
                if (--randomRemaining == 1)
                    value ^= 1;
            }
            return value;
        }

        private void ReadBlock()
        {
            while (!ended)
            {
                if (!started)
                {
                    int first = source.ReadByte();
                    if (first < 0 && capacity != 0)
                    {
                        ended = true;
                        return;
                    }
                    if (first != 'B' || CodecIo.Byte(source) != 'Z' || CodecIo.Byte(source) != 'h')
                        throw Invalid("header");
                    int level = CodecIo.Byte(source) - '0';
                    if (level is < 1 or > 9)
                        throw Invalid("block size");
                    capacity = level * 100000;
                    if (block.Length < capacity)
                    {
                        block = new byte[capacity];
                        next = new int[capacity];
                    }
                    combinedCrc = 0;
                    started = true;
                }

                int marker1 = reader.Read(24);
                int marker2 = reader.Read(24);
                if (marker1 == EndMagic1 && marker2 == EndMagic2)
                {
                    if (reader.ReadUInt32() != combinedCrc)
                        throw Invalid("stream checksum");
                    reader.Align();
                    started = false;
                    continue;
                }
                if (marker1 != BlockMagic1 || marker2 != BlockMagic2)
                    throw Invalid("block marker");

                expectedCrc = reader.ReadUInt32();
                randomized = reader.Read(1) != 0;
                int origin = reader.Read(24);
                Span<byte> alphabet = stackalloc byte[256];
                int symbols = ReadAlphabet(alphabet);
                int tableCount = reader.Read(3);
                int selectorCount = reader.Read(15);
                if (symbols == 0 || tableCount is < 2 or > 6 || selectorCount is < 1 or > 18002)
                    throw Invalid("coding tables");

                var selectors = ReadSelectors(tableCount, selectorCount);
                var tables = new Huffman[tableCount];
                for (int table = 0; table < tables.Length; table++)
                    tables[table] = ReadTable(symbols + 2);
                int length = DecodeBlock(alphabet, symbols, tables, selectors);
                if ((uint)origin >= length)
                    throw Invalid("Burrows-Wheeler origin");

                Span<int> ends = stackalloc int[256];
                ends.Clear();
                for (int i = 0; i < length; i++)
                    ends[block[i]]++;
                int total = 0;
                for (int i = 0; i < ends.Length; i++)
                {
                    int frequency = ends[i];
                    ends[i] = total;
                    total += frequency;
                }
                for (int i = 0; i < length; i++)
                    next[ends[block[i]]++] = i;

                index = next[origin];
                remaining = length;
                crc = uint.MaxValue;
                run = repeated = randomRemaining = randomIndex = 0;
                inBlock = true;
                return;
            }
        }

        private int ReadAlphabet(Span<byte> alphabet)
        {
            int mask = reader.Read(16);
            int count = 0;
            for (int i = 0; i < 16; i++)
            {
                if ((mask & (0x8000 >> i)) == 0)
                    continue;
                int page = reader.Read(16);
                for (int j = 0; j < 16; j++)
                    if ((page & (0x8000 >> j)) != 0)
                        alphabet[count++] = (byte)(i * 16 + j);
            }
            return count;
        }

        private byte[] ReadSelectors(int count, int length)
        {
            var selectors = new byte[length];
            Span<byte> order = [0, 1, 2, 3, 4, 5];
            for (int i = 0; i < length; i++)
            {
                int position = 0;
                while (reader.Read(1) != 0)
                    if (++position >= count)
                        throw Invalid("Huffman selector");
                byte value = order[position];
                order[..position].CopyTo(order[1..]);
                selectors[i] = order[0] = value;
            }
            return selectors;
        }

        private Huffman ReadTable(int count)
        {
            var lengths = new int[count];
            int length = reader.Read(5);
            for (int i = 0; i < count; i++)
            {
                if (length is < 1 or > 20)
                    throw Invalid("Huffman length");
                while (reader.Read(1) != 0)
                {
                    length += reader.Read(1) == 0 ? 1 : -1;
                    if (length is < 1 or > 20)
                        throw Invalid("Huffman length");
                }
                lengths[i] = length;
            }
            return new Huffman(lengths);
        }

        private int DecodeBlock(Span<byte> alphabet, int symbols, Huffman[] tables, byte[] selectors)
        {
            int length = 0, codes = 0, repeats = 0, weight = 1;
            while (codes / GroupSize < selectors.Length)
            {
                int symbol = tables[selectors[codes++ / GroupSize]].Read(reader);
                if (symbol is 0 or 1)
                {
                    repeats += (symbol + 1) * weight;
                    if (repeats > capacity - length)
                        throw Invalid("run length");
                    weight <<= 1;
                    continue;
                }

                block.AsSpan(length, repeats).Fill(alphabet[0]);
                length += repeats;
                weight = 1;
                repeats = 0;
                if (symbol == symbols + 1)
                    return length;

                int position = symbol - 1;
                if (length == capacity || position >= symbols)
                    throw Invalid("block length");
                byte value = alphabet[position];
                alphabet[..position].CopyTo(alphabet[1..]);
                block[length++] = alphabet[0] = value;
            }
            throw Invalid("missing end of block");
        }
    }
}
