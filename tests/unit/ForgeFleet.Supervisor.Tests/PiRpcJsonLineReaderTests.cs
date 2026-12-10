using System.Text;
using ForgeFleet.Supervisor;

namespace ForgeFleet.Supervisor.Tests;

/// <summary>
/// The RPC stream is JSONL, not "lines": U+2028 and U+2029 are legal inside JSON strings and must not split a record,
/// while a record may arrive across any number of reads. A generic line reader would fail both cases. SPEC §16.7.
/// </summary>
public sealed class PiRpcJsonLineReaderTests
{
    [Fact]
    public async Task ARecordContainingUnicodeLineSeparators_IsNotSplit()
    {
        const string record = "{\"message\":\"a\u2028b\u2029c\"}";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(record + "\n"));
        var reader = new PiRpcJsonLineReader(stream);

        Assert.Equal(record, await reader.ReadLineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ARecordSplitAcrossReads_IsReassembled()
    {
        const string first = "{\"id\":\"one\",\"type\":\"get_state\"}";
        const string second = "{\"id\":\"two\",\"type\":\"abort\"}";
        using var stream = new ChunkedStream(Encoding.UTF8.GetBytes(first + "\n" + second + "\n"), maxBytesPerRead: 3);
        var reader = new PiRpcJsonLineReader(stream);

        Assert.Equal(first, await reader.ReadLineAsync(CancellationToken.None));
        Assert.Equal(second, await reader.ReadLineAsync(CancellationToken.None));
        Assert.Null(await reader.ReadLineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ARecordThatExceedsTheBound_IsDiscardedThroughItsLf_AndTheNextRecordIsRead()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', 64) + "\n" + "after\n"));
        var reader = new PiRpcJsonLineReader(stream, maxRecordBytes: 16);

        var exception = await Assert.ThrowsAsync<PiRpcRecordTooLargeException>(
            () => reader.ReadLineAsync(CancellationToken.None).AsTask());
        Assert.Equal(64, exception.RecordBytes);
        Assert.Equal(16, exception.MaxRecordBytes);
        Assert.Equal("after", await reader.ReadLineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AnUnterminatedRecordThatExceedsTheBound_IsDiscardedToEndOfStream()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', 64)));
        var reader = new PiRpcJsonLineReader(stream, maxRecordBytes: 16);

        var exception = await Assert.ThrowsAsync<PiRpcRecordTooLargeException>(
            () => reader.ReadLineAsync(CancellationToken.None).AsTask());
        Assert.Equal(64, exception.RecordBytes);
        Assert.Null(await reader.ReadLineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task OnlyTheLfIsTheBoundary_AndAnOptionalCrIsStripped()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("one\r\ntwo\n"));
        var reader = new PiRpcJsonLineReader(stream);

        Assert.Equal("one", await reader.ReadLineAsync(CancellationToken.None));
        Assert.Equal("two", await reader.ReadLineAsync(CancellationToken.None));
        Assert.Null(await reader.ReadLineAsync(CancellationToken.None));
    }

    private sealed class ChunkedStream(byte[] bytes, int maxBytesPerRead) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;

        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var count = Math.Min(Math.Min(buffer.Length, maxBytesPerRead), bytes.Length - _offset);
            if (count <= 0)
            {
                return 0;
            }

            bytes.AsSpan(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
