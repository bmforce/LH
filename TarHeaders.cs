using System.Globalization;
using System.Numerics;
using System.Text;

namespace PythonTarFile;

internal static class TarHeaders
{
    internal const int Block = 512;
    internal const int Record = 10240;
    private static readonly byte[] Zeroes = new byte[Record];
    internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    internal static long Padded(long size)
    {
        if (size < 0 || size > long.MaxValue - Block)
            throw new InvalidDataException("Invalid TAR member size.");
        return (size + Block - 1) / Block * Block;
    }

    internal static void Zeros(Stream stream, long count)
    {
        while (count > 0)
        {
            int length = (int)Math.Min(count, Zeroes.Length);
            stream.Write(Zeroes.AsSpan(0, length));
            count -= length;
        }
    }

    internal static string Text(ReadOnlySpan<byte> bytes, Encoding encoding)
    {
        int end = bytes.IndexOf((byte)0);
        return encoding.GetString(end < 0 ? bytes : bytes[..end]);
    }

    internal static long Number(ReadOnlySpan<byte> bytes)
    {
        if ((bytes[0] & 128) != 0)
        {
            Span<byte> value = stackalloc byte[bytes.Length];
            bytes.CopyTo(value);
            value[0] &= 127;
            BigInteger number = new(value, isUnsigned: true, isBigEndian: true);
            if ((value[0] & 64) != 0)
                number -= BigInteger.One << (value.Length * 8 - 1);
            if (number < long.MinValue || number > long.MaxValue)
                throw new InvalidDataException("TAR numeric field is outside the supported range.");
            return (long)number;
        }

        string octal = Text(bytes, Encoding.ASCII).Trim();
        if (octal.Length == 0)
            return 0;
        try
        {
            return Convert.ToInt64(octal, 8);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            throw new InvalidDataException("Invalid TAR numeric field.", ex);
        }
    }

    internal static TarInfo Read(ReadOnlySpan<byte> header, Encoding encoding)
    {
        long checksum = Number(header[148..156]);
        int signed = 0, unsigned = 0;
        for (int i = 0; i < Block; i++)
        {
            byte value = i is >= 148 and < 156 ? (byte)32 : header[i];
            unsigned += value;
            signed += unchecked((sbyte)value);
        }
        if (checksum != unsigned && checksum != signed)
            throw new InvalidDataException("Invalid TAR header checksum.");

        var type = (TarType)header[156];
        var name = Text(header[..100], encoding);
        if (type == TarType.V7Regular && name.EndsWith('/'))
            type = TarType.Directory;
        bool ustar = header[257..263].SequenceEqual("ustar\0"u8);
        bool hasOwnerNames = ustar || header[257..263].SequenceEqual("ustar "u8);
        var prefix = ustar ? Text(header[345..500], encoding) : "";
        if (prefix.Length != 0)
            name = prefix + "/" + name;
        return new TarInfo(name)
        {
            Type = type,
            Mode = (int)(Number(header[100..108]) & 4095),
            Uid = Number(header[108..116]),
            Gid = Number(header[116..124]),
            Size = Number(header[124..136]),
            ModificationTime = Number(header[136..148]),
            LinkName = Text(header[157..257], encoding),
            UserName = hasOwnerNames ? Text(header[265..297], encoding) : "",
            GroupName = hasOwnerNames ? Text(header[297..329], encoding) : "",
            DeviceMajor = hasOwnerNames ? Number(header[329..337]) : 0,
            DeviceMinor = hasOwnerNames ? Number(header[337..345]) : 0
        };
    }

