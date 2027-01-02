namespace Wolverine.Persistence;

/// <summary>
/// A read-only, forward-only stream over a claim-check payload that also disposes what the payload is being read
/// through, such as a data reader and its connection. For implementing
/// <see cref="IStreamingClaimCheckStore.OpenReadAsync"/>.
/// </summary>
public sealed class ClaimCheckReadStream : Stream
{
    private readonly Stream _inner;
    private readonly IAsyncDisposable[] _owned;
    private bool _disposed;

    /// <param name="inner">The payload.</param>
    /// <param name="owned">What to dispose after <paramref name="inner"/>, in order.</param>
    public ClaimCheckReadStream(Stream inner, params IAsyncDisposable[] owned)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _owned = owned ?? throw new ArgumentNullException(nameof(owned));
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

    public override int Read(Span<byte> buffer) => _inner.Read(buffer);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => _inner.ReadAsync(buffer, offset, count, cancellationToken);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => _inner.ReadAsync(buffer, cancellationToken);

    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        => _inner.CopyToAsync(destination, bufferSize, cancellationToken);

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await disposeOwnedAsync(0).ConfigureAwait(false);
        }

        GC.SuppressFinalize(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
#pragma warning disable VSTHRD002 // Somebody called the synchronous Dispose, and a connection has to be closed by it
            DisposeAsync().AsTask().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// One that fails to dispose must not keep the ones after it open: the last is usually the connection.
    /// </summary>
    private async ValueTask disposeOwnedAsync(int index)
    {
        if (index == _owned.Length)
        {
            return;
        }

        try
        {
            await _owned[index].DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await disposeOwnedAsync(index + 1).ConfigureAwait(false);
        }
    }
}
