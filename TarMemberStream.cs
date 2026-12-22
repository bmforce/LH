namespace PythonTarFile;

internal sealed class TarMemberStream(Stream archive, TarInfo member) : Stream
{
    private readonly (TarSparseRegion Region, long SourceOffset)[] regions = Map(member);
    private long position;
    private bool disposed;

    private static (TarSparseRegion, long)[] Map(TarInfo member)
    {
        if (member.Sparse is null)
            return [(new(0, member.Size), member.DataOffset)];
        long offset = member.DataOffset;
        var result = new (TarSparseRegion, long)[member.Sparse.Count];
        for (int i = 0; i < result.Length; i++)
        {
            var region = member.Sparse[i];
            result[i] = (region, offset);
            offset += region.Length;
        }
        return result;
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(disposed || !archive.CanRead, this);
        int count = (int)Math.Min(buffer.Length, Math.Max(0, Length - position));
        var destination = buffer[..count];
        while (!destination.IsEmpty)
        {
            int low = 0, high = regions.Length;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                var region = regions[middle].Region;
                if (region.Offset + region.Length <= position)
                    low = middle + 1;
                else
                    high = middle;
            }

            long start = low < regions.Length ? regions[low].Region.Offset : Length;
            if (start > position)
            {
                int hole = (int)Math.Min(destination.Length, start - position);
                destination[..hole].Clear();
                destination = destination[hole..];
                position += hole;
                continue;
            }

            var (extent, sourceOffset) = regions[low];
            long within = position - extent.Offset;
            int length = (int)Math.Min(destination.Length, extent.Length - within);
            lock (archive)
            {
                archive.Position = sourceOffset + within;
                archive.ReadExactly(destination[..length]);
            }
            position += length;
            destination = destination[length..];
        }
        return count;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = checked(offset + (origin switch
        {
            SeekOrigin.Begin => 0,
            SeekOrigin.Current => position,
            SeekOrigin.End => Length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        }));
        return position;
    }

    protected override void Dispose(bool disposing)
    {
        disposed = true;
        base.Dispose(disposing);
    }

    public override bool CanRead => !disposed && archive.CanRead;
    public override bool CanSeek => CanRead;
    public override bool CanWrite => false;
    public override long Length => member.Size;
    public override long Position
    {
        get => position;
        set
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            position = value;
        }
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
