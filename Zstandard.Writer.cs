using System.Buffers.Binary;
using System.Numerics;

namespace PythonTarFile.Compression;

internal static partial class Zstandard
{
    internal sealed class Writer : EncoderStream
    {
        private readonly Stream output;
        private readonly DictionaryData? dictionary;
        private readonly byte[] pending = new byte[BlockLimit];
        private readonly XxHash64 checksum = new();
        private int count;
        private bool first = true;

        internal Writer(Stream output, ReadOnlyMemory<byte> dictionaryBytes = default)
        {
            this.output = output;
            dictionary = ReadDictionary(dictionaryBytes);
            WriteUnsigned(output, FrameMagic, 4);
            bool useId = dictionary is { Id: not 0 };
            output.Write([useId ? (byte)7 : (byte)4, 56]); // Checksum, unknown content size, 128 KiB window.
            if (useId)
                WriteUnsigned(output, dictionary!.Id, 4);
        }

        protected override void Encode(ReadOnlySpan<byte> data)
        {
            while (!data.IsEmpty)
            {
                if (count == pending.Length)
                    WriteBlock(last: false);
                int size = Math.Min(data.Length, pending.Length - count);
                data[..size].CopyTo(pending.AsSpan(count));
                count += size;
                data = data[size..];
            }
        }

        public override void Flush()
        {
            if (count != 0)
                WriteBlock(last: false);
            output.Flush();
        }

        protected override void Finish()
        {
            WriteBlock(last: true);
            WriteUnsigned(output, (uint)checksum.Digest(), 4);
            output.Flush();
        }

        private void WriteBlock(bool last)
        {
            var data = pending.AsSpan(0, count);
            uint final = last ? 1u : 0;
            checksum.Append(data);
            if (count > 1 && data.IndexOfAnyExcept(data[0]) < 0)
            {
                WriteUnsigned(output, ((uint)count << 3) | 2 | final, 3);
                output.WriteByte(data[0]);
            }
            else
            {
                ReadOnlySpan<byte> prefix = first && dictionary is not null ? dictionary.Content : [];
                if (prefix.Length > BlockLimit)
                    prefix = prefix[^BlockLimit..];
                byte[]? compressed = count >= 16 ? CompressBlock(data, prefix) : null;
                if (compressed is not null && compressed.Length < count)
                {
                    WriteUnsigned(output, ((uint)compressed.Length << 3) | 4 | final, 3);
                    output.Write(compressed);
                }
                else
                {
                    WriteUnsigned(output, ((uint)count << 3) | final, 3);
                    output.Write(data);
                }
            }
            count = 0;
            first = false;
        }
    }

