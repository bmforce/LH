using System.Buffers.Binary;
using System.Numerics;

namespace PythonTarFile.Compression;

internal sealed class XxHash64
{
    private const ulong P1 = 11400714785074694791ul, P2 = 14029467366897019727ul,
        P3 = 1609587929392839161ul, P4 = 9650029242287828579ul, P5 = 2870177450012600261ul;

    private ulong a = unchecked(P1 + P2), b = P2, c, d = unchecked(0ul - P1);
    private readonly byte[] tail = new byte[32];
    private int pending;
    private long length;

    internal void Append(ReadOnlySpan<byte> data)
    {
        length += data.Length;
        if (pending != 0)
        {
            int count = Math.Min(data.Length, 32 - pending);
            data[..count].CopyTo(tail.AsSpan(pending));
            pending += count;
            data = data[count..];
            if (pending != 32)
                return;
            Block(tail);
            pending = 0;
        }
        while (data.Length >= 32)
        {
            Block(data[..32]);
            data = data[32..];
        }
        data.CopyTo(tail);
        pending = data.Length;
    }

    private void Block(ReadOnlySpan<byte> data)
    {
        a = Round(a, BinaryPrimitives.ReadUInt64LittleEndian(data));
        b = Round(b, BinaryPrimitives.ReadUInt64LittleEndian(data[8..]));
        c = Round(c, BinaryPrimitives.ReadUInt64LittleEndian(data[16..]));
        d = Round(d, BinaryPrimitives.ReadUInt64LittleEndian(data[24..]));
    }

    private static ulong Round(ulong acc, ulong word) => BitOperations.RotateLeft(acc + word * P2, 31) * P1;
    private static ulong Merge(ulong acc, ulong word) => (acc ^ Round(0, word)) * P1 + P4;

    internal ulong Digest()
    {
        ulong hash = P5;
        if (length >= 32)
        {
            hash = BitOperations.RotateLeft(a, 1) + BitOperations.RotateLeft(b, 7) +
                BitOperations.RotateLeft(c, 12) + BitOperations.RotateLeft(d, 18);
            hash = Merge(Merge(Merge(Merge(hash, a), b), c), d);
        }
        hash += (ulong)length;
        var data = tail.AsSpan(0, pending);
        while (data.Length >= 8)
        {
            hash ^= Round(0, BinaryPrimitives.ReadUInt64LittleEndian(data));
            hash = BitOperations.RotateLeft(hash, 27) * P1 + P4;
            data = data[8..];
        }
        if (data.Length >= 4)
        {
            hash ^= BinaryPrimitives.ReadUInt32LittleEndian(data) * P1;
            hash = BitOperations.RotateLeft(hash, 23) * P2 + P3;
            data = data[4..];
        }
        foreach (byte value in data)
        {
            hash ^= value * P5;
            hash = BitOperations.RotateLeft(hash, 11) * P1;
        }
        hash ^= hash >> 33;
        hash *= P2;
        hash ^= hash >> 29;
        hash *= P3;
        return hash ^ (hash >> 32);
    }
}
