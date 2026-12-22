using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PythonTarFile.Compression;

internal static partial class Xz
{
    private static ReadOnlySpan<byte> Magic => [0xfd, 0x37, 0x7a, 0x58, 0x5a, 0];
    private static readonly uint[] Table32 = Enumerable.Range(0, 256).Select(i => (uint)CrcEntry((ulong)i, 0xedb88320)).ToArray();
    private static readonly ulong[] Table64 = Enumerable.Range(0, 256).Select(i => CrcEntry((ulong)i, 0xc96c5795d7870f42)).ToArray();

    private static ulong CrcEntry(ulong value, ulong polynomial)
    {
        for (int i = 0; i < 8; i++)
            value = (value >> 1) ^ (((value & 1) != 0) ? polynomial : 0);
        return value;
    }

    private static uint Update32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte value in data)
            crc = (crc >> 8) ^ Table32[(byte)(crc ^ value)];
        return crc;
    }

    private static ulong Update64(ulong crc, ReadOnlySpan<byte> data)
    {
        foreach (byte value in data)
            crc = (crc >> 8) ^ Table64[(byte)(crc ^ value)];
        return crc;
    }

    private static uint Crc32(ReadOnlySpan<byte> data) => ~Update32(uint.MaxValue, data);

    private static InvalidDataException Invalid(string field) => new($"Invalid XZ {field}.");

    private static void VerifyCrc(ReadOnlySpan<byte> field)
    {
        if (Crc32(field[..^4]) != BinaryPrimitives.ReadUInt32LittleEndian(field[^4..]))
            throw Invalid("checksum");
    }

    private static int Padding(long length) => (int)((-length) & 3);

    private static void WriteUInt32(Stream output, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        output.Write(bytes);
    }

    private static void WriteVli(Stream output, long value)
    {
        while (value >= 128)
        {
            output.WriteByte((byte)((value & 127) | 128));
            value >>= 7;
        }
        output.WriteByte((byte)value);
    }

    private static long ReadVli(ReadOnlySpan<byte> data, ref int cursor)
    {
        long value = 0;
        for (int shift = 0; shift <= 56 && cursor < data.Length; shift += 7)
        {
            int item = data[cursor++];
            value |= (long)(item & 127) << shift;
            if (item < 128 && (shift == 0 || item != 0))
                return value;
            if (item == 0)
                break;
        }
        throw Invalid("variable-length integer");
    }

    internal sealed class Reader(Stream source) : DecoderStream
    {
        private readonly List<(long Unpadded, long Uncompressed)> blocks = [];
        private byte[] packet = [];
        private Memory<byte> ready;
        private XzPrefilter[] filters = [];
        private int packetCursor, check;
        private long headerLength, packed, unpacked, declaredPacked, declaredUnpacked;
        private CodecWindow? window;
        private LzmaDecoder? lzma;
        private uint crc32;
        private ulong crc64;
        private IncrementalHash? sha256;
        private bool needsDictionary, needsProperties, needsState, streamOpen, ended;

        protected override int Decode(Span<byte> output)
        {
            int written = 0;
            while (written < output.Length && !ended)
            {
                if (packetCursor < ready.Length)
                {
                    int count = Math.Min(ready.Length - packetCursor, output.Length - written);
                    ready.Span.Slice(packetCursor, count).CopyTo(output[written..]);
                    written += count;
                    packetCursor += count;
                    continue;
                }

                if (!streamOpen)
                {
                    OpenStream();
                    continue;
                }
                if (window is null)
                {
                    int indicator = CodecIo.Byte(source);
                    if (indicator == 0)
                        ReadIndex();
                    else
                        OpenBlock(indicator);
                    continue;
                }
                ReadPacket();
            }
            return written;
        }

        private void OpenStream()
        {
            int zeroes = 0;
            int first = source.ReadByte();
            if (opened)
            {
                while (first == 0)
                {
                    zeroes = (zeroes + 1) & 3;
                    first = source.ReadByte();
                }
                if (zeroes != 0)
                    throw Invalid("stream padding");
                if (first < 0)
                {
                    ended = true;
                    return;
                }
            }
            if (first != Magic[0])
                throw Invalid("stream header");
            Span<byte> rest = stackalloc byte[11];
            source.ReadExactly(rest);
            if (!rest[..5].SequenceEqual(Magic[1..]) || rest[5] != 0 || rest[6] > 15)
                throw Invalid("stream flags");
            VerifyCrc(rest[5..]);
            check = rest[6];
            if (check is not (0 or 1 or 4 or 10))
                throw new NotSupportedException($"Unsupported XZ integrity check: {check}.");
            blocks.Clear();
            streamOpen = opened = true;
        }

        private bool opened;

        private void OpenBlock(int indicator)
        {
            var header = new byte[(indicator + 1) * 4];
            header[0] = (byte)indicator;
            source.ReadExactly(header.AsSpan(1));
            VerifyCrc(header);
            var fields = header.AsSpan(0, header.Length - 4);
            int flags = fields[1];
            if ((flags & 0x3c) != 0)
                throw Invalid("block flags");
            int cursor = 2;
            declaredPacked = (flags & 0x40) == 0 ? -1 : ReadVli(fields, ref cursor);
            declaredUnpacked = (flags & 0x80) == 0 ? -1 : ReadVli(fields, ref cursor);
            int count = (flags & 3) + 1;
            filters = new XzPrefilter[count - 1];
            for (int i = filters.Length - 1; i >= 0; i--)
            {
                long id = ReadVli(fields, ref cursor);
                long bytes = ReadVli(fields, ref cursor);
                if (bytes > fields.Length - cursor)
                    throw Invalid("filter properties");
                filters[i] = new XzPrefilter(id, fields.Slice(cursor, (int)bytes));
                cursor += (int)bytes;
            }
            if (ReadVli(fields, ref cursor) != 0x21 || ReadVli(fields, ref cursor) != 1 || cursor >= fields.Length)
                throw Invalid("LZMA2 filter");
            int dictionary = fields[cursor++];
            if (dictionary > 40 || fields[cursor..].IndexOfAnyExcept((byte)0) >= 0)
                throw Invalid("block properties");
            long capacity = dictionary == 40 ? uint.MaxValue : (2L | (dictionary & 1)) << (dictionary / 2 + 11);
            window = new CodecWindow(capacity);
            lzma = new LzmaDecoder(window);
            headerLength = header.Length;
            packed = unpacked = 0;
            crc32 = uint.MaxValue;
            crc64 = ulong.MaxValue;
            if (check == 10)
                sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            needsDictionary = needsProperties = needsState = true;
        }

        private int ReadPacketByte()
        {
            if (declaredPacked >= 0 && packed >= declaredPacked)
                throw Invalid("declared compressed size");
            packed++;
            return CodecIo.Byte(source);
        }

        private int ReadUInt16() => (ReadPacketByte() << 8) | ReadPacketByte();

        private void ReadData(Span<byte> data)
        {
            if (declaredPacked >= 0 && data.Length > declaredPacked - packed)
                throw Invalid("declared compressed size");
            source.ReadExactly(data);
            packed += data.Length;
        }

        private void ReadPacket()
        {
            int control = ReadPacketByte();
            if (control == 0)
            {
                FilterPacket(Memory<byte>.Empty, final: true);
                CloseBlock();
                return;
            }
            if (control is >= 3 and < 128)
                throw Invalid("LZMA2 control byte");
            if (control == 1 || control >= 224)
            {
                window!.Reset();
                needsDictionary = false;
                needsProperties = true;
            }
            if (needsDictionary)
                throw Invalid("LZMA2 dictionary reset");
            int packetLength = control < 128
                ? ReadUInt16() + 1
                : ((control & 31) << 16) + ReadUInt16() + 1;
            if (packet.Length < packetLength)
                packet = new byte[packetLength];
            var data = packet.AsSpan(0, packetLength);
            if (control < 128)
            {
                ReadData(data);
                foreach (byte value in data)
                    window!.Add(value);
                needsState = true;
            }
            else
            {
                int length = ReadUInt16() + 1;
                if (control >= 192)
                {
                    lzma!.Reset(ReadPacketByte());
                    needsProperties = needsState = false;
                }
                else
                {
                    if (needsProperties)
                        throw Invalid("missing LZMA2 properties");
                    if (control >= 160)
                    {
                        lzma!.Reset();
                        needsState = false;
                    }
                    if (needsState)
                        throw Invalid("missing LZMA2 state reset");
                }
                var compressed = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    ReadData(compressed.AsSpan(0, length));
                    lzma!.Decode(compressed.AsSpan(0, length), data);
                }
                finally { System.Buffers.ArrayPool<byte>.Shared.Return(compressed); }
            }
            unpacked = checked(unpacked + packetLength);
            if (declaredUnpacked >= 0 && unpacked > declaredUnpacked)
                throw Invalid("declared uncompressed size");
            FilterPacket(packet.AsMemory(0, packetLength));
        }

        private void FilterPacket(Memory<byte> data, bool final = false)
        {
            foreach (var filter in filters)
                data = filter.Decode(data, final);
            ready = data;
            packetCursor = 0;
            if (check == 1)
                crc32 = Update32(crc32, data.Span);
            else if (check == 4)
                crc64 = Update64(crc64, data.Span);
            else
                sha256?.AppendData(data.Span);
        }

        private void CloseBlock()
        {
            if (declaredPacked >= 0 && declaredPacked != packed || declaredUnpacked >= 0 && declaredUnpacked != unpacked)
                throw Invalid("block size");
            ReadPadding(Padding(packed));
            int checkLength = check switch { 1 => 4, 4 => 8, 10 => 32, _ => 0 };
            Span<byte> checksum = stackalloc byte[checkLength];
            source.ReadExactly(checksum);
            bool valid = check switch
            {
                1 => BinaryPrimitives.ReadUInt32LittleEndian(checksum) == ~crc32,
                4 => BinaryPrimitives.ReadUInt64LittleEndian(checksum) == ~crc64,
                10 => checksum.SequenceEqual(sha256!.GetHashAndReset()),
                _ => true
            };
            sha256?.Dispose();
            sha256 = null;
            if (!valid)
                throw Invalid("block checksum");
            blocks.Add((checked(headerLength + packed + checkLength), unpacked));
            window = null;
            lzma = null;
        }

        private void ReadPadding(int count)
        {
            for (int i = 0; i < count; i++)
                if (CodecIo.Byte(source) != 0)
                    throw Invalid("padding");
        }

        private void ReadIndex()
        {
            uint hash = Table32[255] ^ (uint.MaxValue >> 8);
            long length = 1;
            if (ReadIndexNumber(ref hash, ref length) != blocks.Count)
                throw Invalid("index count");
            foreach (var (unpadded, uncompressed) in blocks)
            {
                if (ReadIndexNumber(ref hash, ref length) != unpadded ||
                    ReadIndexNumber(ref hash, ref length) != uncompressed)
                    throw Invalid("index record");
            }
            int padding = Padding(length);
            for (int i = 0; i < padding; i++)
            {
                if (CodecIo.Byte(source) != 0)
                    throw Invalid("index padding");
                hash = (hash >> 8) ^ Table32[(byte)hash];
            }
            length += padding + 4;
            Span<byte> footer = stackalloc byte[16];
            source.ReadExactly(footer);
            if (BinaryPrimitives.ReadUInt32LittleEndian(footer) != ~hash)
                throw Invalid("index checksum");
            if (BinaryPrimitives.ReadUInt32LittleEndian(footer[4..]) != Crc32(footer[8..14]) ||
                BinaryPrimitives.ReadUInt32LittleEndian(footer[8..]) != length / 4 - 1 ||
                footer[12] != 0 || footer[13] != check || !footer[14..].SequenceEqual("YZ"u8))
                throw Invalid("footer");
            streamOpen = false;
        }

        private long ReadIndexNumber(ref uint hash, ref long length)
        {
            Span<byte> bytes = stackalloc byte[9];
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] = (byte)CodecIo.Byte(source);
                hash = (hash >> 8) ^ Table32[(byte)(hash ^ bytes[i])];
                length++;
                if (bytes[i] < 128)
                {
                    int cursor = 0;
                    return ReadVli(bytes[..(i + 1)], ref cursor);
                }
            }
            throw Invalid("index integer");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                sha256?.Dispose();
            base.Dispose(disposing);
        }
    }
}
