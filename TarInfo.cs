namespace PythonTarFile;

public enum TarFormat { V7, Ustar, Gnu, Pax }
public enum TarCompression { Auto, None, GZip, BZip2, Xz, Zstandard }
public enum TarExtractionPolicy { Data, Tar }

public enum TarType : byte
{
    V7Regular = 0,
    Regular = (byte)'0',
    HardLink = (byte)'1',
    SymbolicLink = (byte)'2',
    CharacterDevice = (byte)'3',
    BlockDevice = (byte)'4',
    Directory = (byte)'5',
    Fifo = (byte)'6',
    Contiguous = (byte)'7',
    GnuSparse = (byte)'S'
}

public readonly record struct TarSparseRegion(long Offset, long Length);

public sealed record TarInfo(string Name)
{
    public TarType Type { get; init; } = TarType.Regular;
    public string LinkName { get; init; } = "";
    public long Size { get; init; }
    public int Mode { get; init; } = 420;
    public long Uid { get; init; }
    public long Gid { get; init; }
    public string UserName { get; init; } = "";
    public string GroupName { get; init; } = "";
    public decimal ModificationTime { get; init; }
    public long DeviceMajor { get; init; }
    public long DeviceMinor { get; init; }
    public IReadOnlyDictionary<string, string> PaxHeaders { get; init; } =
        System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;
    public IReadOnlyList<TarSparseRegion>? Sparse { get; internal init; }
    public long Offset { get; internal init; }
    public long DataOffset { get; internal init; }
    public bool IsRegular => Type is TarType.Regular or TarType.V7Regular or TarType.Contiguous or TarType.GnuSparse;
    public bool IsDirectory => Type == TarType.Directory;
    public bool IsLink => Type is TarType.HardLink or TarType.SymbolicLink;
    public bool IsSpecial => Type is TarType.CharacterDevice or TarType.BlockDevice or TarType.Fifo;
    internal bool HasData => IsRegular || !Enum.IsDefined(Type);
}
