namespace PythonTarFile.Compression;

internal abstract class DecoderStream : Stream
{
    private bool disposed;
    protected abstract int Decode(Span<byte> output);

    public sealed override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return buffer.IsEmpty ? 0 : Decode(buffer);
    }

    public sealed override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public sealed override bool CanRead => !disposed;
    public sealed override bool CanWrite => false;
    public sealed override bool CanSeek => false;
    public sealed override long Length => throw new NotSupportedException();
    public sealed override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public sealed override void Flush() { }
    public sealed override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public sealed override void SetLength(long value) => throw new NotSupportedException();
    public sealed override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        disposed = true;
        base.Dispose(disposing);
    }
}

internal abstract class EncoderStream : Stream
{
    private bool disposed;
    protected abstract void Encode(ReadOnlySpan<byte> data);
    protected abstract void Finish();

    public sealed override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Encode(buffer);
    }

    public sealed override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public sealed override bool CanRead => false;
    public sealed override bool CanWrite => !disposed;
    public sealed override bool CanSeek => false;
    public sealed override long Length => throw new NotSupportedException();
    public sealed override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public sealed override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public sealed override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public sealed override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            Finish();
        }
        base.Dispose(disposing);
    }
}

internal static class CodecIo
{
    internal static int Byte(Stream source)
    {
        int value = source.ReadByte();
        return value >= 0 ? value : throw new EndOfStreamException("Truncated compressed stream.");
    }
}