    private static void WriteUnsigned(Stream output, uint value, int size)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        output.Write(bytes[..size]);
    }

    private readonly record struct Match(int Literals, int Length, int Offset);

    private static byte[]? CompressBlock(ReadOnlySpan<byte> input, ReadOnlySpan<byte> prefix)
    {
        ReadOnlySpan<byte> data = input;
        if (!prefix.IsEmpty)
        {
            var joined = new byte[prefix.Length + input.Length];
            prefix.CopyTo(joined);
            input.CopyTo(joined.AsSpan(prefix.Length));
            data = joined;
        }
        using var literals = new MemoryStream();
        var matches = new List<Match>();
        var previous = new int[65536];
        Array.Fill(previous, -1);
        for (int i = 0; i + 4 <= prefix.Length; i++)
            previous[Hash(data[i..])] = i;
        int literalStart = prefix.Length;
        for (int position = prefix.Length; position + 4 <= data.Length;)
        {
            int hash = Hash(data[position..]);
            int candidate = previous[hash];
            previous[hash] = position;
            if (candidate < 0 || !data.Slice(candidate, 4).SequenceEqual(data.Slice(position, 4)))
            {
                position++;
                continue;
            }
            int length = 4;
            while (position + length < data.Length && data[candidate + length] == data[position + length])
                length++;

            literals.Write(data[literalStart..position]);
            matches.Add(new(position - literalStart, length, position - candidate));
            for (int i = position + 1; i < position + length && i + 4 <= data.Length; i++)
                previous[Hash(data[i..])] = i;
            position += length;
            literalStart = position;
        }
        if (matches.Count == 0)
            return null;
        literals.Write(data[literalStart..]);

        using var compressed = new MemoryStream();
        WriteLiterals(compressed, literals.GetBuffer().AsSpan(0, (int)literals.Length));
        WriteSequenceCount(compressed, matches.Count);
        compressed.WriteByte(0); // Predefined finite-state entropy tables for the three sequence codes.
        WriteSequences(compressed, matches);
        return compressed.ToArray();
    }

    private static int Hash(ReadOnlySpan<byte> input) =>
        (int)((BinaryPrimitives.ReadUInt32LittleEndian(input) * 2654435761u) >> 16);

    private static void WriteLiterals(Stream output, ReadOnlySpan<byte> literals)
    {
        bool rle = literals.Length > 1 && literals.IndexOfAnyExcept(literals[0]) < 0;
        uint type = rle ? 1u : 0;
        uint count = (uint)literals.Length;
        if (count < 32)
            WriteUnsigned(output, (count << 3) | type, 1);
        else if (count < 4096)
            WriteUnsigned(output, (count << 4) | 4 | type, 2);
        else
            WriteUnsigned(output, (count << 4) | 12 | type, 3);
        if (rle)
            output.WriteByte(literals[0]);
        else
            output.Write(literals);
    }

    private static void WriteSequenceCount(Stream output, int count)
    {
        if (count < 128)
            output.WriteByte((byte)count);
        else if (count < 0x7f00)
            output.Write([(byte)((count >> 8) + 128), (byte)count]);
        else
        {
            output.WriteByte(255);
            WriteUnsigned(output, (uint)(count - 0x7f00), 2);
        }
    }

    private sealed class SequenceWriter(Stream output)
    {
        private ulong word;
        private int used;

        internal void Put(uint value, int count)
        {
            word |= (ulong)value << used;
            used += count;
            while (used >= 8)
            {
                output.WriteByte((byte)word);
                word >>= 8;
                used -= 8;
            }
        }

        internal void Finish()
        {
            Put(1, 1);
            if (used != 0)
                output.WriteByte((byte)word);
        }
    }

    private static void WriteSequences(Stream output, List<Match> matches)
    {
        var writer = new SequenceWriter(output);
        int llState = -1, ofState = -1, mlState = -1;
        for (int i = matches.Count - 1; i >= 0; i--)
        {
            var match = matches[i];
            int ll = FindCode(LiteralBases, match.Literals);
            int ml = FindCode(MatchBases, match.Length);
            uint offsetValue = (uint)match.Offset + 3;
            int of = BitOperations.Log2(offsetValue);
            ofState = WriteTransition(writer, DefaultOffsets, of, ofState);
            mlState = WriteTransition(writer, DefaultMatches, ml, mlState);
            llState = WriteTransition(writer, DefaultLiterals, ll, llState);
            writer.Put((uint)(match.Literals - LiteralBases[ll]), LiteralBits[ll]);
            writer.Put((uint)(match.Length - MatchBases[ml]), MatchBits[ml]);
            writer.Put(offsetValue - (1u << of), of);
        }
        writer.Put((uint)mlState, DefaultMatches.Log);
        writer.Put((uint)ofState, DefaultOffsets.Log);
        writer.Put((uint)llState, DefaultLiterals.Log);
        writer.Finish();
    }

    private static int WriteTransition(SequenceWriter output, FseTable table, int symbol, int target)
    {
        for (int state = 0; state < 1 << table.Log; state++)
        {
            var entry = table[state];
            if (entry.Symbol != symbol)
                continue;
            if (target < 0)
                return state;
            int relative = target - entry.Baseline;
            if ((uint)relative < (1u << entry.Bits))
            {
                output.Put((uint)relative, entry.Bits);
                return state;
            }
        }
        throw new InvalidOperationException("No Zstandard sequence state represents the match.");
    }

    private static int FindCode(ReadOnlySpan<int> bases, int value)
    {
        int index = bases.BinarySearch(value);
        return index >= 0 ? index : ~index - 1;
    }
}
