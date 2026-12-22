using System.Buffers.Binary;

namespace PythonTarFile.Compression;

internal static partial class Zstandard
{
    private sealed record DictionaryData(uint Id, byte[] Content, HuffmanTable? Huffman,
        FseTable? Offsets, FseTable? Matches, FseTable? Literals, uint Rep1, uint Rep2, uint Rep3);

    private static DictionaryData? ReadDictionary(ReadOnlyMemory<byte> input)
    {
        if (input.IsEmpty)
            return null;
        var data = input.Span;
        if (data.Length < 8)
            throw new ArgumentException("A Zstandard dictionary requires at least eight bytes.", nameof(input));
        if (BinaryPrimitives.ReadUInt32LittleEndian(data) != 0xec30a437)
            return new(0, data.ToArray(), null, null, null, null, 1, 4, 8);

        uint id = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        if (id == 0)
            throw Invalid("dictionary ID");
        data = data[8..];
        var huffman = HuffmanTable.Read(data, out int size);
        data = data[size..];
        var offsets = FseTable.Read(data, 32, 8, out size);
        data = data[size..];
        var matches = FseTable.Read(data, 53, 9, out size);
        data = data[size..];
        var literals = FseTable.Read(data, 36, 9, out size);
        data = data[size..];
        uint rep1 = TakeUnsigned(ref data, 4), rep2 = TakeUnsigned(ref data, 4), rep3 = TakeUnsigned(ref data, 4);
        if (rep1 == 0 || rep2 == 0 || rep3 == 0 || Math.Max(rep1, Math.Max(rep2, rep3)) > data.Length)
            throw Invalid("dictionary repeat offsets");
        return new(id, data.ToArray(), huffman, offsets, matches, literals, rep1, rep2, rep3);
    }
}
