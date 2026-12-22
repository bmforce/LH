using System.IO.Compression;
using PythonTarFile.Compression;

namespace PythonTarFile;

internal static class TarCodecs
{
    internal static TarCompression Detect(Stream source)
    {
        Span<byte> header = stackalloc byte[6];
        long position = source.Position;
        int count = source.ReadAtLeast(header, header.Length, false);
        source.Position = position;
        var magic = header[..count];
        if (magic.StartsWith(new byte[] { 0x1f, 0x8b }))
            return TarCompression.GZip;
        if (magic.StartsWith("BZh"u8))
            return TarCompression.BZip2;
        if (magic.StartsWith(new byte[] { 0xfd, 0x37, 0x7a, 0x58, 0x5a, 0 }))
            return TarCompression.Xz;
        if (magic.StartsWith(new byte[] { 0x28, 0xb5, 0x2f, 0xfd }) ||
            (count >= 4 && (magic[0] & 0xf0) == 0x50 && magic[1..4].SequenceEqual(new byte[] { 0x2a, 0x4d, 0x18 })))
            return TarCompression.Zstandard;
        return TarCompression.None;
    }

    internal static Stream Decompress(Stream source, TarCompression compression, ReadOnlyMemory<byte> zstdDictionary) => compression switch
    {
        TarCompression.GZip => new GZipStream(source, CompressionMode.Decompress, leaveOpen: true),
        TarCompression.BZip2 => new BZip2.Reader(source),
        TarCompression.Xz => new Xz.Reader(source),
        TarCompression.Zstandard => new Zstandard.Reader(source, zstdDictionary),
        _ => throw new ArgumentOutOfRangeException(nameof(compression))
    };

    internal static Stream Compress(Stream output, TarCompression compression, ReadOnlyMemory<byte> zstdDictionary) => compression switch
    {
        TarCompression.GZip => new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true),
        TarCompression.BZip2 => new BZip2.Writer(output),
        TarCompression.Xz => new Xz.Writer(output),
        TarCompression.Zstandard => new Zstandard.Writer(output, zstdDictionary),
        _ => throw new ArgumentOutOfRangeException(nameof(compression))
    };
}
