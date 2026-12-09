// Deliberately non-cooperative in-memory source used only by the cancellation regression.
internal sealed class CancelAtEofStream(byte[] bytes, CancellationTokenSource cancellation) : MemoryStream(bytes, writable: false)
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var n = Read(buffer.Span);
        if (n == 0) cancellation.Cancel();
        return ValueTask.FromResult(n); // Deliberately returns EOF despite cancellation.
    }
}

internal sealed class FailOnReadStream : MemoryStream
{
    public bool WasRead { get; private set; }
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        WasRead = true;
        throw new IOException("The source must not have been read");
    }
}
