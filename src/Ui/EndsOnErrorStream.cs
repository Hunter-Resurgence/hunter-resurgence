namespace Resurgence.Ui;

/// <summary>A file on its way to the browser: a read that fails (the server dropped it, sent nothing for <c>idle</c>, or the save was given up) ends the stream and sets <see cref="Failed"/>.
/// The website's Blazor closes the page's connection on a stream that throws, so the page could not say that the save failed. There is no limit on the whole file.</summary>
sealed class EndsOnErrorStream : Stream
{
    readonly Stream source;
    readonly TimeSpan idle;
    // The first runs only while a read waits for the server, the second only while nobody reads. Neither is disposed: a read that ends after the stream was closed
    // still sets them, and a source whose time is off holds nothing.
    readonly CancellationTokenSource stalled, unread;

    public EndsOnErrorStream(Stream source, TimeSpan idle, TimeProvider clock)
    {
        (this.source, this.idle) = (source, idle);
        stalled = new(Timeout.InfiniteTimeSpan, clock);
        unread = new(Timeout.InfiniteTimeSpan, clock);
        unread.CancelAfter(idle);
    }

    /// <summary>Cancelled when no read was waiting and none was asked for, for <c>idle</c>: the browser stopped taking the file (its page lost the connection or was closed),
    /// or never answers after it. Nothing else would end the wait for it.</summary>
    public CancellationToken Unread => unread.Token;
    public bool Failed { get; private set; }
    /// <summary>How much of the file has been read so far.</summary>
    public long Bytes { get; private set; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default)
    {
        unread.CancelAfter(Timeout.InfiniteTimeSpan);
        stalled.CancelAfter(idle);
        try
        {
            using var given = cancel.UnsafeRegister(static s => ((CancellationTokenSource)s!).Cancel(), stalled);
            var read = await source.ReadAsync(buffer, stalled.Token);
            Bytes += read;
            return read;
        }
        catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            Failed = true;
            return 0;
        }
        finally
        {
            stalled.CancelAfter(Timeout.InfiniteTimeSpan);
            unread.CancelAfter(idle);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancel) => ReadAsync(buffer.AsMemory(offset, count), cancel).AsTask();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();  // the browser's reads are all asynchronous
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            stalled.CancelAfter(Timeout.InfiniteTimeSpan);
            unread.CancelAfter(Timeout.InfiniteTimeSpan);
            source.Dispose();
        }
        base.Dispose(disposing);
    }
}
