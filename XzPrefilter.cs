// SPDX-License-Identifier: 0BSD
// BCJ algorithms adapted from XZ Utils, by Igor Pavlov, Lasse Collin, and Jia Tan.
using System.Buffers.Binary;

namespace PythonTarFile.Compression;

internal sealed class XzPrefilter
{
    private readonly int id;
    private readonly byte[] delta;
    private readonly byte[] tail = new byte[15];
    private byte[] buffer = [];
    private int pending, deltaCursor;
    private uint position, previousX86, maskX86;

    internal XzPrefilter(long id, ReadOnlySpan<byte> properties)
    {
        if (id is < 3 or > 11)
            throw new NotSupportedException($"Unsupported XZ prefilter: {id}.");
        this.id = (int)id;
        if (id == 3)
        {
            if (properties.Length != 1)
                throw new InvalidDataException("Invalid XZ Delta properties.");
            delta = new byte[properties[0] + 1];
            return;
        }

        delta = [];
        position = properties.Length switch
        {
            0 => 0,
            4 => BinaryPrimitives.ReadUInt32LittleEndian(properties),
            _ => throw new InvalidDataException("Invalid XZ BCJ properties.")
        };
        int alignment = id switch { 4 => 1, 6 => 16, 8 or 11 => 2, _ => 4 };
        if (position % alignment != 0)
            throw new InvalidDataException("Invalid XZ BCJ start offset.");
        previousX86 = unchecked(position - 5);
    }

