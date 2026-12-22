namespace PythonTarFile;

// Stores only the bytes read so far, allowing random member access on forward-only inputs.
internal sealed class TarReadBuffer : Stream
{
    private readonly Stream source;
    private readonly bool ownsSource;
    private readonly TarReadBuffer? compressedInput;
    private readonly FileStream cache;
    private long position;
    private bool end, disposed;

    internal TarReadBuffer(Stream source, bool ownsSource = false, TarReadBuffer? compressedInput = null)
    {
        this.source = source;
        this.ownsSource = ownsSource;
        this.compressedInput = compressedInput;
        string filename = Path.Combine(Path.GetTempPath(), $"tarfile-{Guid.NewGuid():N}.tmp");
        cache = new FileStream(filename, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
            FileOptions.DeleteOnClose);
    }

    internal bool CanReach(long target)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!end && cache.Length < target)
        {
            cache.Position = cache.Length;
            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                while (cache.Position < target)
                {
                    int requested = (int)Math.Clamp(target - cache.Position, 8192, buffer.Length);
                    int count = source.Read(buffer, 0, requested);
                    if (count == 0)
                    {
                        end = true;
                        break;
                    }
                    cache.Write(buffer, 0, count);
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        return cache.Length >= target;
    }

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty)
            return 0;
        long target = Math.Min(long.MaxValue - position, buffer.Length) + position;
        CanReach(target);
        cache.Position = position;
        int count = cache.Read(buffer);
        position += count;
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
        if (!disposing || disposed)
            return;
        disposed = true;
        try { cache.Dispose(); }
        finally
        {
            try
            {
                if (ownsSource)
                    source.Dispose();
            }
            finally { compressedInput?.Dispose(); }
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => !disposed;
    public override bool CanSeek => !disposed;
    public override bool CanWrite => false;
    public override long Length
    {
        get
        {
            CanReach(long.MaxValue);
            return cache.Length;
        }
    }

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
