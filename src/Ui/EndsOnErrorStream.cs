namespace Resurgence.Ui;

/// <summary>A file on its way to the browser: a read that fails (the server dropped it, sent nothing for <c>idle</c>, or the save was given up) ends the stream and sets <see cref="Failed"/>.
/// The website's Blazor closes the page's connection on a stream that throws, so the page could not say that the save failed. There is no limit on the whole file.</summary>
sealed class EndsOnErrorStream(Stream source, TimeSpan idle) : Stream
{
    // runs only while a read is waiting for the server
    readonly CancellationTokenSource stalled = new();

    public bool Failed { get; private set; }
    /// <summary>How much of the file has been read so far.</summary>
    public long Bytes { get; private set; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default)
    {
        try
        {
            stalled.CancelAfter(idle);
            using var given = cancel.UnsafeRegister(static s => ((CancellationTokenSource)s!).Cancel(), stalled);
            var read = await source.ReadAsync(buffer, stalled.Token);
            stalled.CancelAfter(Timeout.InfiniteTimeSpan);
            Bytes += read;
            return read;
        }
        catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            Failed = true;
            return 0;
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
            source.Dispose();
            stalled.Dispose();
        }
        base.Dispose(disposing);
    }
}
