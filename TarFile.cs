using System.Collections;
using System.Text;

namespace PythonTarFile;

public sealed partial class TarFile : IDisposable, IEnumerable<TarInfo>
{
    private readonly Stream input;
    private readonly Stream archive;
    private readonly bool leaveOpen;
    private readonly TarIndex? index;
    private readonly TarFormat format;
    private readonly Encoding encoding;
    private readonly string? path;
    private readonly List<TarInfo> members = [];
    private readonly HashSet<TarInfo> indexedMembers = new(ReferenceEqualityComparer.Instance);
    private readonly long start;
    private long written;
    private int next;
    private bool finished, failed, disposed;

    public TarCompression Compression { get; }
    public Func<TarInfo, TarInfo?>? ExtractionFilter { get; set; }

    private TarFile(Stream input, Stream archive, char mode, TarCompression compression, TarFormat format,
        Encoding encoding, bool leaveOpen, string? path, bool ignoreZeros, IReadOnlyDictionary<string, string>? paxHeaders)
    {
        this.input = input;
        this.archive = archive;
        this.format = format;
        this.encoding = encoding;
        this.leaveOpen = leaveOpen;
        this.path = path;
        Compression = compression;
        start = archive.CanSeek ? archive.Position : 0;
        if (mode == 'r')
        {
            index = new TarIndex(archive, encoding, ignoreZeros);
            if (ReadNext() is null && index.EmptyInput)
                throw new InvalidDataException("Empty input is not a TAR archive.");
        }
        else if (mode == 'a' && start != archive.Length)
        {
            var existing = new TarIndex(archive, encoding, ignoreZeros: false);
            while (existing.ReadNext() is { } member)
                members.Add(member);
            archive.Position = existing.EndOffset;
            written = existing.EndOffset - start;
        }

        if (paxHeaders is { Count: > 0 })
        {
            if (mode is 'r' or 'a' || format != TarFormat.Pax)
                throw new ArgumentException("Global PAX headers require a new PAX archive.", nameof(paxHeaders));
            using var header = new MemoryStream();
            TarHeaders.WriteGlobalPax(header, paxHeaders);
            header.WriteTo(archive);
            written = header.Length;
        }
    }

