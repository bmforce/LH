using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

namespace PythonTarFile;

internal sealed class TarIndex(Stream source, Encoding encoding, bool ignoreZeros)
{
    private readonly Dictionary<string, string> global = new(StringComparer.Ordinal);
    private readonly long start = source.Position;
    private long offset = source.Position;
    internal long EndOffset { get; private set; }
    internal bool EmptyInput { get; private set; }

    internal TarInfo? ReadNext()
    {
        var local = new List<KeyValuePair<string, string>>();
        string? longName = null, longLink = null;
        long memberOffset = offset;
        bool pending = false;
        Span<byte> header = stackalloc byte[TarHeaders.Block];
        source.Position = offset;

        while (true)
        {
            long headerOffset = source.Position;
            if (source is TarReadBuffer buffer && !buffer.CanReach(headerOffset))
                throw new EndOfStreamException("Truncated TAR member.");
            int count = source.ReadAtLeast(header, header.Length, false);
            if (count == 0 || count == header.Length && header.IndexOfAnyExcept((byte)0) < 0)
            {
                if (pending)
                    throw new InvalidDataException("TAR extension header has no following member.");
                if (count != 0 && ignoreZeros)
                {
                    memberOffset = source.Position;
                    continue;
                }
                EndOffset = headerOffset;
                EmptyInput = count == 0 && headerOffset == start;
                return null;
            }
            if (count != header.Length)
                throw new EndOfStreamException("Truncated TAR header.");

            TarInfo entry;
            try { entry = TarHeaders.Read(header, encoding); }
            catch (InvalidDataException) when (ignoreZeros && !pending)
            {
                memberOffset = source.Position;
                continue;
            }

            byte type = (byte)entry.Type;
            if (type is (byte)'x' or (byte)'X' or (byte)'g' or (byte)'L' or (byte)'K')
            {
                var data = ReadMetadata(entry.Size);
                if (type is (byte)'L' or (byte)'K')
                {
                    if (type == 'L')
                        longName = TarHeaders.Text(data, encoding);
                    else
                        longLink = TarHeaders.Text(data, encoding);
                    pending = true;
                }
                else if (type == 'g')
                {
                    Apply(global, TarHeaders.ReadPax(data, encoding, global.GetValueOrDefault("hdrcharset")));
                    if (!pending)
                        memberOffset = source.Position;
                }
                else
                {
                    local.AddRange(TarHeaders.ReadPax(data, encoding, global.GetValueOrDefault("hdrcharset")));
                    pending = true;
                }
                continue;
            }

            var pax = new Dictionary<string, string>(global, StringComparer.Ordinal);
            Apply(pax, local);
            entry = entry with
            {
                Name = pax.GetValueOrDefault("GNU.sparse.name") ?? pax.GetValueOrDefault("path") ?? longName ?? entry.Name,
                LinkName = pax.GetValueOrDefault("linkpath") ?? longLink ?? entry.LinkName,
                UserName = pax.GetValueOrDefault("uname") ?? entry.UserName,
                GroupName = pax.GetValueOrDefault("gname") ?? entry.GroupName,
                Uid = GetInteger(pax, "uid", entry.Uid),
                Gid = GetInteger(pax, "gid", entry.Gid),
                ModificationTime = pax.TryGetValue("mtime", out var time)
                    ? decimal.Parse(time, NumberStyles.Float, CultureInfo.InvariantCulture) : entry.ModificationTime,
                Offset = memberOffset,
                PaxHeaders = new ReadOnlyDictionary<string, string>(pax)
            };
            long storedSize = entry.HasData ? GetInteger(pax, "size", entry.Size) : 0;
            long logicalSize = storedSize;
            List<TarSparseRegion>? sparse = null;
            long dataStart = source.Position;

            if (entry.Type == TarType.GnuSparse)
            {
                logicalSize = TarHeaders.Number(header[483..495]);
                sparse = ReadOldSparse(header);
                dataStart = source.Position;
                offset = EndOfData(source.Position, storedSize);
            }
            else
            {
                offset = EndOfData(source.Position, storedSize);
                if (pax.GetValueOrDefault("GNU.sparse.major") == "1" &&
                    pax.GetValueOrDefault("GNU.sparse.minor") == "0")
                    sparse = ReadSparsePreamble(storedSize);
                else if (pax.TryGetValue("GNU.sparse.map", out var map))
                    sparse = Pairs(map.Length == 0 ? [] : map.Split(',').Select(TarHeaders.Integer));
                else if (pax.ContainsKey("GNU.sparse.size"))
                    sparse = ReadPaxSparse(local);

                if (sparse is not null)
                    logicalSize = GetInteger(pax, "GNU.sparse.realsize",
                        GetInteger(pax, "GNU.sparse.size", logicalSize));
            }
            if (sparse is not null)
                ValidateSparse(sparse, logicalSize, storedSize - (source.Position - dataStart));

            return entry with
            {
                Name = entry.IsDirectory ? entry.Name.TrimEnd('/') : entry.Name,
                Size = logicalSize,
                DataOffset = source.Position,
                Sparse = sparse?.AsReadOnly()
            };
        }
    }