    internal Memory<byte> Decode(Memory<byte> input, bool final)
    {
        if (id == 3)
        {
            var bytes = input.Span;
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] = unchecked((byte)(bytes[i] + delta[deltaCursor]));
                delta[deltaCursor] = bytes[i];
                if (++deltaCursor == delta.Length)
                    deltaCursor = 0;
            }
            return input;
        }

        int size = pending + input.Length;
        if (buffer.Length < size)
            buffer = new byte[size];
        tail.AsSpan(0, pending).CopyTo(buffer);
        input.Span.CopyTo(buffer.AsSpan(pending));
        var data = buffer.AsSpan(0, size);
        int processed = id switch
        {
            4 => X86(data),
            6 => Ia64(data),
            8 => ArmThumb(data),
            11 => RiscV(data),
            _ => Aligned32(data)
        };
        position += (uint)processed;
        if (final)
        {
            pending = 0;
            return buffer.AsMemory(0, size);
        }
        pending = size - processed;
        data[processed..].CopyTo(tail);
        return buffer.AsMemory(0, processed);
    }

    private int X86(Span<byte> bytes)
    {
        ReadOnlySpan<int> maskBits = [0, 1, 2, 2, 3];
        if (position - previousX86 > 5)
            previousX86 = unchecked(position - 5);

        int i = 0;
        while (i + 5 <= bytes.Length)
        {
            if (bytes[i] is not (0xe8 or 0xe9))
            {
                i++;
                continue;
            }

            uint address = unchecked(position + (uint)i);
            uint gap = address - previousX86;
            previousX86 = address;
            if (gap > 5)
                maskX86 = 0;
            else
                while (gap-- > 0)
                    maskX86 = (maskX86 & 0x77) << 1;

            uint high = bytes[i + 4];
            uint overlap = maskX86 >> 1;
            if (high is (0 or 255) && overlap <= 4 && overlap != 3)
            {
                uint absolute = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(i + 1)..]);
                uint relative;
                while (true)
                {
                    relative = unchecked(absolute - address - 5);
                    if (maskX86 == 0)
                        break;
                    int significant = maskBits[(int)overlap];
                    if ((byte)(relative >> (24 - 8 * significant)) is not (0 or 255))
                        break;
                    absolute = relative ^ (uint)((1ul << (32 - 8 * significant)) - 1);
                }
                BinaryPrimitives.WriteUInt32LittleEndian(bytes[(i + 1)..], relative & 0x00ffffff |
                    ((relative & 0x01000000) != 0 ? 0xff000000u : 0));
                maskX86 = 0;
                i += 5;
            }
            else
            {
                maskX86 |= high is 0 or 255 ? 0x11u : 1;
                i++;
            }
        }
        return i;
    }

    private int Aligned32(Span<byte> bytes)
    {
        int limit = bytes.Length & ~3;
        for (int i = 0; i < limit; i += 4)
        {
            uint address = unchecked(position + (uint)i);
            var word = bytes.Slice(i, 4);
            if (id == 7 && word[3] == 0xeb)
            {
                uint value = BinaryPrimitives.ReadUInt32LittleEndian(word);
                uint immediate = unchecked((value << 2) - address - 8) >> 2;
                BinaryPrimitives.WriteUInt32LittleEndian(word, 0xeb000000 | (immediate & 0xffffff));
            }
            else if (id == 5)
            {
                uint value = BinaryPrimitives.ReadUInt32BigEndian(word);
                if ((value & 0xfc000003) == 0x48000001)
                    BinaryPrimitives.WriteUInt32BigEndian(word, 0x48000001 | (unchecked(value - address) & 0x03fffffc));
            }
            else if (id == 9)
            {
                uint value = BinaryPrimitives.ReadUInt32BigEndian(word);
                if ((value >> 22) is 0x100 or 0x1ff)
                {
                    uint distance = unchecked((value << 2) - address) >> 2;
                    uint sign = (distance & 0x400000) != 0 ? 0x3fc00000u : 0;
                    BinaryPrimitives.WriteUInt32BigEndian(word, 0x40000000 | sign | (distance & 0x3fffff));
                }
            }
            else if (id == 10)
                Arm64(word, address);
        }
        return limit;
    }

    private static void Arm64(Span<byte> word, uint address)
    {
        uint command = BinaryPrimitives.ReadUInt32LittleEndian(word);
        if ((command >> 26) == 0x25)
            command = 0x94000000 | (unchecked(command - (address >> 2)) & 0x03ffffff);
        else if ((command & 0x9f000000) == 0x90000000)
        {
            uint absolute = ((command >> 29) & 3) | ((command >> 3) & 0x001ffffc);
            if (((absolute + 0x20000) & 0x1c0000) != 0)
                return;
            uint relative = unchecked(absolute - (address >> 12));
            command = (command & 0x9000001f) | ((relative & 3) << 29) | ((relative & 0x3fffc) << 3);
            if ((relative & 0x20000) != 0)
                command |= 0xe00000;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(word, command);
    }

    private int ArmThumb(Span<byte> bytes)
    {
        int i = 0;
        while (i + 4 <= bytes.Length)
        {
            if ((bytes[i + 1] & 0xf8) == 0xf0 && (bytes[i + 3] & 0xf8) == 0xf8)
            {
                uint absolute = (uint)(((bytes[i + 1] & 7) << 19) | (bytes[i] << 11) |
                    ((bytes[i + 3] & 7) << 8) | bytes[i + 2]);
                uint relative = unchecked((absolute << 1) - position - (uint)i - 4) >> 1;
                bytes[i] = (byte)(relative >> 11);
                bytes[i + 1] = (byte)(0xf0 | ((relative >> 19) & 7));
                bytes[i + 2] = (byte)relative;
                bytes[i + 3] = (byte)(0xf8 | ((relative >> 8) & 7));
                i += 2;
            }
            i += 2;
        }
        return i;
    }

    private int Ia64(Span<byte> bytes)
    {
        ReadOnlySpan<byte> slots = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 4, 4, 6, 6, 0, 0, 7, 7, 4, 4, 0, 0, 4, 4, 0, 0];
        int limit = bytes.Length & ~15;
        for (int i = 0; i < limit; i += 16)
        {
            int mask = slots[bytes[i] & 31];
            for (int slot = 0; slot < 3; slot++)
            {
                if ((mask & (1 << slot)) == 0)
                    continue;
                int bit = 5 + 41 * slot;
                var field = bytes.Slice(i + bit / 8, 6);
                int shift = bit & 7;
                ulong instruction = 0;
                for (int j = 0; j < 6; j++)
                    instruction |= (ulong)field[j] << (8 * j);
                ulong command = instruction >> shift;
                if (((command >> 37) & 15) != 5 || ((command >> 9) & 7) != 0)
                    continue;
                uint immediate = (uint)(((command >> 13) & 0xfffff) | (((command >> 36) & 1) << 20));
                uint distance = unchecked((immediate << 4) - position - (uint)i) >> 4;
                command &= ~(0x8ffffful << 13);
                command |= ((ulong)(distance & 0xfffff) << 13) | ((ulong)(distance & 0x100000) << 16);
                instruction = (instruction & ((1ul << shift) - 1)) | (command << shift);
                for (int j = 0; j < 6; j++)
                    field[j] = (byte)(instruction >> (8 * j));
            }
        }
        return limit;
    }

    private int RiscV(Span<byte> bytes)
    {
        int i = 0;
        while (i + 8 <= bytes.Length)
        {
            uint pc = unchecked(position + (uint)i);
            var field = bytes[i..];
            if (field[0] == 0xef && (field[1] & 0x0d) == 0)
            {
                uint absolute = (uint)(((field[1] & 0xf0) << 13) | (field[2] << 9) | (field[3] << 1));
                uint relative = unchecked(absolute - pc);
                field[1] = (byte)(((uint)field[1] & 15) | ((relative >> 8) & 0xf0));
                field[2] = (byte)(((relative >> 16) & 15) | ((relative >> 7) & 0x10) | ((relative << 4) & 0xe0));
                field[3] = (byte)(((relative >> 4) & 0x7f) | ((relative >> 13) & 0x80));
                i += 4;
                continue;
            }
            if ((field[0] & 0x7f) != 0x17)
            {
                i += 2;
                continue;
            }
            uint first = BinaryPrimitives.ReadUInt32LittleEndian(field);
            uint second;
            if ((first & 0xe80) != 0)
            {
                second = BinaryPrimitives.ReadUInt32LittleEndian(field[4..]);
                if ((((first << 8) ^ unchecked(second - 3)) & 0xf8003) != 0)
                {
                    i += 6;
                    continue;
                }
                uint address = (first & 0xfffff000) + (second >> 20);
                first = 0x117 | (second << 12);
                second = address;
            }
            else
            {
                uint register = first >> 27;
                if (unchecked((first - 0x3117) << 18) >= (register & 0x1d))
                {
                    i += 4;
                    continue;
                }
                uint address = unchecked(BinaryPrimitives.ReadUInt32BigEndian(field[4..]) - pc);
                second = (first >> 12) | (address << 20);
                first = 0x17 | (register << 7) | (unchecked(address + 0x800) & 0xfffff000);
            }
            BinaryPrimitives.WriteUInt32LittleEndian(field, first);
            BinaryPrimitives.WriteUInt32LittleEndian(field[4..], second);
            i += 8;
        }
        return i;
    }
}