    internal static List<KeyValuePair<string, string>> ReadPax(byte[] data, Encoding encoding, string? inheritedCharset)
    {
        var records = new List<(string Key, int Start, int Length)>();
        string? charset = inheritedCharset;
        var remaining = data.AsSpan();
        while (!remaining.IsEmpty && remaining[0] != 0)
        {
            int space = remaining.IndexOf((byte)' ');
            if (space <= 0 ||
                !int.TryParse(remaining[..space], NumberStyles.None, CultureInfo.InvariantCulture, out int length) ||
                length <= space + 2 || length > remaining.Length || remaining[length - 1] != '\n')
                throw new InvalidDataException("Invalid PAX record length.");

            var record = remaining[(space + 1)..(length - 1)];
            int equals = record.IndexOf((byte)'=');
            if (equals <= 0)
                throw new InvalidDataException("Invalid PAX record.");
            var key = Utf8.GetString(record[..equals]);
            var value = record[(equals + 1)..];
            if (key == "hdrcharset")
                charset = Utf8.GetString(value);
            records.Add((key, data.Length - remaining.Length + space + equals + 2, value.Length));
            remaining = remaining[length..];
        }

        var result = new List<KeyValuePair<string, string>>(records.Count);
        foreach (var (key, start, length) in records)
        {
            var value = data.AsSpan(start, length);
            var primary = charset == "BINARY" && key is "path" or "linkpath" or "uname" or "gname"
                ? encoding : Utf8;
            string decoded;
            try { decoded = primary.GetString(value); }
            catch (DecoderFallbackException) { decoded = encoding.GetString(value); }
            result.Add(new(key, decoded));
        }
        return result;
    }

    internal static void WriteGlobalPax(Stream output, IReadOnlyDictionary<string, string> attributes) =>
        WritePax(output, (byte)'g', attributes);

    internal static void Write(Stream output, TarInfo member, TarFormat format, Encoding encoding)
    {
        if (member.Type is TarType.GnuSparse || member.Sparse is not null)
            throw new NotSupportedException("Writing sparse TAR members is unsupported.");

        var name = member.IsDirectory && !member.Name.EndsWith('/') ? member.Name + "/" : member.Name;
        var link = member.LinkName;
        var prefix = "";
        var owner = member.UserName;
        var group = member.GroupName;
        var uid = member.Uid;
        var gid = member.Gid;
        var size = member.Size;
        long time = format == TarFormat.Pax ? 0 : decimal.ToInt64(decimal.Truncate(member.ModificationTime));
        byte type = (byte)member.Type;

        if (format == TarFormat.Pax)
        {
            var pax = new Dictionary<string, string>(member.PaxHeaders, StringComparer.Ordinal);
            name = PaxText(pax, "path", name, 100);
            link = PaxText(pax, "linkpath", link, 100);
            owner = PaxText(pax, "uname", owner, 32);
            group = PaxText(pax, "gname", group, 32);
            uid = PaxNumber(pax, "uid", uid, 8);
            gid = PaxNumber(pax, "gid", gid, 8);
            size = PaxNumber(pax, "size", size, 12);
            time = PaxNumber(pax, "mtime", member.ModificationTime, 12);
            if (pax.TryGetValue("size", out var paxSize) && Integer(paxSize) != member.Size)
                throw new ArgumentException("PAX size must agree with the member size.", nameof(member));
            if (pax.Count != 0)
                WritePax(output, (byte)'x', pax);
        }
        else if (format == TarFormat.Gnu)
        {
            name = WriteLong(output, name, (byte)'L', encoding);
            link = WriteLong(output, link, (byte)'K', encoding);
        }
        else if (format == TarFormat.Ustar && encoding.GetByteCount(name) > 100)
        {
            int slash = name.LastIndexOf('/', name.Length - (name.EndsWith('/') ? 2 : 1));
            while (slash > 0 && encoding.GetByteCount(name[..slash]) > 155)
                slash = name.LastIndexOf('/', slash - 1);
            if (slash <= 0 || encoding.GetByteCount(name[(slash + 1)..]) > 100)
                throw new ArgumentException("Member name does not fit the USTAR header.", nameof(member));
            prefix = name[..slash];
            name = name[(slash + 1)..];
        }

        output.Write(Build(name, link, prefix, owner, group, type, member.Mode, uid, gid,
            size, time, member.DeviceMajor, member.DeviceMinor, format, encoding));
    }

    private static string PaxText(Dictionary<string, string> pax, string key, string value, int width)
    {
        if (value.Length <= width && value.All(char.IsAscii))
            return value;
        pax.TryAdd(key, value);
        return "";
    }

    private static long PaxNumber(Dictionary<string, string> pax, string key, decimal value, int width)
    {
        if (value == decimal.Truncate(value) && value >= 0 && value <= OctalMax(width))
            return (long)value;
        pax.TryAdd(key, value.ToString(CultureInfo.InvariantCulture));
        return 0;
    }

