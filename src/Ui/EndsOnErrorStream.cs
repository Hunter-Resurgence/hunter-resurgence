namespace Resurgence.Ui;

/// <summary>A file on its way to the browser: a read that fails (the server dropped it, or the save was given up) ends the stream and sets <see cref="Failed"/>.
/// The website's Blazor closes the page's connection on a stream that throws, so the page could not say that the save failed.</summary>
sealed class EndsOnErrorStream(Stream source) : Stream
{
    public bool Failed { get; private set; }
    /// <summary>How much of the file has been read so far.</summary>
    public long Bytes { get; private set; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default)
    {
        try
        {
            var read = await source.ReadAsync(buffer, cancel);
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
        if (disposing) source.Dispose();
        base.Dispose(disposing);
    }
}
