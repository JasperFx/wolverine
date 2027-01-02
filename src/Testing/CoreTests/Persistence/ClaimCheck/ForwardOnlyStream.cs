namespace CoreTests.Persistence.ClaimCheck;

/// <summary>
/// A source that can only be read forwards and does not know its length, as the body of an HTTP request does not.
/// </summary>
/// <param name="content">What is read from it, a few kilobytes at a time.</param>
/// <param name="atEnd">Called once the content has been read, to fail there or to wait for a cancellation.</param>
public class ForwardOnlyStream(byte[] content, Func<CancellationToken, Task>? atEnd = null) : Stream
{
    private int _position;

    public bool WasDisposed { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var count = Math.Min(Math.Min(buffer.Length, 4000), content.Length - _position);
        if (count == 0 && atEnd is not null)
        {
            await atEnd(cancellationToken);
        }

        content.AsSpan(_position, count).CopyTo(buffer.Span);
        _position += count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    // Nothing that streams a payload should be blocking a thread to read it
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        WasDisposed = true;
        base.Dispose(disposing);
    }
}
