using System.Buffers.Binary;

namespace PythonTarFile.Compression;

internal static partial class Zstandard
{
    private const uint FrameMagic = 0xfd2fb528;
    private const int BlockLimit = 128 * 1024;

    // The length codes and normalized default distributions are format constants from RFC 8878.
    private static ReadOnlySpan<int> LiteralBases =>
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 18, 20, 22, 24, 28, 32, 40, 48,
            64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384, 32768, 65536];
    private static ReadOnlySpan<int> LiteralBits =>
        [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 3, 3, 4,
            6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
    private static ReadOnlySpan<int> MatchBases =>
        [3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25,
            26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 37, 39, 41, 43, 47, 51, 59, 67, 83, 99, 131,
            259, 515, 1027, 2051, 4099, 8195, 16387, 32771, 65539];
    private static ReadOnlySpan<int> MatchBits =>
        [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            1, 1, 1, 1, 2, 2, 3, 3, 4, 4, 5, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];

    private static readonly FseTable DefaultLiterals =
        new([4, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2,
            2, 3, 2, 1, 1, 1, 1, 1, -1, -1, -1, -1], 6);
    private static readonly FseTable DefaultMatches =
        new([1, 4, 3, 2, 2, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1, -1, -1], 6);
    private static readonly FseTable DefaultOffsets =
        new([1, 1, 1, 1, 1, 1, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1], 5);

    internal sealed class Reader(Stream source, ReadOnlyMemory<byte> dictionaryBytes = default) : DecoderStream
    {
        private readonly byte[] block = new byte[BlockLimit];
        private readonly byte[] compressed = new byte[BlockLimit];
        private readonly byte[] literals = new byte[BlockLimit];
        private readonly DictionaryData? dictionary = ReadDictionary(dictionaryBytes);
        private CodecWindow? history;
        private XxHash64? checksum;
        private FseTable? literalsTable, offsetsTable, matchesTable;
        private HuffmanTable? huffman;
        private ulong? contentSize;
        private int maxBlockSize, cursor, blockLength;
        private bool ended, started;
        private long rep1, rep2, rep3, windowSize;

        protected override int Decode(Span<byte> destination)
        {
            int written = 0;
            while (written < destination.Length && !ended)
            {
                if (cursor < blockLength)
                {
                    int count = Math.Min(blockLength - cursor, destination.Length - written);
                    block.AsSpan(cursor, count).CopyTo(destination[written..]);
                    cursor += count;
                    written += count;
                }
                else if (history is null)
                    ReadFrame();
                else
                    ReadBlock();
            }
            return written;
        }

        private void ReadFrame()
        {
            Span<byte> magicBytes = stackalloc byte[4];
            int got = source.ReadAtLeast(magicBytes, 4, false);
            if (got == 0 && started)
            {
                ended = true;
                return;
            }
            if (got != 4)
                throw Invalid("frame signature");
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(magicBytes);
            if ((magic & 0xfffffff0) == 0x184d2a50)
            {
                long length = (long)ReadUnsigned(source, 4);
                while (length > 0)
                {
                    int count = (int)Math.Min(length, compressed.Length);
                    source.ReadExactly(compressed.AsSpan(0, count));
                    length -= count;
                }
                started = true;
                return;
            }
            if (magic != FrameMagic)
                throw Invalid("frame signature");
            int descriptor = CodecIo.Byte(source);
            if ((descriptor & 8) != 0)
                throw Invalid("frame descriptor");
            bool single = (descriptor & 32) != 0;
            windowSize = 0;
            if (!single)
            {
                int size = CodecIo.Byte(source);
                long power = 1L << ((size >> 3) + 10);
                windowSize = power + (power >> 3) * (size & 7);
            }
            int dictionaryIdBytes = (descriptor & 3) switch { 0 => 0, 1 => 1, 2 => 2, _ => 4 };
            ulong id = ReadUnsigned(source, dictionaryIdBytes);
            if (id != 0 && id != dictionary?.Id)
                throw Invalid("missing or mismatched dictionary");

            int sizeBytes = (descriptor >> 6) switch { 0 => single ? 1 : 0, 1 => 2, 2 => 4, _ => 8 };
            contentSize = sizeBytes == 0 ? null : ReadUnsigned(source, sizeBytes);
            if (sizeBytes == 2)
                contentSize += 256;
            if (contentSize > long.MaxValue)
                throw Invalid("content size");
            if (single)
                windowSize = (long)contentSize!.Value;
            maxBlockSize = (int)Math.Min(BlockLimit, windowSize);
            history = new CodecWindow(Math.Max(1, windowSize + (dictionary?.Content.Length ?? 0)));
            checksum = (descriptor & 4) != 0 ? new XxHash64() : null;
            rep1 = dictionary?.Rep1 ?? 1;
            rep2 = dictionary?.Rep2 ?? 4;
            rep3 = dictionary?.Rep3 ?? 8;
            literalsTable = dictionary?.Literals;
            offsetsTable = dictionary?.Offsets;
            matchesTable = dictionary?.Matches;
            huffman = dictionary?.Huffman;
            if (dictionary is not null)
                foreach (byte value in dictionary.Content)
                    history.Add(value);
            started = true;
        }

        private void ReadBlock()
        {
            int header = (int)ReadUnsigned(source, 3);
            int kind = (header >> 1) & 3;
            int size = header >> 3;
            if (size > maxBlockSize || kind == 3)
                throw Invalid("block header");
            cursor = 0;
            blockLength = size;
            switch (kind)
            {
                case 0:
                    source.ReadExactly(block.AsSpan(0, size));
                    foreach (byte value in block.AsSpan(0, size))
                        history!.Add(value);
                    break;
                case 1:
                    byte repeated = (byte)CodecIo.Byte(source);
                    block.AsSpan(0, size).Fill(repeated);
                    for (int i = 0; i < size; i++)
                        history!.Add(repeated);
                    break;
                case 2:
                    source.ReadExactly(compressed.AsSpan(0, size));
                    blockLength = DecodeCompressed(compressed.AsSpan(0, size));
                    break;
            }
            checksum?.Append(block.AsSpan(0, blockLength));
            if ((header & 1) != 0)
            {
                if (contentSize.HasValue && (ulong)Produced != contentSize)
                    throw Invalid("frame content size");
                if (checksum is not null && ReadUnsigned(source, 4) != (uint)checksum.Digest())
                    throw Invalid("frame checksum");
                history = null;
            }
        }

        private long Produced => history!.Produced - (dictionary?.Content.Length ?? 0);

        private int DecodeCompressed(ReadOnlySpan<byte> source)
        {
            var data = source;
            int literalCount = ReadLiterals(ref data);
            if (data.IsEmpty)
                throw Invalid("sequences header");

            int sequenceCount = TakeByte(ref data);
            if (sequenceCount == 0)
            {
                if (!data.IsEmpty)
                    throw Invalid("empty sequences section");
                int position = 0;
                CopyLiterals(literals.AsSpan(0, literalCount), ref position);
                return position;
            }
            if (sequenceCount == 255)
                sequenceCount = TakeByte(ref data) + (TakeByte(ref data) << 8) + 0x7f00;
            else if (sequenceCount >= 128)
                sequenceCount = ((sequenceCount - 128) << 8) + TakeByte(ref data);

            int modes = TakeByte(ref data);
            if ((modes & 3) != 0 || sequenceCount > maxBlockSize / 3)
                throw Invalid("sequence modes");
            var ll = literalsTable = Table(ref data, modes >> 6, DefaultLiterals, literalsTable, 36, 9);
            var of = offsetsTable = Table(ref data, (modes >> 4) & 3, DefaultOffsets, offsetsTable, 32, 8);
            var ml = matchesTable = Table(ref data, (modes >> 2) & 3, DefaultMatches, matchesTable, 53, 9);
            var bits = new BackwardBits(data);
            int ls = (int)bits.Read(ll.Log), os = (int)bits.Read(of.Log), ms = (int)bits.Read(ml.Log);
            int literalCursor = 0, written = 0;
            for (int seq = 0; seq < sequenceCount; seq++)
            {
                var le = ll[ls];
                var oe = of[os];
                var me = ml[ms];
                long offset = (1L << oe.Symbol) + bits.Read(oe.Symbol);
                int match = MatchBases[me.Symbol] + (int)bits.Read(MatchBits[me.Symbol]);
                int count = LiteralBases[le.Symbol] + (int)bits.Read(LiteralBits[le.Symbol]);
                if (seq + 1 != sequenceCount)
                {
                    ls = le.Baseline + (int)bits.Read(le.Bits);
                    ms = me.Baseline + (int)bits.Read(me.Bits);
                    os = oe.Baseline + (int)bits.Read(oe.Bits);
                }
                if (count > literalCount - literalCursor)
                    throw Invalid("literal count");
                CopyLiterals(literals.AsSpan(literalCursor, count), ref written);
                literalCursor += count;
                offset = ResolveOffset(offset, count);
                if (offset > windowSize && (dictionary is null || Produced > windowSize))
                    throw Invalid("match window");
                if (match > maxBlockSize - written)
                    throw Invalid("match size");
                for (int i = 0; i < match; i++)
                {
                    byte value = history!.Back(offset);
                    history.Add(value);
                    block[written++] = value;
                }
            }
            if (bits.Remaining != 0)
                throw Invalid("sequence bitstream ending");
            CopyLiterals(literals.AsSpan(literalCursor, literalCount - literalCursor), ref written);
            return written;
        }

        private void CopyLiterals(ReadOnlySpan<byte> values, ref int written)
        {
            if (values.Length > maxBlockSize - written)
                throw Invalid("regenerated block size");
            values.CopyTo(block.AsSpan(written));
            written += values.Length;
            foreach (byte value in values)
                history!.Add(value);
        }

        private long ResolveOffset(long code, int literalsUsed)
        {
            if (code > 3)
            {
                (rep1, rep2, rep3) = (code - 3, rep1, rep2);
                return rep1;
            }
            if (literalsUsed == 0)
                code++;
            switch (code)
            {
                case 2: (rep1, rep2) = (rep2, rep1); break;
                case 3: (rep1, rep2, rep3) = (rep3, rep1, rep2); break;
                case 4: (rep1, rep2, rep3) = (rep1 - 1, rep1, rep2); break;
            }
            return rep1;
        }

        private int ReadLiterals(ref ReadOnlySpan<byte> data)
        {
            int first = TakeByte(ref data);
            int type = first & 3, format = (first >> 2) & 3;
            if (type is 0 or 1)
            {
                int length = (format & 1) == 0 ? first >> 3 : (first >> 4) | ((int)TakeUnsigned(ref data, format == 1 ? 1 : 2) << 4);
                if (length > maxBlockSize)
                    throw Invalid("literal size");
                var result = literals.AsSpan(0, length);
                if (type == 0)
                    Take(ref data, length).CopyTo(result);
                else
                    result.Fill((byte)TakeByte(ref data));
                return length;
            }

            int fieldBits = format is 0 or 1 ? 10 : format == 2 ? 14 : 18;
            uint mask = (1u << fieldBits) - 1;
            ulong sizes = (uint)(first >> 4) | ((ulong)TakeUnsigned(ref data, (fieldBits * 2 - 4) / 8) << 4);
            int count = (int)(sizes & mask);
            var contents = Take(ref data, (int)((sizes >> fieldBits) & mask));
            if (count > maxBlockSize)
                throw Invalid("Huffman literal size");
            if (type == 2)
            {
                huffman = HuffmanTable.Read(contents, out int used);
                contents = contents[used..];
            }
            if (huffman is null)
                throw Invalid("missing Huffman tree");
            var destination = literals.AsSpan(0, count);
            if (format == 0)
            {
                huffman.Decode(contents, destination);
                return count;
            }

            int section = (count + 3) / 4;
            if (3 * section > count)
                throw Invalid("Huffman stream count");
            int firstSize = (int)TakeUnsigned(ref contents, 2);
            int secondSize = (int)TakeUnsigned(ref contents, 2);
            int thirdSize = (int)TakeUnsigned(ref contents, 2);
            huffman.Decode(Take(ref contents, firstSize), destination[..section]);
            huffman.Decode(Take(ref contents, secondSize), destination.Slice(section, section));
            huffman.Decode(Take(ref contents, thirdSize), destination.Slice(2 * section, section));
            huffman.Decode(contents, destination[(3 * section)..]);
            return count;
        }

        private static FseTable Table(ref ReadOnlySpan<byte> data, int mode, FseTable standard,
            FseTable? previous, int symbols, int maxLog)
        {
            if (mode == 0)
                return standard;
            if (mode == 1)
            {
                int value = TakeByte(ref data);
                return value < symbols ? new FseTable(value) : throw Invalid("constant sequence symbol");
            }
            if (mode == 3)
                return previous ?? throw Invalid("missing sequence table");
            var result = FseTable.Read(data, symbols, maxLog, out int length);
            data = data[length..];
            return result;
        }
    }

    private static int TakeByte(ref ReadOnlySpan<byte> data) => (int)TakeUnsigned(ref data, 1);

    private static uint TakeUnsigned(ref ReadOnlySpan<byte> data, int size)
    {
        var field = Take(ref data, size);
        uint value = 0;
        for (int i = size - 1; i >= 0; i--)
            value = (value << 8) | field[i];
        return value;
    }

    private static ReadOnlySpan<byte> Take(ref ReadOnlySpan<byte> data, int size)
    {
        if ((uint)size > data.Length)
            throw Invalid("field length");
        var field = data[..size];
        data = data[size..];
        return field;
    }

    private static ulong ReadUnsigned(Stream input, int size)
    {
        Span<byte> field = stackalloc byte[8];
        field.Clear();
        input.ReadExactly(field[..size]);
        return BinaryPrimitives.ReadUInt64LittleEndian(field);
    }
}
