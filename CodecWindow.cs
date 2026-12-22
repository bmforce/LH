namespace PythonTarFile.Compression;

// Circular byte history grows as data arrives. The advertised window alone does not allocate memory.
internal sealed class CodecWindow(long capacity)
{
    private const int PageBits = 16;
    private const int PageSize = 1 << PageBits;
    private readonly List<byte[]> pages = [];
    private long cursor;
    internal long Produced { get; private set; }

    internal void Reset()
    {
        cursor = 0;
        Produced = 0;
    }

    internal void Add(byte value)
    {
        int page = (int)(cursor >> PageBits);
        if (page == pages.Count)
            pages.Add(new byte[(int)Math.Min(PageSize, capacity - cursor)]);
        pages[page][(int)(cursor & (PageSize - 1))] = value;
        if (++cursor == capacity)
            cursor = 0;
        Produced++;
    }

    internal byte Back(long distance)
    {
        if (distance <= 0 || distance > Math.Min(capacity, Produced))
            throw new InvalidDataException("Invalid compressed match distance.");
        long index = cursor - distance;
        if (index < 0)
            index += capacity;
        return pages[(int)(index >> PageBits)][(int)(index & (PageSize - 1))];
    }
}