    internal static long Integer(string value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number : throw new InvalidDataException("Invalid integer in TAR metadata.");

    private static void WritePax(Stream output, byte type, IReadOnlyDictionary<string, string> entries)
    {
        using var payload = new MemoryStream();
        foreach (var (key, value) in entries)
        {
            if (key.Length == 0 || key.IndexOfAny(['=', '\n', '\0']) >= 0 || value.Contains('\0'))
                throw new ArgumentException("Invalid PAX key or value.", nameof(entries));
            var record = Utf8.GetBytes($" {key}={value}\n");
            int length = record.Length + 1;
            while (record.Length + length.ToString(CultureInfo.InvariantCulture).Length != length)
                length++;
            payload.Write(Encoding.ASCII.GetBytes(length.ToString(CultureInfo.InvariantCulture)));
            payload.Write(record);
        }
        WriteExtension(output, "././@PaxHeader", type, payload.ToArray(), TarFormat.Ustar);
    }

    private static string WriteLong(Stream output, string value, byte type, Encoding encoding)
    {
        var bytes = encoding.GetBytes(value);
        if (bytes.Length <= 100)
            return value;
        Array.Resize(ref bytes, bytes.Length + 1);
        WriteExtension(output, "././@LongLink", type, bytes, TarFormat.Gnu);
        return "";
    }

    private static void WriteExtension(Stream output, string name, byte type, byte[] payload, TarFormat format)
    {
        output.Write(Build(name, "", "", "", "", type, 0, 0, 0, payload.Length, 0, 0, 0, format, Utf8));
        output.Write(payload);
        Zeros(output, Padded(payload.Length) - payload.Length);
    }

    private static byte[] Build(string name, string link, string prefix, string owner, string group, byte type,
        int mode, long uid, long gid, long size, long time, long major, long minor, TarFormat format, Encoding encoding)
    {
        var result = new byte[Block];
        var header = result.AsSpan();
        bool gnu = format == TarFormat.Gnu;
        PutText(name, header[..100], encoding);
        PutNumber(mode & 4095, header[100..108], gnu);
        PutNumber(uid, header[108..116], gnu);
        PutNumber(gid, header[116..124], gnu);
        PutNumber(size, header[124..136], gnu);
        PutNumber(time, header[136..148], gnu);
        header[148..156].Fill(32);
        header[156] = type;
        PutText(link, header[157..257], encoding);
        if (format != TarFormat.V7)
        {
            (gnu ? "ustar  \0"u8 : "ustar\u000000"u8).CopyTo(header[257..265]);
            PutText(owner, header[265..297], encoding);
            PutText(group, header[297..329], encoding);
            PutNumber(major, header[329..337], gnu);
            PutNumber(minor, header[337..345], gnu);
            PutText(prefix, header[345..500], encoding);
        }
        PutNumber(result.Sum(value => (int)value), header[148..155], false);
        return result;
    }

    private static void PutText(string value, Span<byte> field, Encoding encoding)
    {
        if (value.Contains('\0') || encoding.GetByteCount(value) > field.Length)
            throw new ArgumentException("Text does not fit the TAR header field.");
        encoding.GetBytes(value, field);
    }

    private static long OctalMax(int width) => (1L << (3 * (width - 1))) - 1;

    private static void PutNumber(long value, Span<byte> field, bool gnu)
    {
        if (value >= 0 && value <= OctalMax(field.Length))
        {
            Encoding.ASCII.GetBytes(Convert.ToString(value, 8).PadLeft(field.Length - 1, '0'), field);
            field[^1] = 0;
            return;
        }
        int bits = (field.Length - 1) * 8;
        if (!gnu || (bits < 64 && (value < -(1L << bits) || value >= (1L << bits))))
            throw new ArgumentOutOfRangeException(nameof(value), "Number does not fit the TAR header field.");
        field.Fill(value < 0 ? (byte)255 : (byte)0);
        for (int i = field.Length - 1; i > 0; i--)
        {
            field[i] = (byte)value;
            value >>= 8;
        }
        field[0] = value < 0 ? (byte)255 : (byte)128;
    }
}