    private byte[] ReadMetadata(long size)
    {
        if (size < 0 || size > 16 * 1024 * 1024)
            throw new InvalidDataException("TAR extension header is too large.");
        long next = EndOfData(source.Position, size);
        var bytes = new byte[(int)size];
        source.ReadExactly(bytes);
        source.Position = next;
        return bytes;
    }

    private long EndOfData(long start, long size)
    {
        long padded = TarHeaders.Padded(size);
        if (padded > long.MaxValue - start || source is not TarReadBuffer && padded > source.Length - start)
            throw new EndOfStreamException("Truncated TAR member.");
        return start + padded;
    }

    private List<TarSparseRegion> ReadOldSparse(ReadOnlySpan<byte> header)
    {
        var sparse = new List<TarSparseRegion>();
        ReadOldSparseRegions(header[386..482], sparse);
        bool more = header[482] != 0;
        Span<byte> extended = stackalloc byte[TarHeaders.Block];
        while (more)
        {
            source.ReadExactly(extended);
            ReadOldSparseRegions(extended[..504], sparse);
            more = extended[504] != 0;
        }
        return sparse;
    }

    private static void ReadOldSparseRegions(ReadOnlySpan<byte> fields, List<TarSparseRegion> sparse)
    {
        for (int i = 0; i < fields.Length; i += 24)
        {
            long start = TarHeaders.Number(fields.Slice(i, 12));
            long length = TarHeaders.Number(fields.Slice(i + 12, 12));
            if (length != 0)
                sparse.Add(new(start, length));
        }
    }

    private static List<TarSparseRegion> ReadPaxSparse(List<KeyValuePair<string, string>> records)
    {
        var offsets = records.Where(pair => pair.Key == "GNU.sparse.offset").Select(pair => TarHeaders.Integer(pair.Value)).ToArray();
        var lengths = records.Where(pair => pair.Key == "GNU.sparse.numbytes").Select(pair => TarHeaders.Integer(pair.Value)).ToArray();
        if (offsets.Length != lengths.Length)
            throw new InvalidDataException("Incomplete GNU sparse map.");
        return offsets.Zip(lengths, (offset, length) => new TarSparseRegion(offset, length)).ToList();
    }

    private List<TarSparseRegion> ReadSparsePreamble(long storedSize)
    {
        long start = source.Position;
        long limit = start + Math.Min(storedSize, 16 * 1024 * 1024);
        long count = ReadSparseLine(limit);
        if (count < 0 || count > (limit - source.Position) / 4)
            throw new InvalidDataException("Invalid GNU sparse map count.");
        var sparse = new List<TarSparseRegion>();
        for (long i = 0; i < count; i++)
            sparse.Add(new(ReadSparseLine(limit), ReadSparseLine(limit)));
        long preamble = TarHeaders.Padded(source.Position - start);
        if (preamble > storedSize)
            throw new InvalidDataException("Invalid GNU sparse map size.");
        source.Position = start + preamble;
        return sparse;
    }

    private long ReadSparseLine(long limit)
    {
        Span<byte> digits = stackalloc byte[20];
        int count = 0;
        while (source.Position < limit)
        {
            int value = source.ReadByte();
            if (value == '\n' && long.TryParse(digits[..count], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                return number;
            if (value is < '0' or > '9' || count == digits.Length)
                break;
            digits[count++] = (byte)value;
        }
        throw new InvalidDataException("Invalid GNU sparse map number.");
    }

    private static List<TarSparseRegion> Pairs(IEnumerable<long> values)
    {
        var regions = new List<TarSparseRegion>();
        using var items = values.GetEnumerator();
        while (items.MoveNext())
        {
            long start = items.Current;
            if (!items.MoveNext())
                throw new InvalidDataException("Incomplete GNU sparse map.");
            regions.Add(new(start, items.Current));
        }
        return regions;
    }

    private static void ValidateSparse(List<TarSparseRegion> sparse, long logical, long stored)
    {
        if (logical < 0)
            throw new InvalidDataException("Invalid GNU sparse member size.");
        long end = 0;
        foreach (var region in sparse)
        {
            if (region.Offset < end || region.Offset > logical || region.Length < 0 ||
                region.Length > logical - region.Offset || region.Length > stored)
                throw new InvalidDataException("Invalid GNU sparse region.");
            end = region.Offset + region.Length;
            stored -= region.Length;
        }
        if (stored != 0)
            throw new InvalidDataException("GNU sparse data size does not match the map.");
    }

    private static long GetInteger(Dictionary<string, string> pax, string key, long fallback) =>
        pax.TryGetValue(key, out var value) ? TarHeaders.Integer(value) : fallback;

    private static void Apply(Dictionary<string, string> target, IEnumerable<KeyValuePair<string, string>> entries)
    {
        foreach (var (key, value) in entries)
        {
            if (value.Length == 0)
                target.Remove(key);
            else
                target[key] = value;
        }
    }
}
