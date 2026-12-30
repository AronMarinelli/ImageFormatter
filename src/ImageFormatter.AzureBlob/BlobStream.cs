namespace ImageFormatter.AspNetCore;

internal sealed class BlobStream(Stream content, long length) : Stream
{
    private long _remaining = length;

    public override bool CanRead => content.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length { get; } = length;
    public override long Position
    {
        get => Length - _remaining;
        set => throw new NotSupportedException();
    }

    private int Count(int read, int requested)
    {
        if (read > _remaining || (read == 0 && requested != 0 && _remaining != 0))
        {
            throw new IOException("Unexpected Azure Blob length.");
        }

        _remaining -= read;
        return read;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        try
        {
            return Count(content.Read(buffer), buffer.Length);
        }
        catch (Exception ex)
        {
            throw BlobSource.Failure(ex);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return Count(await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false), buffer.Length);
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw BlobSource.Failure(ex);
        }
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing)
            {
                content.Dispose();
            }
        }
        catch (Exception ex)
        {
            throw BlobSource.Failure(ex);
        }
        finally
        {
            base.Dispose(disposing);
        }
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