    public static TarFile Open(string path, string mode = "r", TarFormat format = TarFormat.Pax,
        Encoding? encoding = null, bool ignoreZeros = false, IReadOnlyDictionary<string, string>? paxHeaders = null,
        ReadOnlyMemory<byte> zstdDictionary = default)
    {
        var (access, compression) = ParseMode(mode);
        path = Path.GetFullPath(path);
        var file = access switch
        {
            'r' => File.OpenRead(path),
            'w' => new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None),
            'x' => new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None),
            'a' => new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        return OpenCore(file, access, compression, format, encoding, false, path, ignoreZeros, paxHeaders, zstdDictionary);
    }

    public static TarFile Open(Stream stream, string mode = "r", TarFormat format = TarFormat.Pax,
        bool leaveOpen = true, Encoding? encoding = null, bool ignoreZeros = false,
        IReadOnlyDictionary<string, string>? paxHeaders = null, ReadOnlyMemory<byte> zstdDictionary = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var (access, compression) = ParseMode(mode);
        if (access == 'x')
            throw new ArgumentException("Exclusive creation requires a file path.", nameof(mode));
        return OpenCore(stream, access, compression, format, encoding, leaveOpen, null, ignoreZeros, paxHeaders, zstdDictionary);
    }

    private static TarFile OpenCore(Stream input, char mode, TarCompression compression, TarFormat format,
        Encoding? encoding, bool leaveOpen, string? path, bool ignoreZeros, IReadOnlyDictionary<string, string>? paxHeaders,
        ReadOnlyMemory<byte> zstdDictionary)
    {
        Stream archive = input;
        try
        {
            if (!Enum.IsDefined(format))
                throw new ArgumentOutOfRangeException(nameof(format));
            if (mode == 'r')
            {
                if (!input.CanRead)
                    throw new ArgumentException("The stream must be readable.", nameof(input));
                if (!input.CanSeek)
                    archive = new TarReadBuffer(input);
                if (compression == TarCompression.Auto)
                    compression = TarCodecs.Detect(archive);
                if (compression != TarCompression.None)
                {
                    var decoded = TarCodecs.Decompress(archive, compression, zstdDictionary);
                    try { archive = new TarReadBuffer(decoded, ownsSource: true, archive as TarReadBuffer); }
                    catch
                    {
                        decoded.Dispose();
                        throw;
                    }
                }
            }
            else
            {
                if (!input.CanWrite || mode == 'a' && (!input.CanSeek || !input.CanRead))
                    throw new ArgumentException("The stream does not support the requested archive mode.", nameof(input));
                if (compression != TarCompression.None)
                    archive = TarCodecs.Compress(input, compression, zstdDictionary);
            }
            return new TarFile(input, archive, mode, compression, format, encoding ?? TarHeaders.Utf8,
                leaveOpen, path, ignoreZeros, paxHeaders);
        }
        catch
        {
            if (archive != input)
                archive.Dispose();
            if (!leaveOpen)
                input.Dispose();
            throw;
        }
    }

    private static (char Access, TarCompression Compression) ParseMode(string mode)
    {
        ArgumentException.ThrowIfNullOrEmpty(mode);
        if (mode[0] is not ('r' or 'a' or 'w' or 'x') || mode.Length > 1 && mode[1] is not (':' or '|'))
            throw new ArgumentException("Invalid TAR mode.", nameof(mode));
        char access = mode[0];
        if (mode.Length > 1 && mode[1] == '|' && access is not ('r' or 'w'))
            throw new ArgumentException("Invalid TAR streaming mode.", nameof(mode));
        string codec = mode.Length == 1 ? access == 'r' ? "*" : "" : mode[2..];
        var compression = codec switch
        {
            "" or "tar" => TarCompression.None,
            "*" when access == 'r' => TarCompression.Auto,
            "gz" => TarCompression.GZip,
            "bz2" => TarCompression.BZip2,
            "xz" => TarCompression.Xz,
            "zst" => TarCompression.Zstandard,
            _ => throw new ArgumentException("Invalid TAR compression mode.", nameof(mode))
        };
        if (access == 'a' && compression != TarCompression.None)
            throw new ArgumentException("Compressed TAR archives cannot be appended.", nameof(mode));
        return (access, compression);
    }

    public static bool IsTarFile(string path)
    {
        try
        {
            using var archive = Open(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or DecoderFallbackException
            or FormatException or OverflowException)
        {
            return false;
        }
    }

    public static bool IsTarFile(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        long? initialPosition = stream.CanSeek ? stream.Position : null;
        try
        {
            using var archive = Open(stream);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or DecoderFallbackException
            or FormatException or OverflowException)
        {
            return false;
        }
        finally
        {
            if (initialPosition.HasValue)
                stream.Position = initialPosition.Value;
        }
    }

    private TarInfo? ReadNext()
    {
        if (finished)
            return null;
        TarInfo? member;
        lock (archive)
            member = index!.ReadNext();
        if (member is null)
            finished = true;
        else
        {
            members.Add(member);
            indexedMembers.Add(member);
        }
        return member;
    }

    private void EnsureRead()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (index is null)
            throw new InvalidOperationException("The archive is open for writing.");
    }

    private void EnsureWrite()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (index is not null || failed)
            throw new InvalidOperationException("The archive is not writable.");
    }

    public TarInfo? Next()
    {
        EnsureRead();
        var member = next < members.Count ? members[next] : ReadNext();
        if (member is not null)
            next++;
        return member;
    }

    public IReadOnlyList<TarInfo> GetMembers()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (index is not null)
            while (ReadNext() is not null) { }
        return members.AsReadOnly();
    }

    public IReadOnlyList<string> GetNames() => GetMembers().Select(member => member.Name).ToArray();

    public TarInfo GetMember(string name) =>
        GetMembers().LastOrDefault(member => member.Name == name.TrimEnd('/')) ??
        throw new KeyNotFoundException($"TAR member not found: {name}");

    public IEnumerator<TarInfo> GetEnumerator()
    {
        EnsureRead();
        for (int i = 0; ; i++)
        {
            var member = i < members.Count ? members[i] : ReadNext();
            if (member is null)
                yield break;
            yield return member;
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public Stream? ExtractFile(string name) => ExtractFile(GetMember(name));

    public Stream? ExtractFile(TarInfo member)
    {
        EnsureRead();
        if (!indexedMembers.Contains(member))
            throw new ArgumentException("The member does not belong to this archive.", nameof(member));
        member = ResolveLink(member);
        return member.HasData ? new TarMemberStream(archive, member) : null;
    }

    private TarInfo ResolveLink(TarInfo member)
    {
        var visited = new HashSet<TarInfo>(ReferenceEqualityComparer.Instance);
        while (member.IsLink)
        {
            if (!visited.Add(member))
                throw new InvalidDataException("TAR link cycle.");
            string name = member.LinkName;
            if (member.Type == TarType.SymbolicLink && !name.StartsWith('/'))
            {
                int slash = member.Name.LastIndexOf('/');
                if (slash >= 0)
                    name = member.Name[..(slash + 1)] + name;
            }
            name = NormalizeArchiveName(name);
            var candidates = GetMembers();
            int limit = member.Type == TarType.HardLink
                ? members.FindIndex(candidate => ReferenceEquals(candidate, member)) : candidates.Count;
            TarInfo? target = null;
            for (int i = limit - 1; i >= 0; i--)
            {
                if (NormalizeArchiveName(candidates[i].Name) == name)
                {
                    target = candidates[i];
                    break;
                }
            }
            member = target ?? throw new InvalidDataException($"Missing TAR link target: {name}");
        }
        return member;
    }

    private static string NormalizeArchiveName(string name)
    {
        var parts = new List<string>();
        foreach (var part in name.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
                continue;
            if (part == ".." && parts.Count > 0 && parts[^1] != "..")
                parts.RemoveAt(parts.Count - 1);
            else
                parts.Add(part);
        }
        return (name.StartsWith('/') ? "/" : "") + string.Join('/', parts);
    }

    public void AddFile(TarInfo member, Stream? data = null)
    {
        EnsureWrite();
        ArgumentNullException.ThrowIfNull(member);
        ArgumentException.ThrowIfNullOrEmpty(member.Name);
        if (!member.HasData && member.Size != 0)
            throw new ArgumentException("This TAR member type cannot have a payload.", nameof(member));
        if ((byte)member.Type is (byte)'x' or (byte)'X' or (byte)'g' or (byte)'L' or (byte)'K')
            throw new ArgumentException("TAR extension records are generated by the writer.", nameof(member));
        long padding = TarHeaders.Padded(member.Size) - member.Size;
        if (member.Size != 0 && (data is null || !data.CanRead ||
            data.CanSeek && data.Length - data.Position < member.Size))
            throw new ArgumentException("The member requires a readable payload of the declared size.", nameof(data));

        using var header = new MemoryStream();
        TarHeaders.Write(header, member, format, encoding);
        try
        {
            header.WriteTo(archive);
            if (member.Size != 0)
                CopyBytes(data!, archive, member.Size);
            TarHeaders.Zeros(archive, padding);
        }
        catch
        {
            failed = true;
            throw;
        }
        members.Add(member with { Offset = start + written, DataOffset = start + written + header.Length });
        written += header.Length + member.Size + padding;
    }

    private static void CopyBytes(Stream input, Stream output, long size)
    {
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (size > 0)
            {
                int count = (int)Math.Min(size, buffer.Length);
                input.ReadExactly(buffer.AsSpan(0, count));
                output.Write(buffer, 0, count);
                size -= count;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        try
        {
            if (index is null && !failed)
            {
                long padding = (TarHeaders.Record - (written + 2 * TarHeaders.Block) % TarHeaders.Record) % TarHeaders.Record;
                TarHeaders.Zeros(archive, 2 * TarHeaders.Block + padding);
                if (archive.CanSeek)
                    archive.SetLength(archive.Position);
                archive.Flush();
            }
        }
        finally
        {
            try
            {
                if (archive != input)
                    archive.Dispose();
            }
            finally
            {
                if (!leaveOpen)
                    input.Dispose();
            }
        }
    }
}
