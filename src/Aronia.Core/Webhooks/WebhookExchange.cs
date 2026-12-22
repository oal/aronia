namespace Aronia.Webhooks;

/// <summary>
/// What became of one webhook request on its connection: whether a kept-alive connection ended with nothing read back. .NET says "the
/// response ended" as well when a status or half a header had arrived, and doesn't send a request again on its own once its body
/// has started, so the sender counts what a connection reads itself: in a stream around the connection's plain text
/// (<see cref="Watch"/>), found from the request by the flow of execution, which writes it.
/// </summary>
internal sealed class WebhookExchange
{
    private static readonly AsyncLocal<WebhookExchange?> s_current = new();

    private WatchedStream? _connection;
    private long _readBefore;

    /// <summary>Starts watching the request the calling async method sends next (its caller doesn't see it).</summary>
    public static WebhookExchange Begin() => s_current.Value = new WebhookExchange();

    /// <summary>
    /// Whether it was sent on a connection that had answered something before, and not a byte came back this time: the receiver
    /// closed a kept-alive connection. A new connection that ends without an answer is a receiver that failed.
    /// </summary>
    public bool KeptAliveClosed => _connection is { } connection && _readBefore > 0 && connection.BytesRead == _readBefore;

    /// <summary>Makes the handler's connections tell the exchange they carry what they read.</summary>
    public static SocketsHttpHandler Watch(SocketsHttpHandler handler)
    {
        handler.PlaintextStreamFilter = (context, _) => ValueTask.FromResult<Stream>(new WatchedStream(context.PlaintextStream));
        return handler;
    }

    private sealed class WatchedStream(Stream inner) : Stream
    {
        private long _bytesRead;

        public long BytesRead => Interlocked.Read(ref _bytesRead);

        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Sending();
            return inner.WriteAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count)
        {
            Sending();
            inner.Write(buffer, offset, count);
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private int Count(int read)
        {
            Interlocked.Add(ref _bytesRead, read);
            return read;
        }

        /// <summary>The request being written is on this connection now (the handler may have moved it here from one it found closed).</summary>
        private void Sending()
        {
            if (s_current.Value is { } exchange && exchange._connection != this)
            {
                exchange._readBefore = BytesRead;
                exchange._connection = this;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
